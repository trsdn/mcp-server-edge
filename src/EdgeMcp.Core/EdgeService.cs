using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeMcp.Core.Browser;
using EdgeMcp.Core.Decisions;

namespace EdgeMcp.Core;

/// <summary>
/// Everything the CLI and the MCP server expose. Every operation attaches to one tab, works and
/// detaches; the DevTools connection is shared per process.
/// </summary>
internal static class EdgeService
{
    // Settling after single commands: a click has 150 ms to show an effect, typing 50 ms; then 30 ms without a change.
    // Fetch and XHR requests the action started may take up to 2 s.
    private const int ClickGraceMs = 150;
    private const int ValueGraceMs = 50;
    private const int QuietMs = 30;
    private const int NoisyPageMs = 250;
    private const int RequestsMs = 2000;

    private static readonly Dictionary<string, string> ActionVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["click"] = "invoke",
        ["type"] = "set-value",
        ["choose"] = "set-value",
        ["toggle"] = "toggle",
        ["select"] = "select"
    };

    public static Task<object> StartAsync(bool? visible, string? profile, CancellationToken cancellationToken) =>
        OwnBrowser.StartAsync(visible, profile, cancellationToken);

    public static Task<object> StopAsync(CancellationToken cancellationToken) => OwnBrowser.StopAsync(cancellationToken);

    public static object Status() => OwnBrowser.Status();

    public static Task<object> SetModeAsync(string mode, CancellationToken cancellationToken) =>
        mode.Trim().ToLowerInvariant() switch
        {
            "visible" => OwnBrowser.SetModeAsync(true, cancellationToken),
            "headless" => OwnBrowser.SetModeAsync(false, cancellationToken),
            _ => throw new ArgumentException("Mode must be visible or headless.")
        };

    /// <summary>
    /// Hands a tab to the user: makes the own session visible (reopening its pages if it ran headless),
    /// brings the tab to the front and reports what the user is asked to do.
    /// </summary>
    public static async Task<object> HandoverAsync(string? tab, string? url, string? message, CancellationToken cancellationToken)
    {
        var status = OwnBrowser.Status();
        var current = await CurrentUrlAsync(tab, cancellationToken);
        // A handover is temporary: the default mode stays as configured.
        await OwnBrowser.SetModeAsync(true, cancellationToken, persist: false);
        var connection = await ConnectAsync(null, null, cancellationToken);
        var address = url ?? current;
        string? target = null;
        // Reopened pages need a moment to report their address again.
        for (var i = 0; i < 40 && target is null && address is not null; i++)
        {
            target = await FindTabAsync(connection, address, cancellationToken);
            if (target is null) await Task.Delay(100, cancellationToken);
        }

        if (target is null && address is not null)
        {
            var created = await connection.SendAsync("Target.createTarget", new { url = address }, cancellationToken: cancellationToken);
            target = created.GetProperty("targetId").GetString();
        }

        if (target is not null)
            await connection.SendAsync("Target.activateTarget", new { targetId = target }, cancellationToken: cancellationToken);
        return new
        {
            handedOver = true,
            tab = target,
            url = url ?? current,
            message,
            wasHeadless = JsonSerializer.SerializeToElement(status).GetProperty("mode").GetString() == "headless",
            note = "The window is visible now. Re-observe after the user is done; call mode headless to hide it again (pages and sign-ins are kept)."
        };
    }

    public static async Task<object> TabsAsync(string? browser, string? cdp, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
        return new
        {
            tabs = Pages(targets).Select(t => new
            {
                tab = t.GetProperty("targetId").GetString(),
                title = t.GetProperty("title").GetString(),
                url = t.GetProperty("url").GetString()
            }).ToArray()
        };
    }

    public static async Task<object> OpenAsync(string url, string? browser, string? cdp, CancellationToken cancellationToken)
    {
        ValidateUrl(url);
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var created = await connection.SendAsync("Target.createTarget", OwnBrowser.NewTab(url, OwnHeadless(browser, cdp), front: false),
            cancellationToken: cancellationToken);
        var tab = created.GetProperty("targetId").GetString()!;
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            await driver.WaitForNavigationAsync(cancellationToken);
            return await DescribeAsync(driver, tab, null, 0, cancellationToken);
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    public static async Task<object> NavigateAsync(string tab, string url, string? browser, string? cdp, CancellationToken cancellationToken)
    {
        ValidateUrl(url);
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            await driver.NavigateAsync(url, cancellationToken);
            return await DescribeAsync(driver, tab, null, 0, cancellationToken);
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    public static async Task<object> CloseAsync(string tab, string? browser, string? cdp, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        try
        {
            await connection.SendAsync("Target.closeTarget", new { targetId = tab }, cancellationToken: cancellationToken);
        }
        catch (CdpException ex) when (WebDriver.IsUnknownTarget(ex))
        {
            throw WebDriver.UnknownTab(tab);
        }

        return new { closed = tab };
    }

    /// <summary>The page as a numbered table of controls plus a version that act checks against.</summary>
    public static async Task<object> ObserveAsync(string tab, string? filter, int limit, string? browser, string? cdp,
        CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            return await DescribeAsync(driver, tab, filter, limit, cancellationToken);
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    /// <summary>Acts on control number n of the latest observation; refuses when the page changed since.</summary>
    public static async Task<object> ActAsync(string tab, int number, string action, string? value, string? version,
        string? browser, string? cdp, CancellationToken cancellationToken)
    {
        if (!ActionVerbs.TryGetValue(action, out var verb))
            throw new ArgumentException($"Action must be one of: {string.Join(", ", ActionVerbs.Keys)}.");
        if (verb == "set-value" && value is null) throw new ArgumentException("type and choose need a value.");
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            var observation = await driver.ObserveAsync(cancellationToken);
            var current = Version(observation);
            if (version is not null && !string.Equals(version, current, StringComparison.Ordinal))
                return new { acted = false, stale = true, version = current, message = "The page changed since that observation; observe again." };
            if (number < 1 || number > observation.Controls.Count)
                throw new ArgumentException($"Control {number} does not exist; the page has {observation.Controls.Count} controls.");
            var control = observation.Controls[number - 1];
            var result = await driver.ActAsync(control, verb, value, cancellationToken);
            if (result is null) return new { acted = false, stale = true, message = "The control is gone; observe again." };
            await SettleAsync(driver, verb == "invoke" ? ClickGraceMs : ValueGraceMs, cancellationToken);
            await driver.WaitForNavigationAsync(cancellationToken);
            var after = await driver.ObserveAsync(cancellationToken);
            return new
            {
                acted = true,
                control = new { n = number, role = control.Element.LocalizedControlType, name = control.Element.Name },
                result,
                page = new { title = after.Title, texts = after.Texts, version = Version(after) }
            };
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    public static async Task<object> RunAsync(DecisionEndpoint endpoint, DecisionEndpoint? escalation, RunLoop.Settings settings,
        string? tab, string? url, bool closeTab, string? browser, string? cdp, Func<string, string?>? environment,
        CancellationToken cancellationToken)
    {
        if ((tab is null) == (url is null))
            throw new ArgumentException("Specify exactly one of tab (from tabs/open) or url (opens a new tab).");
        if (url is not null) ValidateUrl(url);
        _ = RunLoop.ValidatePlan(settings);

        var client = new DecisionModelClient(endpoint, environment: environment);
        client.PrefetchCredentials(cancellationToken);
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var targetId = tab;
        if (url is not null)
        {
            // In visible mode the user watches the run in front.
            var created = await connection.SendAsync("Target.createTarget", OwnBrowser.NewTab(url, OwnHeadless(browser, cdp), front: true),
                cancellationToken: cancellationToken);
            targetId = created.GetProperty("targetId").GetString()!;
        }

        var driver = await WebDriver.AttachAsync(connection, targetId!, cancellationToken);
        var completed = false;
        try
        {
            if (url is not null) await driver.WaitForNavigationAsync(cancellationToken);
            var result = await RunLoop.RunAsync(driver, settings,
                (context, questions, token) => client.ChooseManyAsync(context, questions, token),
                cancellationToken, RunLoop.Escalation(escalation, environment, cancellationToken));
            var outcome = JsonSerializer.SerializeToElement(result).GetProperty("outcome").GetString();
            completed = outcome == "completed";
            return new
            {
                tab = targetId,
                closedTab = closeTab && completed,
                run = result,
                hint = outcome == "completed" ? null
                    : "Not finished. Observe the tab, adjust the plan, act directly, or call handover so the user can take over."
            };
        }
        finally
        {
            await driver.DetachAsync();
            // Keep the tab of an unfinished run so it can be inspected or handed over.
            if (closeTab && completed)
            {
                try
                {
                    await connection.SendAsync("Target.closeTarget", new { targetId }, cancellationToken: CancellationToken.None,
                        timeoutSeconds: 5);
                }
                catch (Exception ex) when (ex is CdpException or TimeoutException or InvalidOperationException)
                {
                    // The tab or the connection is already gone.
                }
            }
        }
    }

    /// <summary>Presses keys (Enter, Tab, Escape, arrows, Control+A, ...), optionally after focusing control n.</summary>
    public static Task<object> KeyAsync(string tab, string keys, int? number, string? version, string? browser, string? cdp,
        CancellationToken cancellationToken) =>
        WithControlsAsync(tab, version, browser, cdp, cancellationToken, async (driver, controls) =>
            await driver.PressAsync(number is null ? null : Pick(controls, number.Value), keys, cancellationToken));

    /// <summary>Scrolls the page, or the area under control n.</summary>
    public static Task<object> ScrollAsync(string tab, string direction, int amount, int? number, string? browser, string? cdp,
        CancellationToken cancellationToken) =>
        WithControlsAsync(tab, null, browser, cdp, cancellationToken, async (driver, controls) =>
            await driver.ScrollAsync(number is null ? null : Pick(controls, number.Value), direction, amount, cancellationToken));

    /// <summary>Puts local files into the file input of control n (a file upload control or its label/button).</summary>
    public static Task<object> UploadAsync(string tab, int number, IReadOnlyList<string> files, string? version, string? browser,
        string? cdp, CancellationToken cancellationToken) =>
        WithControlsAsync(tab, version, browser, cdp, cancellationToken, async (driver, controls) =>
            await driver.UploadAsync(Pick(controls, number), files, cancellationToken));

    /// <summary>Drags control n onto control m.</summary>
    public static Task<object> DragAsync(string tab, int from, int to, string? version, string? browser, string? cdp,
        CancellationToken cancellationToken) =>
        WithControlsAsync(tab, version, browser, cdp, cancellationToken, async (driver, controls) =>
            await driver.DragAsync(Pick(controls, from), Pick(controls, to), cancellationToken));

    /// <summary>Waits until a text appears (or, with gone, disappears) in the page or its frames.</summary>
    public static async Task<object> WaitAsync(string tab, string text, bool gone, int timeoutMs, string? browser, string? cdp,
        CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            return await driver.WaitForTextAsync(text, gone, timeoutMs, cancellationToken);
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    private static async Task<object> WithControlsAsync(string tab, string? version, string? browser, string? cdp,
        CancellationToken cancellationToken, Func<WebDriver, IReadOnlyList<RunLoop.Control>, Task<object>> work)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            var observation = await driver.ObserveAsync(cancellationToken);
            var current = Version(observation);
            if (version is not null && !string.Equals(version, current, StringComparison.Ordinal))
                return new { acted = false, stale = true, version = current, message = "The page changed since that observation; observe again." };
            await driver.WatchAsync(cancellationToken);
            var result = await work(driver, observation.Controls);
            await SettleAsync(driver, ClickGraceMs, cancellationToken);
            var after = await driver.ObserveAsync(cancellationToken);
            return new { acted = true, result, page = new { title = after.Title, texts = after.Texts, version = Version(after) } };
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    /// <summary>
    /// Waits for the page to stop changing after an action (see <see cref="WebDriver.WaitQuietAsync"/>); when it
    /// cannot tell, waits the rest of the fixed time the commands used before.
    /// </summary>
    private static async Task SettleAsync(WebDriver driver, int graceMs, CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        if (await driver.WaitQuietAsync(graceMs, QuietMs, graceMs + NoisyPageMs, RequestsMs, cancellationToken)) return;
        var left = ClickGraceMs - (int)timer.ElapsedMilliseconds;
        if (left > 0) await Task.Delay(left, cancellationToken);
    }

    private static RunLoop.Control Pick(IReadOnlyList<RunLoop.Control> controls, int number) =>
        number >= 1 && number <= controls.Count
            ? controls[number - 1]
            : throw new ArgumentException($"Control {number} does not exist; the page has {controls.Count} controls.");

    public static async Task<object> ScreenshotAsync(string tab, string? path, string? browser, string? cdp,
        CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(browser, cdp, cancellationToken);
        var driver = await WebDriver.AttachAsync(connection, tab, cancellationToken);
        try
        {
            var bytes = await driver.ScreenshotAsync(cancellationToken);
            path = Path.GetFullPath(path ?? Path.Combine(Path.GetTempPath(), "edgemcp",
                $"shot-{DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken);
            return new { path, bytes = bytes.Length };
        }
        finally
        {
            await driver.DetachAsync();
        }
    }

    internal static string Version(RunLoop.Observation observation)
    {
        var text = new StringBuilder(observation.Title);
        foreach (var control in observation.Controls)
            text.Append('|').Append(control.Element.LocalizedControlType).Append(':').Append(control.Element.Name)
                .Append(control.Element.IsEnabled ? '1' : '0');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..12].ToLowerInvariant();
    }

    private static async Task<object> DescribeAsync(WebDriver driver, string tab, string? filter, int limit,
        CancellationToken cancellationToken)
    {
        var observation = await driver.ObserveAsync(cancellationToken);
        var controls = observation.Controls.Select((c, i) => new
        {
            n = i + 1,
            role = c.Element.LocalizedControlType,
            name = c.Element.Name,
            enabled = c.Element.IsEnabled ? (bool?)null : false,
            inFrame = c.Element.AutomationId == "frame" ? true : (bool?)null
        });
        if (!string.IsNullOrWhiteSpace(filter))
            controls = controls.Where(c => c.name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || c.role.Contains(filter, StringComparison.OrdinalIgnoreCase));
        var list = controls.ToList();
        return new
        {
            tab,
            title = observation.Title,
            version = Version(observation),
            texts = observation.Texts,
            total = observation.Controls.Count,
            controls = limit > 0 ? list.Take(limit).ToList() : list
        };
    }

    private static bool? OwnHeadless(string? browser, string? cdp) =>
        BrowserEndpoints.IsOwn(browser, cdp) ? OwnBrowser.RunningHeadless : null;

    private static async Task<CdpConnection> ConnectAsync(string? browser, string? cdp, CancellationToken cancellationToken) =>
        await BrowserEndpoints.ConnectAsync(await BrowserEndpoints.ResolveAsync(browser, cdp, null, cancellationToken), cancellationToken);

    private static async Task<string?> CurrentUrlAsync(string? tab, CancellationToken cancellationToken)
    {
        if (tab is null) return null;
        try
        {
            var connection = await ConnectAsync(null, null, cancellationToken);
            var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
            return Pages(targets).FirstOrDefault(t => t.GetProperty("targetId").GetString() == tab)
                is { ValueKind: JsonValueKind.Object } page ? page.GetProperty("url").GetString() : null;
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string?> FindTabAsync(CdpConnection connection, string? url, CancellationToken cancellationToken)
    {
        if (url is null) return null;
        var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
        return Pages(targets).FirstOrDefault(t => t.GetProperty("url").GetString() == url)
            is { ValueKind: JsonValueKind.Object } page ? page.GetProperty("targetId").GetString() : null;
    }

    private static IEnumerable<JsonElement> Pages(JsonElement targets) =>
        targets.GetProperty("targetInfos").EnumerateArray().Where(t => t.GetProperty("type").GetString() == "page");

    private static void ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https" or "file" or "data"))
            throw new ArgumentException("The address must be an absolute http, https, file or data URL.");
    }
}
