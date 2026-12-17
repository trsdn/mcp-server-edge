using System.Globalization;

namespace EdgeMcp.Core.Browser;

/// <summary>Finds and reuses the DevTools endpoint of a locally running Edge or Chrome.</summary>
internal static class BrowserEndpoints
{
    private static readonly Dictionary<string, string[]> UserDataDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["edge"] = ["Microsoft", "Edge", "User Data"],
        ["edge-beta"] = ["Microsoft", "Edge Beta", "User Data"],
        ["edge-dev"] = ["Microsoft", "Edge Dev", "User Data"],
        ["edge-canary"] = ["Microsoft", "Edge SxS", "User Data"],
        ["chrome"] = ["Google", "Chrome", "User Data"]
    };

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CdpConnection? shared;

    /// <summary>
    /// Resolves the browser WebSocket from an explicit endpoint, EDGEMCP_CDP_ENDPOINT, or the
    /// DevToolsActivePort file the browser writes when remote debugging is allowed.
    /// </summary>
    public static Uri Resolve(string? browser, string? endpoint, Func<string, string?>? environment = null)
    {
        endpoint ??= (environment ?? Environment.GetEnvironmentVariable)("EDGEMCP_CDP_ENDPOINT");
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var explicitUri) || explicitUri.Scheme != "ws" || !explicitUri.IsLoopback)
                throw new ArgumentException("--cdp must be a loopback ws:// DevTools browser endpoint.");
            return explicitUri;
        }

        browser = browser!.Trim();
        if (!UserDataDirectories.TryGetValue(browser, out var parts))
            throw new ArgumentException($"--browser must be own or one of: {string.Join(", ", UserDataDirectories.Keys)}.");
        var file = Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), .. parts, "DevToolsActivePort"]);
        if (!File.Exists(file))
            throw new InvalidOperationException(
                $"Remote debugging is not enabled for {browser}. Open {(browser.StartsWith("edge", StringComparison.Ordinal) ? "edge" : "chrome")}://inspect, " +
                "choose Remote debugging and allow it for this browser instance.");
        var lines = File.ReadAllLines(file);
        if (lines.Length < 2 || !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535 || !lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
            throw new InvalidDataException("DevToolsActivePort is not in the expected format.");
        return new Uri($"ws://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}{lines[1].Trim()}");
    }

    /// <summary>Returns one shared connection per process; the background service keeps it warm.</summary>
    public static async Task<CdpConnection> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (shared is { IsOpen: true } open && open.Endpoint == endpoint) return open;
            if (shared is not null) await shared.DisposeAsync();
            shared = null;
            try
            {
                shared = await CdpConnection.ConnectAsync(endpoint, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "The browser did not accept the debugging connection within 2 minutes. Edge shows an approval " +
                    "dialog for each new connection: click Allow, then run the command again.");
            }

            return shared;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Picks the endpoint: an explicit or configured one, a named browser profile that allowed remote
    /// debugging, or by default the agent's own Edge session (started on demand).
    /// </summary>
    public static async Task<Uri> ResolveAsync(string? browser, string? endpoint, Func<string, string?>? environment,
        CancellationToken cancellationToken)
    {
        if (IsOwn(browser, endpoint, environment)) return await OwnBrowser.ResolveAsync(cancellationToken);
        return Resolve(browser, endpoint ?? (environment ?? Environment.GetEnvironmentVariable)("EDGEMCP_CDP_ENDPOINT"), environment);
    }

    /// <summary>True when commands go to the agent's own session, not to another browser or a configured endpoint.</summary>
    public static bool IsOwn(string? browser, string? endpoint, Func<string, string?>? environment = null) =>
        string.IsNullOrWhiteSpace(endpoint ?? (environment ?? Environment.GetEnvironmentVariable)("EDGEMCP_CDP_ENDPOINT"))
        && (string.IsNullOrWhiteSpace(browser) || browser.Trim().Equals("own", StringComparison.OrdinalIgnoreCase));

    public static async Task<object> ListTabsAsync(string? browser, string? endpoint, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(await ResolveAsync(browser, endpoint, null, cancellationToken), cancellationToken);
        var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
        return new
        {
            tabs = targets.GetProperty("targetInfos").EnumerateArray()
                .Where(t => t.GetProperty("type").GetString() == "page")
                .Select(t => new
                {
                    tab = t.GetProperty("targetId").GetString(),
                    title = t.GetProperty("title").GetString(),
                    url = t.GetProperty("url").GetString()
                })
                .ToArray()
        };
    }
}

