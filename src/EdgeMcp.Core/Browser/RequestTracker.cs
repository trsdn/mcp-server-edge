using System.Diagnostics;
using System.Text.Json;

namespace EdgeMcp.Core.Browser;

/// <summary>
/// Counts the fetch and XHR requests a page started after an action, from DevTools network events. Unlike wrapping
/// fetch in the page, the page cannot see this, and it covers every script of the document.
/// </summary>
internal sealed class RequestTracker
{
    private readonly HashSet<string> running = new(StringComparer.Ordinal);
    private TaskCompletionSource idle = Completed();
    private long lastEnd;

    /// <summary>Forgets earlier requests; only the ones started from now on count.</summary>
    public void Reset()
    {
        lock (running)
        {
            running.Clear();
            idle.TrySetResult();
            idle = Completed();
            lastEnd = 0;
        }
    }

    /// <summary>Takes one DevTools event; runs on the receive loop.</summary>
    public void OnEvent(string method, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("requestId", out var idElement)
            || idElement.GetString() is not { } id)
            return;
        lock (running)
        {
            if (method == "Network.requestWillBeSent")
            {
                if (!data.TryGetProperty("type", out var type) || type.GetString() is not ("XHR" or "Fetch")) return;
                if (running.Add(id) && running.Count == 1)
                    idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else if (method is "Network.loadingFinished" or "Network.loadingFailed" && running.Remove(id))
            {
                lastEnd = Stopwatch.GetTimestamp();
                if (running.Count == 0) idle.TrySetResult();
            }
        }
    }

    /// <summary>Requests still running, a task that completes once none are, and ms since the last one ended (null: none did).</summary>
    public (int Running, Task Idle, double? SinceLastEndMs) State()
    {
        lock (running)
            return (running.Count, idle.Task, lastEnd == 0 ? null : Stopwatch.GetElapsedTime(lastEnd).TotalMilliseconds);
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }
}
