using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeMcp.Core;
using EdgeMcp.Core.Decisions;
using ModelContextProtocol.Server;

namespace EdgeMcp.McpServer;

[McpServerToolType]
public sealed class EdgeTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "edge_start")]
    [Description("Start or return the agent's own Edge session (separate persistent profile). visible shows a window the user can watch; default follows edge_mode.")]
    public static Task<string> Start(bool? visible = null, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.StartAsync(visible, null, cancellationToken));

    [McpServerTool(Name = "edge_stop")]
    [Description("Close the agent's own Edge session.")]
    public static Task<string> Stop(CancellationToken cancellationToken = default) => Run(() => EdgeService.StopAsync(cancellationToken));

    [McpServerTool(Name = "edge_status")]
    [Description("Whether the own Edge session runs, its mode and the default mode.")]
    public static Task<string> Status() => Run(() => Task.FromResult(EdgeService.Status()));

    [McpServerTool(Name = "edge_mode")]
    [Description("Set the default mode to visible (the user can watch and step in) or headless, switching a running session; Edge restarts on the same profile and reopens its pages.")]
    public static Task<string> Mode([Description("visible or headless")] string mode, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.SetModeAsync(mode, cancellationToken));

    [McpServerTool(Name = "edge_handover")]
    [Description("Hand a page to the user (sign-in, captcha, unclear state): makes the session visible and brings the tab to the front. Tell the user the message, then observe again when they are done.")]
    public static Task<string> Handover(string? tab = null, string? url = null, string? message = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.HandoverAsync(tab, url, message, cancellationToken));

    [McpServerTool(Name = "edge_tabs")]
    [Description("List tabs of the own Edge session (or of browser edge/chrome with remote debugging allowed in edge://inspect).")]
    public static Task<string> Tabs(string? browser = null, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.TabsAsync(browser, null, cancellationToken));

    [McpServerTool(Name = "edge_open")]
    [Description("Open an address in a new background tab and return its numbered controls.")]
    public static Task<string> Open(string url, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.OpenAsync(url, null, null, cancellationToken));

    [McpServerTool(Name = "edge_navigate")]
    [Description("Navigate an open tab (id from edge_open or edge_tabs) to an address and return its numbered controls. To start browsing, use edge_open.")]
    public static Task<string> Navigate(string tab, string url, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.NavigateAsync(tab, url, null, null, cancellationToken));

    [McpServerTool(Name = "edge_close")]
    [Description("Close a tab.")]
    public static Task<string> Close(string tab, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.CloseAsync(tab, null, null, cancellationToken));

    [McpServerTool(Name = "edge_observe")]
    [Description("Read a tab as a numbered table of controls (role, name), visible headings/status texts and a version for edge_act. Field values are never read.")]
    public static Task<string> Observe(string tab, string? filter = null, int limit = 0, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.ObserveAsync(tab, filter, limit, null, null, cancellationToken));

    [McpServerTool(Name = "edge_act")]
    [Description("Act on control n from edge_observe: click, type (value), choose (list option by text), toggle or select. Pass version to refuse acting on a changed page.")]
    public static Task<string> Act(string tab, int n, string action, string? value = null, string? version = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.ActAsync(tab, n, action, value, version, null, null, cancellationToken));

    [McpServerTool(Name = "edge_run")]
    [Description("Complete a planned multi-step page journey in one call. Pass url (opens a tab) or tab, the goal, ordered steps (one control action each, use visible labels) and values (text slots; only slot names reach the model). System One decides each step; unsure steps are re-asked with Luna (escalate auto|luna|ms11|none|model; default: the escalation saved with `edgecli decision set --escalate`, else auto). An unfinished run keeps its tab for edge_observe or edge_handover. Requires allowCloud with permission to send the goal, steps, page title and control labels.")]
    public static Task<string> RunPlan(string goal, string? url = null, string? tab = null, string[]? steps = null,
        JsonElement? values = null, bool closeTab = false, string? escalate = null, string? model = null, int maxSteps = 8,
        double threshold = 0.75, bool allowCloud = false, CancellationToken cancellationToken = default) =>
        Run(() =>
        {
            var state = DecisionConfiguration.Load();
            var endpoint = DecisionConfiguration.ResolveForCall(state, allowCloud, model);
            var settings = new RunLoop.Settings(goal, RunLoop.ParseValues(values?.GetRawText()), maxSteps, threshold, Steps: steps);
            return EdgeService.RunAsync(endpoint, RunLoop.ResolveEscalation(state, endpoint, allowCloud, escalate), settings,
                tab, url, closeTab, null, null, null, cancellationToken);
        });

    [McpServerTool(Name = "edge_key")]
    [Description("Press keys in a tab: Enter, Tab, Escape, Backspace, Delete, Space, arrows, Home, End, PageUp/PageDown, F5, letters/digits, chords like Control+A or Shift+Tab (space-separated for sequences). n focuses that control first.")]
    public static Task<string> Key(string tab, string keys, int? n = null, string? version = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.KeyAsync(tab, keys, n, version, null, null, cancellationToken));

    [McpServerTool(Name = "edge_scroll")]
    [Description("Scroll the page (or the scrollable area under control n) down, up, left or right by amount pixels; reports whether the page bottom was reached.")]
    public static Task<string> Scroll(string tab, string direction = "down", int amount = 600, int? n = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.ScrollAsync(tab, direction, amount, n, null, null, cancellationToken));

    [McpServerTool(Name = "edge_upload")]
    [Description("Put local files into the file upload control n (from edge_observe; hidden inputs behind styled buttons are listed too). Files must exist on this machine.")]
    public static Task<string> Upload(string tab, int n, string[] files, string? version = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.UploadAsync(tab, n, files, version, null, null, cancellationToken));

    [McpServerTool(Name = "edge_drag")]
    [Description("Drag control `from` onto control `to` (numbers from edge_observe): HTML5 drag-and-drop for draggable sources, otherwise a mouse drag.")]
    public static Task<string> Drag(string tab, int from, int to, string? version = null,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.DragAsync(tab, from, to, version, null, null, cancellationToken));

    [McpServerTool(Name = "edge_wait")]
    [Description("Wait until a text appears in the page or its frames (gone: until it disappears), up to timeoutMs.")]
    public static Task<string> Wait(string tab, string text, bool gone = false, int timeoutMs = 10_000,
        CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.WaitAsync(tab, text, gone, timeoutMs, null, null, cancellationToken));

    [McpServerTool(Name = "edge_screenshot")]
    [Description("Save a PNG of a tab and return the file path.")]
    public static Task<string> Screenshot(string tab, string? path = null, CancellationToken cancellationToken = default) =>
        Run(() => EdgeService.ScreenshotAsync(tab, path, null, null, cancellationToken));

    private static async Task<string> Run(Func<Task<object>> operation)
    {
        try
        {
            return JsonSerializer.Serialize(new { success = true, item = await operation() }, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JsonSerializer.Serialize(new { success = false, error = ex.Message, isError = true }, JsonOptions);
        }
    }
}
