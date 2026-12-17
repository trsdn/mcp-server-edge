using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace EdgeMcp.Core.Browser;

/// <summary>
/// The agent's own Edge instance: a separate process with a persistent profile under
/// %LOCALAPPDATA%\edgemcp\profile, so it never touches the user's browser and needs no
/// approval dialog. Headless by default; visible on request (for example to sign in once).
/// </summary>
internal static class OwnBrowser
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "edgemcp");

    public static string DefaultProfile => Path.Combine(Root, "profile");

    private static string StateFile => Path.Combine(Root, "web-session.json");

    private sealed record State(string Endpoint, string Profile, bool Visible, DateTime Started, int Pid = 0, DateTime PidStarted = default);

    private sealed record Preferences(bool Visible);

    private static string PreferencesFile => Path.Combine(Root, "settings.json");

    /// <summary>The persistent default: visible lets the user watch every step, headless keeps the desktop quiet.</summary>
    public static bool DefaultVisible
    {
        get
        {
            try
            {
                return File.Exists(PreferencesFile)
                    && JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesFile))?.Visible == true;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>Returns the running session, starting it in the requested (or default) mode.</summary>
    public static async Task<object> StartAsync(bool? visible, string? profile, CancellationToken cancellationToken)
    {
        var (endpoint, state, started) = await EnsureAsync(visible ?? DefaultVisible, profile, cancellationToken);
        return Describe(endpoint, state, started);
    }

    /// <summary>Endpoint of the own session; a running session is reused in whatever mode it has.</summary>
    public static async Task<Uri> ResolveAsync(CancellationToken cancellationToken)
    {
        var current = ReadState();
        if (current is not null && IsAlive(current)) return new Uri(current.Endpoint);
        return (await EnsureAsync(DefaultVisible, null, cancellationToken)).Endpoint;
    }

    /// <summary>Stores the default mode and switches a running session, reopening its tabs in the same profile.</summary>
    public static async Task<object> SetModeAsync(bool visible, CancellationToken cancellationToken, bool persist = true)
    {
        if (persist)
        {
            Directory.CreateDirectory(Root);
            await File.WriteAllTextAsync(PreferencesFile, JsonSerializer.Serialize(new Preferences(visible)), cancellationToken);
        }

        var current = ReadState();
        if (current is null || !IsAlive(current))
            return new { mode = visible ? "visible" : "headless", running = false };
        var (endpoint, state, started) = await EnsureAsync(visible, current.Profile, cancellationToken);
        return Describe(endpoint, state, started);
    }

    /// <summary>True while the own session runs headless, false while it is visible, null when it is not running.</summary>
    public static bool? RunningHeadless
    {
        get
        {
            var current = ReadState();
            return current is not null && IsAlive(current) ? !current.Visible : null;
        }
    }

    /// <summary>
    /// Target.createTarget parameters for a new agent tab. A tab behind another one is hidden, and Chromium then runs
    /// its timers about once per second and no animation frames at all. In the own headless session every tab
    /// therefore gets its own window, which nobody sees. Visible mode and other browsers keep tabs, so no window
    /// pops up on the user's desktop.
    /// </summary>
    /// <param name="url">The address to open.</param>
    /// <param name="headless">true for the own headless session, false for its visible mode, null for another browser.</param>
    /// <param name="front">In visible mode, put the tab in front (the user watches a run).</param>
    public static object NewTab(string url, bool? headless, bool front) => headless switch
    {
        true => new { url, newWindow = true, background = true },
        false when front => new { url, background = false },
        _ => (object)new { url, background = true }
    };

    public static object Status()
    {
        var current = ReadState();
        var running = current is not null && IsAlive(current);
        return new
        {
            running,
            mode = running ? (current!.Visible ? "visible" : "headless") : null,
            defaultMode = DefaultVisible ? "visible" : "headless",
            endpoint = running ? current!.Endpoint : null,
            profile = current?.Profile ?? DefaultProfile
        };
    }

    public static async Task<object> StopAsync(CancellationToken cancellationToken)
    {
        var state = ReadState();
        if (state is null || !IsAlive(state))
        {
            File.Delete(StateFile);
            var profile = state?.Profile ?? DefaultProfile;
            if (IsDefault(profile) && ProfileLock.IsHeld(profile))
            {
                await ProfileLock.EndAsync(profile, _ => true, cancellationToken);
                return new
                {
                    stopped = !ProfileLock.IsHeld(profile),
                    profile,
                    message = "Ended an Edge process that was left over on the agent profile."
                };
            }

            return new { stopped = false, message = "No own browser session is running." };
        }

        var closing = DateTime.UtcNow;
        // The process launched for this session, while it runs; otherwise (an older state file, or Edge handed the
        // session to another process) the Restart Manager names the processes holding the profile.
        var launched = new ProfileLock.Owner(state.Pid, state.PidStarted);
        IReadOnlyCollection<ProfileLock.Owner> previous = state.Pid > 0 && ProfileLock.IsRunning(launched)
            ? [launched]
            : ProfileLock.Owners(state.Profile) ?? [];
        try
        {
            var connection = await BrowserEndpoints.ConnectAsync(new Uri(state.Endpoint), cancellationToken);
            await connection.SendAsync("Browser.close", cancellationToken: cancellationToken, timeoutSeconds: 10);
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException or InvalidOperationException
            or System.Net.WebSockets.WebSocketException)
        {
            // The browser may already be closing; the checks below settle it.
        }

        for (var i = 0; i < 100 && (IsAlive(state) || previous.Any(ProfileLock.IsRunning)); i++)
            await Task.Delay(100, cancellationToken);
        await EndRestartsAsync(state.Profile, previous, closing, "msedge.exe", cancellationToken);
        File.Delete(StateFile);
        return new { stopped = !ProfileLock.IsHeld(state.Profile), profile = state.Profile };
    }

    /// <summary>
    /// Edge can restart itself when it closes, for example to finish a pending update. The restarted process takes the
    /// profile again, without a DevTools port this session knows, and every later launch on the profile would hand its
    /// window to that process and fail. Processes that took the profile since the close are therefore ended, and so is
    /// a previous one that did not shut down in time.
    /// </summary>
    internal static async Task EndRestartsAsync(string profile, IReadOnlyCollection<ProfileLock.Owner> previous,
        DateTime closing, string image, CancellationToken cancellationToken)
    {
        // The restarted process takes the lock only after the old one let go of it, so wait for it while the old one
        // has started a process since the close; other Edge windows start processes all the time and do not count.
        var watchMs = ProfileLock.ChildStartedSince(previous.Select(o => o.Id).ToHashSet(), image, closing) ? 3000 : 0;
        var timer = Stopwatch.StartNew();
        while (true)
        {
            if (ProfileLock.IsHeld(profile)
                && await ProfileLock.EndAsync(profile, o => previous.Any(o.Is) || o.StartedUtc >= closing, cancellationToken) > 0)
            {
                return;
            }

            if (timer.ElapsedMilliseconds >= watchMs) return;
            await Task.Delay(100, cancellationToken);
        }
    }

    private static bool IsDefault(string profile) =>
        string.Equals(Path.GetFullPath(profile), Path.GetFullPath(DefaultProfile), StringComparison.OrdinalIgnoreCase);

    private static object Describe(Uri endpoint, State state, bool started) => new
    {
        endpoint = endpoint.ToString(),
        profile = state.Profile,
        mode = state.Visible ? "visible" : "headless",
        started
    };

    private static async Task<(Uri Endpoint, State State, bool Started)> EnsureAsync(bool visible, string? profile,
        CancellationToken cancellationToken)
    {
        profile = Path.GetFullPath(profile ?? DefaultProfile);
        var current = ReadState();
        var reopen = Array.Empty<string>();
        if (current is not null && IsAlive(current) && string.Equals(current.Profile, profile, StringComparison.OrdinalIgnoreCase))
        {
            if (current.Visible == visible) return (new Uri(current.Endpoint), current, false);

            // Switching mode restarts Edge on the same profile: cookies and sign-ins stay, open pages are reopened.
            reopen = await OpenPagesAsync(new Uri(current.Endpoint), cancellationToken);
            await StopAsync(cancellationToken);
        }

        var started = await LaunchAsync(visible, profile, cancellationToken);
        if (reopen.Length > 0)
        {
            var connection = await BrowserEndpoints.ConnectAsync(started.Endpoint, cancellationToken);
            var blank = (await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken))
                .GetProperty("targetInfos").EnumerateArray()
                .Where(t => t.GetProperty("type").GetString() == "page" && t.GetProperty("url").GetString() == "about:blank")
                .Select(t => t.GetProperty("targetId").GetString()).ToArray();
            foreach (var url in reopen)
                await connection.SendAsync("Target.createTarget", NewTab(url, !visible, front: true), cancellationToken: cancellationToken);
            // The start page is not needed once the previous pages are back.
            foreach (var targetId in blank)
                await connection.SendAsync("Target.closeTarget", new { targetId }, cancellationToken: cancellationToken);
        }

        return (started.Endpoint, started.State, true);
    }

    private static async Task<string[]> OpenPagesAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await BrowserEndpoints.ConnectAsync(endpoint, cancellationToken);
            var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
            return targets.GetProperty("targetInfos").EnumerateArray()
                .Where(t => t.GetProperty("type").GetString() == "page")
                .Select(t => t.GetProperty("url").GetString() ?? string.Empty)
                .Where(u => u.StartsWith("http", StringComparison.OrdinalIgnoreCase) || u.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException or InvalidOperationException)
        {
            return [];
        }
    }

    private static async Task<(Uri Endpoint, State State)> LaunchAsync(bool visible, string profile, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(profile);
        if (ProfileLock.IsHeld(profile))
        {
            // Only the agent uses its default profile, so a process still holding it is left over from an earlier session.
            if (IsDefault(profile)) await ProfileLock.EndAsync(profile, _ => true, cancellationToken);
            if (ProfileLock.IsHeld(profile))
            {
                var ids = string.Join(", ", (ProfileLock.Owners(profile) ?? []).Select(o => o.Id));
                throw new InvalidOperationException(
                    $"Edge (process {ids}) already uses the profile {profile}. Close it and retry.");
            }
        }

        var portFile = Path.Combine(profile, "DevToolsActivePort");
        File.Delete(portFile);
        var info = new ProcessStartInfo(FindEdge())
        {
            UseShellExecute = false,
            CreateNoWindow = !visible,
            WindowStyle = visible ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
        };
        foreach (var argument in new[]
        {
            "--remote-debugging-port=0", $"--user-data-dir={profile}", "--no-first-run", "--no-default-browser-check",
            // Tabs that are still hidden (visible mode, links opening a new tab) keep their timers at full speed.
            "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows",
            visible ? "--new-window" : "--headless=new", "about:blank"
        })
        {
            info.ArgumentList.Add(argument);
        }

        using var launcher = Process.Start(info) ?? throw new InvalidOperationException("Could not start Microsoft Edge.");
        var browser = new ProfileLock.Owner(launcher.Id, launcher.StartTime.ToUniversalTime());
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!File.Exists(portFile))
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Edge did not open its DevTools port. Close other windows using this profile and retry.");
            await Task.Delay(100, cancellationToken);
        }

        var lines = await ReadPortFileAsync(portFile, cancellationToken);
        var endpoint = new Uri($"ws://127.0.0.1:{lines.Port.ToString(CultureInfo.InvariantCulture)}{lines.Path}");
        var state = new State(endpoint.ToString(), profile, visible, DateTime.UtcNow, browser.Id, browser.StartedUtc);
        Directory.CreateDirectory(Root);
        await File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(state), cancellationToken);
        return (endpoint, state);
    }

    private static async Task<(int Port, string Path)> ReadPortFileAsync(string file, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var lines = await File.ReadAllLinesAsync(file, cancellationToken);
                if (lines.Length >= 2 && int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                    && lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
                    return (port, lines[1].Trim());
            }
            catch (IOException) when (attempt < 20)
            {
                // Edge may still be writing the file.
            }

            if (attempt >= 20) throw new InvalidDataException("DevToolsActivePort is not in the expected format.");
            await Task.Delay(50, cancellationToken);
        }
    }

    private static State? ReadState()
    {
        try
        {
            return File.Exists(StateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>The session is alive when its profile still advertises the same port and it accepts connections.</summary>
    private static bool IsAlive(State state)
    {
        var portFile = Path.Combine(state.Profile, "DevToolsActivePort");
        if (!File.Exists(portFile)) return false;
        var endpoint = new Uri(state.Endpoint);
        try
        {
            var lines = File.ReadAllLines(portFile);
            if (lines.Length < 2 || lines[0] != endpoint.Port.ToString(CultureInfo.InvariantCulture)) return false;
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync("127.0.0.1", endpoint.Port).Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (Exception ex) when (ex is IOException or AggregateException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    private static string FindEdge()
    {
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        })
        {
            var candidate = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("Microsoft Edge was not found.");
    }
}
