using System.Text.Json;
using EdgeMcp.Core.Browser;

namespace EdgeMcp.Tests;

public sealed class RequestSettleTests
{
    [Fact]
    public void Tracker_CountsOnlyFetchAndXhr_UntilTheyFinishOrFail()
    {
        var tracker = new RequestTracker();
        Send(tracker, "Network.requestWillBeSent", "1", "Fetch");
        Send(tracker, "Network.requestWillBeSent", "2", "XHR");
        Send(tracker, "Network.requestWillBeSent", "3", "Image");
        Send(tracker, "Network.requestWillBeSent", "4", "Ping");
        Send(tracker, "Network.requestWillBeSent", "1", "Fetch"); // a redirect keeps its request id
        var (running, idle, sinceLastEnd) = tracker.State();
        Assert.Equal(2, running);
        Assert.False(idle.IsCompleted);
        Assert.Null(sinceLastEnd);

        Send(tracker, "Network.loadingFinished", "1");
        Send(tracker, "Network.loadingFinished", "3");
        Assert.Equal(1, tracker.State().Running);

        Send(tracker, "Network.loadingFailed", "2");
        (running, idle, sinceLastEnd) = tracker.State();
        Assert.Equal(0, running);
        Assert.True(idle.IsCompleted);
        Assert.NotNull(sinceLastEnd);
    }

    [Fact]
    public void Tracker_ForgetsRequestsFromBeforeTheAction()
    {
        var tracker = new RequestTracker();
        Send(tracker, "Network.requestWillBeSent", "long-poll", "XHR");
        tracker.Reset();
        var (running, idle, sinceLastEnd) = tracker.State();
        Assert.Equal(0, running);
        Assert.True(idle.IsCompleted);
        Assert.Null(sinceLastEnd);
    }

    [Fact]
    public void RunningRequest_HoldsTheSettlePastTheNoisyPageCap_ButNotPastTheBusyCap()
    {
        // The page looks quiet ("Checking…" was shown 200 ms ago), the noisy-page cap of 400 ms has passed.
        var waiting = WebDriver.NextQuietStep(pageWaitMs: 0, elapsedMs: 450, running: 1, sinceLastEndMs: null,
            quietMs: 30, capMs: 400, busyCapMs: 2000);
        Assert.False(waiting.Done);
        Assert.False(waiting.GiveUp);
        Assert.Equal(1550, waiting.DelayMs);

        var tooLong = WebDriver.NextQuietStep(0, 2000, 1, null, 30, 400, 2000);
        Assert.True(tooLong.GiveUp);
    }

    [Fact]
    public void AfterTheLastRequest_ThePageGetsTheQuietTimeToRender()
    {
        var justEnded = WebDriver.NextQuietStep(pageWaitMs: 0, elapsedMs: 120, running: 0, sinceLastEndMs: 10,
            quietMs: 30, capMs: 400, busyCapMs: 2000);
        Assert.False(justEnded.Done);
        Assert.Equal(20, justEnded.DelayMs);

        Assert.True(WebDriver.NextQuietStep(0, 140, 0, 30, 30, 400, 2000).Done);
    }

    [Fact]
    public void ASlowAnswerAfterTheCap_StillGetsTimeToRender()
    {
        // The request ended 5 ms ago at 895 ms, long after the noisy-page cap of 400 ms; the page has not rendered yet.
        var rendering = WebDriver.NextQuietStep(pageWaitMs: 0, elapsedMs: 900, running: 0, sinceLastEndMs: 5,
            quietMs: 30, capMs: 400, busyCapMs: 2000);
        Assert.False(rendering.GiveUp);
        Assert.Equal(25, rendering.DelayMs);

        // A page that keeps changing gives up one cap after the answer.
        Assert.True(WebDriver.NextQuietStep(25, 1295, 0, 400, 30, 400, 2000).GiveUp);
    }

    [Fact]
    public void WithoutRequests_ANoisyPageStillGivesUpAtTheCap()
    {
        Assert.True(WebDriver.NextQuietStep(pageWaitMs: 25, elapsedMs: 400, running: 0, sinceLastEndMs: null,
            quietMs: 30, capMs: 400, busyCapMs: 2000).GiveUp);
        Assert.True(WebDriver.NextQuietStep(0, 60, 0, null, 30, 400, 2000).Done);
    }

    private static void Send(RequestTracker tracker, string method, string id, string? type = null)
    {
        using var document = JsonDocument.Parse(type is null
            ? $$"""{"requestId":"{{id}}"}"""
            : $$"""{"requestId":"{{id}}","type":"{{type}}"}""");
        tracker.OnEvent(method, document.RootElement);
    }
}
