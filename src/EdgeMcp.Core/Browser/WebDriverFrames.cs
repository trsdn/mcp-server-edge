using System.Globalization;
using System.Text.Json;

namespace EdgeMcp.Core.Browser;

/// <summary>
/// Drives one browser tab for <see cref="RunLoop"/> and the single-step commands: reads actionable controls of the
/// page and of its iframes (in-process frames and out-of-process cross-site frames) in isolated JavaScript worlds,
/// and acts with trusted input events at page coordinates, falling back to DOM events when an element is covered.
/// </summary>
internal sealed class WebDriver : RunLoop.IDriver
{
    private const string WorldName = "edgemcp";
    private const int AckWaitMs = 150;
    private const int FrameIdStride = 100_000;
    private const int MaxFrames = 12;
    private const int MaxControls = 250;

    private readonly CdpConnection connection;
    private readonly string pageSession;
    private readonly Dictionary<string, int> frameKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Frame> framesByKey = [];
    private readonly Dictionary<string, string> oopifSessions = new(StringComparer.Ordinal);
    private readonly RequestTracker requests = new();
    private readonly Dictionary<string, IDisposable> networkSessions = new(StringComparer.Ordinal);
    private Frame? watched;

    /// <summary>A document the driver reads: the page itself or one iframe.</summary>
    private sealed class Frame
    {
        public required string FrameId { get; init; }

        public required string Session { get; init; }

        public int? ContextId { get; set; }

        public double OffsetX { get; set; }

        public double OffsetY { get; set; }
    }

    private WebDriver(CdpConnection connection, string sessionId, string targetId)
    {
        this.connection = connection;
        pageSession = sessionId;
        TargetId = targetId;
    }

    public string TargetId { get; }

    public static async Task<WebDriver> AttachAsync(CdpConnection connection, string targetId, CancellationToken cancellationToken)
    {
        JsonElement attached;
        try
        {
            attached = await connection.SendAsync("Target.attachToTarget", new { targetId, flatten = true },
                cancellationToken: cancellationToken);
        }
        catch (CdpException ex) when (IsUnknownTarget(ex))
        {
            throw UnknownTab(targetId);
        }

        return new WebDriver(connection, attached.GetProperty("sessionId").GetString()!, targetId);
    }

    internal static bool IsUnknownTarget(CdpException ex) =>
        ex.Message.Contains("No target with given id", StringComparison.OrdinalIgnoreCase);

    internal static ArgumentException UnknownTab(string tab) =>
        new($"Tab '{tab}' is not open in this browser. Use a tab id returned by open or tabs (edge_open/edge_tabs, edgecli open/tabs).");

    public async Task DetachAsync()
    {
        foreach (var subscription in networkSessions.Values) subscription.Dispose();
        networkSessions.Clear();
        foreach (var session in oopifSessions.Values.Append(pageSession))
        {
            try
            {
                await connection.SendAsync("Target.detachFromTarget", new { sessionId = session }, timeoutSeconds: 5);
            }
            catch (Exception ex) when (ex is CdpException or TimeoutException or InvalidOperationException)
            {
                // The tab or frame may already be gone; nothing remains attached in that case.
            }
        }
    }

    private Frame Main => GetFrame(TargetId, pageSession);

    private Frame GetFrame(string frameId, string session)
    {
        if (!frameKeys.TryGetValue(frameId, out var key))
        {
            key = frameKeys.Count;
            frameKeys[frameId] = key;
        }

        if (!framesByKey.TryGetValue(key, out var frame) || frame.Session != session)
        {
            frame = new Frame { FrameId = frameId, Session = session };
            framesByKey[key] = frame;
        }

        return frame;
    }

    private void ResetContexts()
    {
        foreach (var frame in framesByKey.Values) frame.ContextId = null;
    }

    /// <summary>Navigates the tab and waits until the new document has loaded.</summary>
    public async Task NavigateAsync(string url, CancellationToken cancellationToken)
    {
        var before = (await EvaluateAsync(Main, "location.href", cancellationToken)).GetString();
        var navigation = await connection.SendAsync("Page.navigate", new { url }, pageSession, cancellationToken);
        if (navigation.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } text)
            throw new InvalidOperationException($"Navigation failed: {text}");
        ResetContexts();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, cancellationToken);
            try
            {
                var page = await EvaluateAsync(Main, "({ href: location.href, ready: document.readyState })", cancellationToken);
                var href = page.GetProperty("href").GetString();
                if ((href != before || before == url) && page.GetProperty("ready").GetString() != "loading") return;
            }
            catch (CdpException)
            {
                ResetContexts();
            }
        }

        throw new TimeoutException("The page did not finish loading within 30 seconds.");
    }

    public async Task<byte[]> ScreenshotAsync(CancellationToken cancellationToken)
    {
        var shot = await connection.SendAsync("Page.captureScreenshot", new { format = "png" }, pageSession, cancellationToken);
        return Convert.FromBase64String(shot.GetProperty("data").GetString()!);
    }

    /// <summary>A new tab starts on about:blank; wait until the requested document is loading or loaded.</summary>
    public async Task WaitForNavigationAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var page = await EvaluateAsync(Main, "({ href: location.href, ready: document.readyState })", cancellationToken);
                if (page.GetProperty("href").GetString() is { } href && href != "about:blank"
                    && page.GetProperty("ready").GetString() != "loading")
                    return;
            }
            catch (CdpException)
            {
                ResetContexts();
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("The page did not finish loading within 20 seconds.");
    }

    public async Task<RunLoop.Observation> ObserveAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                var page = await EvaluateAsync(Main, WebScripts.ObserveNotingNoise, cancellationToken);
                if (page.GetProperty("ready").GetString() == "loading" && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                var controls = new List<RunLoop.Control>();
                var texts = new List<string>();
                Collect(Main, page, controls, texts);
                foreach (var frame in await ChildFramesAsync(cancellationToken))
                {
                    if (controls.Count >= MaxControls) break;
                    try
                    {
                        Collect(frame, await EvaluateAsync(frame, WebScripts.ObserveNotingNoise, cancellationToken), controls, texts);
                    }
                    catch (CdpException)
                    {
                        // A frame that navigates or disappears mid-read is skipped; the next observation sees it.
                        frame.ContextId = null;
                    }
                }

                return new RunLoop.Observation(page.GetProperty("title").GetString() ?? string.Empty,
                    controls.Take(MaxControls).ToList(), texts.Take(30).ToList());
            }
            catch (CdpException) when (DateTime.UtcNow < deadline)
            {
                // Navigation destroys the isolated worlds; create them again for the new document.
                ResetContexts();
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private void Collect(Frame frame, JsonElement page, List<RunLoop.Control> controls, List<string> texts)
    {
        var key = frameKeys[frame.FrameId];
        var inFrame = frame.FrameId != TargetId;
        foreach (var item in page.GetProperty("items").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString() ?? string.Empty;
            controls.Add(new RunLoop.Control(new ControlSummary
            {
                Name = name,
                ControlType = item.GetProperty("controlType").GetInt32(),
                LocalizedControlType = item.GetProperty("role").GetString() ?? string.Empty,
                IsEnabled = item.GetProperty("enabled").GetBoolean(),
                IsPassword = item.GetProperty("password").GetBoolean(),
                RuntimeId = [key * FrameIdStride + item.GetProperty("id").GetInt32()],
                Patterns = item.GetProperty("patterns").EnumerateArray().Select(p => p.GetString()!).ToArray(),
                AutomationId = inFrame ? "frame" : string.Empty
            }, key));
        }

        texts.AddRange(page.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!));
    }

    /// <summary>
    /// Visible child frames with their offset in page coordinates: in-process frames from the frame tree and
    /// cross-site frames that Edge runs in their own process (separate DevTools targets).
    /// </summary>
    private async Task<List<Frame>> ChildFramesAsync(CancellationToken cancellationToken)
    {
        var frames = new List<Frame>();
        var tree = await connection.SendAsync("Page.getFrameTree", sessionId: pageSession, cancellationToken: cancellationToken);
        var pending = new Stack<JsonElement>();
        if (tree.GetProperty("frameTree").TryGetProperty("childFrames", out var children))
            foreach (var child in children.EnumerateArray()) pending.Push(child);
        while (pending.Count > 0 && frames.Count < MaxFrames)
        {
            var node = pending.Pop();
            var frameId = node.GetProperty("frame").GetProperty("id").GetString()!;
            if (await OffsetAsync(frameId, cancellationToken) is { } offset)
            {
                var frame = GetFrame(frameId, pageSession);
                (frame.OffsetX, frame.OffsetY) = offset;
                frames.Add(frame);
            }

            if (node.TryGetProperty("childFrames", out var nested))
                foreach (var child in nested.EnumerateArray()) pending.Push(child);
        }

        var targets = await connection.SendAsync("Target.getTargets", cancellationToken: cancellationToken);
        foreach (var target in targets.GetProperty("targetInfos").EnumerateArray())
        {
            if (frames.Count >= MaxFrames) break;
            if (target.GetProperty("type").GetString() != "iframe") continue;
            var frameId = target.GetProperty("targetId").GetString()!;
            // Only frames owned by this page have an owner element here.
            if (await OffsetAsync(frameId, cancellationToken) is not { } offset) continue;
            if (!oopifSessions.TryGetValue(frameId, out var session))
            {
                var attached = await connection.SendAsync("Target.attachToTarget", new { targetId = frameId, flatten = true },
                    cancellationToken: cancellationToken);
                session = attached.GetProperty("sessionId").GetString()!;
                oopifSessions[frameId] = session;
            }

            var frame = GetFrame(frameId, session);
            (frame.OffsetX, frame.OffsetY) = offset;
            frames.Add(frame);
        }

        return frames;
    }

    /// <summary>Top-left of the frame's content box in page coordinates, or null when it is not visible here.</summary>
    private async Task<(double X, double Y)?> OffsetAsync(string frameId, CancellationToken cancellationToken)
    {
        try
        {
            var owner = await connection.SendAsync("DOM.getFrameOwner", new { frameId }, pageSession, cancellationToken, 5);
            var box = await connection.SendAsync("DOM.getBoxModel", new { backendNodeId = owner.GetProperty("backendNodeId").GetInt32() },
                pageSession, cancellationToken, 5);
            var content = box.GetProperty("model").GetProperty("content").EnumerateArray().Select(v => v.GetDouble()).ToArray();
            var width = box.GetProperty("model").GetProperty("width").GetDouble();
            var height = box.GetProperty("model").GetProperty("height").GetDouble();
            return width < 2 || height < 2 ? null : (content[0], content[1]);
        }
        catch (CdpException)
        {
            return null;
        }
    }

    private (Frame Frame, int LocalId) Locate(RunLoop.Control control)
    {
        var id = control.Element.RuntimeId.Single();
        var key = id / FrameIdStride;
        if (!framesByKey.TryGetValue(key, out var frame))
            throw new InvalidOperationException("The control's frame is gone; observe again.");
        return (frame, id % FrameIdStride);
    }

    public async Task<object?> ActAsync(RunLoop.Control control, string verb, string? value, CancellationToken cancellationToken)
    {
        var (frame, id) = Locate(control);
        JsonElement target;
        try
        {
            await TrackRequestsAsync(frame.Session, cancellationToken);
            // The watch starts in the same evaluation, so changes made by typing are counted too.
            target = await EvaluateAsync(frame,
                $"(({WebScripts.Watch})(), ({WebScripts.Prepare})({id.ToString(CultureInfo.InvariantCulture)}, {JsonSerializer.Serialize(verb)}, {JsonSerializer.Serialize(value)}))",
                cancellationToken);
            watched = frame;
        }
        catch (CdpException)
        {
            return null;
        }

        if (target.TryGetProperty("stale", out _)) return null;
        if (target.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
        if (verb == "set-value") return new { action = verb, method = target.GetProperty("method").GetString() };

        if (target.GetProperty("hit").GetBoolean())
        {
            var (x, y, session) = await PointAsync(frame, target.GetProperty("x").GetDouble(), target.GetProperty("y").GetDouble(),
                cancellationToken);
            await MouseAsync(session, cancellationToken, ("mouseMoved", x, y, 0), ("mousePressed", x, y, 1), ("mouseReleased", x, y, 0));
            return new { action = verb, method = "mouse" };
        }

        await EvaluateAsync(frame, $"({WebScripts.DomClick})({id.ToString(CultureInfo.InvariantCulture)})", cancellationToken);
        return new { action = verb, method = "dom" };
    }

    /// <summary>Starts counting DOM changes and requests in the page, before an action that does not go through ActAsync.</summary>
    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        try
        {
            await TrackRequestsAsync(pageSession, cancellationToken);
            await EvaluateAsync(Main, $"({WebScripts.Watch})()", cancellationToken);
            watched = Main;
        }
        catch (CdpException)
        {
            watched = null;
        }
    }

    /// <summary>
    /// Waits in the document of the last action (or, without one, the page from now on) until no DOM change has
    /// happened for quietMs, or none at all within graceMs of the watch start, and no fetch or XHR request started
    /// since is still running or ended less than quietMs ago. Gives up at capMs, or at busyCapMs while requests run.
    /// The page only counts changes; the timing runs here, because hidden tabs throttle page timers.
    /// </summary>
    public async Task<bool> WaitQuietAsync(int graceMs, int quietMs, int capMs, int busyCapMs, CancellationToken cancellationToken)
    {
        var frame = watched;
        watched = null;
        try
        {
            if (frame is null)
            {
                frame = Main;
                await TrackRequestsAsync(pageSession, cancellationToken);
                await EvaluateAsync(frame, $"({WebScripts.Watch})()", cancellationToken);
            }

            var quiet = quietMs.ToString(CultureInfo.InvariantCulture);
            var grace = graceMs.ToString(CultureInfo.InvariantCulture);
            while (true)
            {
                var (running, idle, sinceLastEnd) = requests.State();
                var networkQuiet = NetworkQuiet(running, sinceLastEnd, quietMs);
                var state = await EvaluateAsync(frame,
                    $"({WebScripts.WatchWait})({quiet}, {grace}, {(networkQuiet ? "true" : "false")})", cancellationToken);
                if (state.ValueKind != JsonValueKind.Object) return false;
                var step = NextQuietStep(state.GetProperty("wait").GetDouble(), state.GetProperty("elapsed").GetDouble(),
                    running, sinceLastEnd, quietMs, capMs, busyCapMs);
                if (step.Done) return true;
                if (step.GiveUp)
                {
                    // A page that never stops changing (tickers, carousels): let the caller compare observations.
                    await EvaluateAsync(frame, WebScripts.Unwatch, cancellationToken);
                    return false;
                }

                var delay = Task.Delay((int)Math.Ceiling(step.DelayMs), cancellationToken);
                // While requests run, wake up as soon as the last one ends.
                await (running > 0 ? Task.WhenAny(idle, delay) : delay);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (CdpException)
        {
            // Navigation replaced the document and its watch.
            return false;
        }
    }

    private static bool NetworkQuiet(int running, double? sinceLastEndMs, int quietMs) =>
        running == 0 && (sinceLastEndMs is null || sinceLastEndMs >= quietMs);

    /// <summary>
    /// One turn of <see cref="WaitQuietAsync"/>: done once the page (pageWaitMs, from the page) and the network are
    /// quiet. Gives up at capMs after the watch started, at busyCapMs while requests run, and capMs after the last
    /// request ended, so a slow answer still gets time to render; otherwise says how long to wait.
    /// </summary>
    internal static (bool Done, bool GiveUp, double DelayMs) NextQuietStep(double pageWaitMs, double elapsedMs, int running,
        double? sinceLastEndMs, int quietMs, int capMs, int busyCapMs)
    {
        if (pageWaitMs <= 0 && NetworkQuiet(running, sinceLastEndMs, quietMs)) return (true, false, 0);
        var limit = running > 0 ? Math.Max(capMs, busyCapMs)
            : sinceLastEndMs is { } sinceEnd ? Math.Max(capMs, elapsedMs - sinceEnd + capMs)
            : capMs;
        var left = limit - elapsedMs;
        if (left <= 0) return (false, true, 0);
        var wait = running > 0 ? left : Math.Max(pageWaitMs, quietMs - (sinceLastEndMs ?? quietMs));
        return (false, false, Math.Max(1, Math.Min(wait, left)));
    }

    /// <summary>Counts the fetch and XHR requests of a document from now on; enables network events on its session once.</summary>
    private async Task TrackRequestsAsync(string session, CancellationToken cancellationToken)
    {
        requests.Reset();
        if (networkSessions.ContainsKey(session)) return;
        var subscription = connection.Listen(session, requests.OnEvent);
        try
        {
            // Only the events are needed: no response bodies kept, no post data in the events.
            await connection.SendAsync("Network.enable", new { maxTotalBufferSize = 0, maxResourceBufferSize = 0, maxPostDataSize = 0 },
                session, cancellationToken, timeoutSeconds: 5);
            networkSessions[session] = subscription;
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException)
        {
            // Without network events the DOM alone decides, as before.
            subscription.Dispose();
        }
    }

    /// <summary>
    /// Where to send input for a point inside a frame. Cross-site frames run in their own process and take input on
    /// their own session in frame coordinates, which also works in background tabs. In-process frames take page
    /// coordinates; their owner element is scrolled into view first so the point is on screen.
    /// </summary>
    private async Task<(double X, double Y, string Session)> PointAsync(Frame frame, double x, double y, CancellationToken cancellationToken)
    {
        if (frame.Session != pageSession) return (x, y, frame.Session);
        if (frame.FrameId == TargetId) return (x, y, pageSession);
        try
        {
            var owner = await connection.SendAsync("DOM.getFrameOwner", new { frameId = frame.FrameId }, pageSession, cancellationToken, 5);
            await connection.SendAsync("DOM.scrollIntoViewIfNeeded", new { backendNodeId = owner.GetProperty("backendNodeId").GetInt32() },
                pageSession, cancellationToken, 5);
        }
        catch (CdpException)
        {
            // The offset below still reflects the frame position; a failed scroll leaves it unchanged.
        }

        if (await OffsetAsync(frame.FrameId, cancellationToken) is { } offset) (frame.OffsetX, frame.OffsetY) = offset;
        return (x + frame.OffsetX, y + frame.OffsetY, pageSession);
    }

    /// <summary>
    /// Background tabs acknowledge input only with their next frame, which can take seconds although the event is
    /// handled at once. Keep the order, wait briefly, do not wait for the acknowledgement.
    /// </summary>
    private async Task MouseAsync(string session, CancellationToken cancellationToken, params (string Type, double X, double Y, int Buttons)[] events)
    {
        var replies = new List<Task<JsonElement>>(events.Length);
        foreach (var (type, x, y, buttons) in events)
        {
            object parameters = type == "mouseMoved"
                ? new { type, x, y, buttons }
                : new { type, x, y, button = "left", buttons, clickCount = 1 };
            replies.Add(await connection.PostAsync("Input.dispatchMouseEvent", parameters, session, cancellationToken));
        }

        await Settle(replies, cancellationToken);
    }

    private static async Task Settle(List<Task<JsonElement>> replies, CancellationToken cancellationToken)
    {
        var acknowledged = Task.WhenAll(replies);
        await Task.WhenAny(acknowledged, Task.Delay(AckWaitMs, cancellationToken));
        _ = acknowledged.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Presses keys such as Enter, Tab, Escape, ArrowDown or Control+A, optionally after focusing a control.</summary>
    public async Task<object> PressAsync(RunLoop.Control? control, string keys, CancellationToken cancellationToken)
    {
        var parsed = KeyChords.Parse(keys);
        if (control is not null)
        {
            var (frame, id) = Locate(control);
            var focus = await EvaluateAsync(frame, $"({WebScripts.Focus})({id.ToString(CultureInfo.InvariantCulture)})", cancellationToken);
            if (focus.TryGetProperty("stale", out _)) throw new InvalidOperationException("The control is gone; observe again.");
        }

        var replies = new List<Task<JsonElement>>();
        foreach (var chord in parsed)
        {
            foreach (var down in chord.Events(isDown: true))
                replies.Add(await connection.PostAsync("Input.dispatchKeyEvent", down, pageSession, cancellationToken));
            foreach (var up in chord.Events(isDown: false))
                replies.Add(await connection.PostAsync("Input.dispatchKeyEvent", up, pageSession, cancellationToken));
        }

        await Settle(replies, cancellationToken);
        return new { pressed = keys };
    }

    /// <summary>
    /// Scrolls the page, or the nearest scrollable area around a control. Uses script scrolling because background
    /// tabs do not process mouse wheel input; scroll listeners still fire.
    /// </summary>
    public async Task<object> ScrollAsync(RunLoop.Control? control, string direction, int amount, CancellationToken cancellationToken)
    {
        if (amount is < 1 or > 20_000) throw new ArgumentException("Scroll amount must be 1-20000 pixels.");
        var (dx, dy) = direction.ToLowerInvariant() switch
        {
            "down" => (0, amount),
            "up" => (0, -amount),
            "right" => (amount, 0),
            "left" => (-amount, 0),
            _ => throw new ArgumentException("Direction must be down, up, left or right.")
        };
        var (frame, id) = control is null ? (Main, 0) : Locate(control);
        var position = await EvaluateAsync(frame,
            $"({WebScripts.Scroll})({id.ToString(CultureInfo.InvariantCulture)}, {dx.ToString(CultureInfo.InvariantCulture)}, {dy.ToString(CultureInfo.InvariantCulture)})",
            cancellationToken);
        if (position.TryGetProperty("stale", out _)) throw new InvalidOperationException("The control is gone; observe again.");
        await Task.Delay(100, cancellationToken);
        return new
        {
            scrolled = direction,
            amount,
            area = position.GetProperty("area").GetString(),
            x = position.GetProperty("x").GetDouble(),
            y = position.GetProperty("y").GetDouble(),
            atEnd = position.GetProperty("atEnd").GetBoolean()
        };
    }

    /// <summary>Sets local files on a file input (also hidden ones behind styled upload buttons).</summary>
    public async Task<object> UploadAsync(RunLoop.Control control, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        if (files.Count == 0) throw new ArgumentException("Give at least one file.");
        var full = files.Select(Path.GetFullPath).ToArray();
        foreach (var file in full)
            if (!File.Exists(file)) throw new FileNotFoundException("Upload file not found.", file);
        var (frame, id) = Locate(control);
        frame.ContextId ??= await CreateWorldAsync(frame, cancellationToken);
        var handle = await connection.SendAsync("Runtime.evaluate", new
        {
            expression = $"({WebScripts.FileInput})({id.ToString(CultureInfo.InvariantCulture)})",
            contextId = frame.ContextId,
            returnByValue = false
        }, frame.Session, cancellationToken);
        if (!handle.GetProperty("result").TryGetProperty("objectId", out var objectId))
            throw new InvalidOperationException("That control is not a file input and has no associated file input.");
        await connection.SendAsync("DOM.setFileInputFiles", new { files = full, objectId = objectId.GetString() }, frame.Session,
            cancellationToken);
        await EvaluateAsync(frame, $"({WebScripts.FireChange})({id.ToString(CultureInfo.InvariantCulture)})", cancellationToken);
        return new { uploaded = full.Select(Path.GetFileName).ToArray() };
    }

    /// <summary>Drags one control onto another: HTML5 drag-and-drop for draggable sources, a mouse drag otherwise.</summary>
    public async Task<object> DragAsync(RunLoop.Control source, RunLoop.Control target, CancellationToken cancellationToken)
    {
        var (sourceFrame, sourceId) = Locate(source);
        var (targetFrame, targetId) = Locate(target);
        if (sourceFrame == targetFrame)
        {
            var html5 = await EvaluateAsync(sourceFrame,
                $"({WebScripts.Html5Drag})({sourceId.ToString(CultureInfo.InvariantCulture)}, {targetId.ToString(CultureInfo.InvariantCulture)})",
                cancellationToken);
            if (html5.TryGetProperty("stale", out _)) throw new InvalidOperationException("A control is gone; observe again.");
            if (html5.GetProperty("done").GetBoolean()) return new { dragged = true, method = "html5" };
        }

        if (sourceFrame != targetFrame)
            throw new InvalidOperationException("Dragging between different frames is not supported.");
        var (x1, y1) = await CenterAsync(source, scrollIntoView: true, cancellationToken);
        var (x2, y2) = await CenterAsync(target, scrollIntoView: false, cancellationToken);
        var events = new List<(string, double, double, int)> { ("mouseMoved", x1, y1, 0), ("mousePressed", x1, y1, 1) };
        for (var i = 1; i <= 10; i++)
            events.Add(("mouseMoved", x1 + (x2 - x1) * i / 10, y1 + (y2 - y1) * i / 10, 1));
        events.Add(("mouseReleased", x2, y2, 0));
        await MouseAsync(sourceFrame.Session == pageSession ? pageSession : sourceFrame.Session, cancellationToken, [.. events]);
        return new { dragged = true, method = "mouse" };
    }

    private async Task<(double X, double Y)> CenterAsync(RunLoop.Control control, bool scrollIntoView, CancellationToken cancellationToken)
    {
        var (frame, id) = Locate(control);
        var center = await EvaluateAsync(frame,
            $"({WebScripts.Center})({id.ToString(CultureInfo.InvariantCulture)}, {(scrollIntoView ? "true" : "false")})", cancellationToken);
        if (center.TryGetProperty("stale", out _)) throw new InvalidOperationException("The control is gone; observe again.");
        var (x, y, _) = await PointAsync(frame, center.GetProperty("x").GetDouble(), center.GetProperty("y").GetDouble(), cancellationToken);
        return (x, y);
    }

    /// <summary>Waits until a text appears (or disappears) anywhere in the page or its frames.</summary>
    public async Task<object> WaitForTextAsync(string text, bool gone, int timeoutMs, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (timeoutMs is < 100 or > 120_000) throw new ArgumentException("Timeout must be 100-120000 ms.");
        var started = DateTime.UtcNow;
        var needle = JsonSerializer.Serialize(string.Join(' ', text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        // innerText breaks lines between blocks and keeps non-breaking spaces; compare with collapsed whitespace.
        var expression = $"(document.body ? document.body.innerText : '').replace(/\\s+/g, ' ').toLowerCase().includes({needle})";
        while (true)
        {
            var found = false;
            try
            {
                found = (await EvaluateAsync(Main, expression, cancellationToken)).GetBoolean();
                if (!found)
                {
                    foreach (var frame in await ChildFramesAsync(cancellationToken))
                    {
                        try
                        {
                            if ((await EvaluateAsync(frame, expression, cancellationToken)).GetBoolean())
                            {
                                found = true;
                                break;
                            }
                        }
                        catch (CdpException)
                        {
                            frame.ContextId = null;
                        }
                    }
                }
            }
            catch (CdpException)
            {
                ResetContexts();
            }

            var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;
            if (found != gone) return new { met = true, text, gone, ms = elapsed };
            if (elapsed >= timeoutMs) return new { met = false, text, gone, ms = elapsed };
            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task<JsonElement> EvaluateAsync(Frame frame, string expression, CancellationToken cancellationToken)
    {
        frame.ContextId ??= await CreateWorldAsync(frame, cancellationToken);
        var result = await connection.SendAsync("Runtime.evaluate", new
        {
            expression,
            contextId = frame.ContextId,
            returnByValue = true,
            awaitPromise = true
        }, frame.Session, cancellationToken);
        if (result.TryGetProperty("exceptionDetails", out var details))
        {
            var text = details.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var d)
                ? d.GetString() : details.GetProperty("text").GetString();
            throw new CdpException(text ?? "Page script failed.");
        }

        return result.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
    }

    private async Task<int> CreateWorldAsync(Frame frame, CancellationToken cancellationToken)
    {
        var frameId = frame.FrameId;
        if (frame.Session == pageSession && frameId == TargetId)
        {
            var tree = await connection.SendAsync("Page.getFrameTree", sessionId: pageSession, cancellationToken: cancellationToken);
            frameId = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;
        }

        var world = await connection.SendAsync("Page.createIsolatedWorld",
            new { frameId, worldName = WorldName, grantUniveralAccess = false }, frame.Session, cancellationToken);
        return world.GetProperty("executionContextId").GetInt32();
    }
}

/// <summary>Parses key chords like "Enter", "Shift+Tab" or "Control+A" into DevTools key events.</summary>
internal sealed record KeyChords(string Key, string Code, int KeyCode, string? Text, int Modifiers, string[] ModifierKeys)
{
    private static readonly Dictionary<string, (string Key, string Code, int KeyCode, string? Text)> Named =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Enter"] = ("Enter", "Enter", 13, "\r"),
            ["Tab"] = ("Tab", "Tab", 9, null),
            ["Escape"] = ("Escape", "Escape", 27, null),
            ["Esc"] = ("Escape", "Escape", 27, null),
            ["Backspace"] = ("Backspace", "Backspace", 8, null),
            ["Delete"] = ("Delete", "Delete", 46, null),
            ["Space"] = (" ", "Space", 32, " "),
            ["ArrowUp"] = ("ArrowUp", "ArrowUp", 38, null),
            ["ArrowDown"] = ("ArrowDown", "ArrowDown", 40, null),
            ["ArrowLeft"] = ("ArrowLeft", "ArrowLeft", 37, null),
            ["ArrowRight"] = ("ArrowRight", "ArrowRight", 39, null),
            ["Up"] = ("ArrowUp", "ArrowUp", 38, null),
            ["Down"] = ("ArrowDown", "ArrowDown", 40, null),
            ["Left"] = ("ArrowLeft", "ArrowLeft", 37, null),
            ["Right"] = ("ArrowRight", "ArrowRight", 39, null),
            ["Home"] = ("Home", "Home", 36, null),
            ["End"] = ("End", "End", 35, null),
            ["PageUp"] = ("PageUp", "PageUp", 33, null),
            ["PageDown"] = ("PageDown", "PageDown", 34, null),
            ["F5"] = ("F5", "F5", 116, null)
        };

    private static readonly Dictionary<string, string> EditCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = "selectAll",
        ["c"] = "copy",
        ["v"] = "paste",
        ["x"] = "cut",
        ["z"] = "undo",
        ["y"] = "redo"
    };

    private static readonly Dictionary<string, (int Bit, string Key, string Code, int KeyCode)> ModifierMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Alt"] = (1, "Alt", "AltLeft", 18),
            ["Control"] = (2, "Control", "ControlLeft", 17),
            ["Ctrl"] = (2, "Control", "ControlLeft", 17),
            ["Meta"] = (4, "Meta", "MetaLeft", 91),
            ["Shift"] = (8, "Shift", "ShiftLeft", 16)
        };

    /// <summary>Space-separated chords, each a '+'-joined list of modifiers and one key.</summary>
    public static IReadOnlyList<KeyChords> Parse(string keys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keys);
        var chords = new List<KeyChords>();
        foreach (var chord in keys.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = chord.Split('+');
            var modifiers = 0;
            var modifierKeys = new List<string>();
            foreach (var part in parts[..^1])
            {
                if (!ModifierMap.TryGetValue(part, out var modifier))
                    throw new ArgumentException($"Unknown modifier '{part}'. Use Alt, Control, Meta or Shift.");
                modifiers |= modifier.Bit;
                modifierKeys.Add(part);
            }

            var last = parts[^1];
            if (Named.TryGetValue(last, out var named))
            {
                chords.Add(new KeyChords(named.Key, named.Code, named.KeyCode, modifiers is 0 or 8 ? named.Text : null, modifiers, [.. modifierKeys]));
            }
            else if (last.Length == 1 && char.IsAsciiLetterOrDigit(last[0]))
            {
                var upper = char.ToUpperInvariant(last[0]);
                var code = char.IsAsciiLetter(upper) ? $"Key{upper}" : $"Digit{upper}";
                var text = (modifiers & ~8) != 0 ? null : (modifiers & 8) != 0 ? upper.ToString() : last.ToLowerInvariant();
                chords.Add(new KeyChords(text ?? last.ToLowerInvariant(), code, upper, text, modifiers, [.. modifierKeys]));
            }
            else
            {
                throw new ArgumentException($"Unknown key '{last}'. Use Enter, Tab, Escape, Backspace, Delete, Space, arrows, Home, End, PageUp, PageDown, F5 or a letter/digit.");
            }
        }

        return chords;
    }

    public IEnumerable<object> Events(bool isDown)
    {
        var mods = ModifierKeys.Select(m => ModifierMap[m]).ToArray();
        if (isDown)
        {
            var held = 0;
            foreach (var m in mods)
            {
                held |= m.Bit;
                yield return new { type = "rawKeyDown", key = m.Key, code = m.Code, windowsVirtualKeyCode = m.KeyCode, modifiers = held };
            }

            // Editing shortcuts need the editor command; the key event alone does nothing in a background tab.
            if (Modifiers == 2 && EditCommands.TryGetValue(Key, out var command))
                yield return new { type = "rawKeyDown", key = Key, code = Code, windowsVirtualKeyCode = KeyCode, modifiers = Modifiers, commands = new[] { command } };
            else if (Text is null)
                yield return new { type = "rawKeyDown", key = Key, code = Code, windowsVirtualKeyCode = KeyCode, modifiers = Modifiers };
            else
                yield return new { type = "keyDown", key = Key, code = Code, windowsVirtualKeyCode = KeyCode, modifiers = Modifiers, text = Text, unmodifiedText = Text };
        }
        else
        {
            yield return new { type = "keyUp", key = Key, code = Code, windowsVirtualKeyCode = KeyCode, modifiers = Modifiers };
            var held = Modifiers;
            foreach (var m in mods.Reverse())
            {
                held &= ~m.Bit;
                yield return new { type = "keyUp", key = m.Key, code = m.Code, windowsVirtualKeyCode = m.KeyCode, modifiers = held };
            }
        }
    }
}
