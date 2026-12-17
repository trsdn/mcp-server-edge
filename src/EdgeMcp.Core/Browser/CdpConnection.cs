using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EdgeMcp.Core.Browser;

/// <summary>
/// Minimal Chrome DevTools Protocol client over the browser-level WebSocket that Edge and Chrome
/// expose when remote debugging is allowed. Page commands use flattened target sessions.
/// </summary>
internal sealed class CdpConnection : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<string, Action<string, JsonElement>> listeners = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private Task? receiving;
    private int nextId;

    public Uri Endpoint { get; }

    public bool IsOpen => socket.State == WebSocketState.Open;

    private CdpConnection(Uri endpoint)
    {
        Endpoint = endpoint;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
    }

    public static async Task<CdpConnection> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        if (!endpoint.IsLoopback || endpoint.Scheme != "ws")
            throw new ArgumentException("Only a loopback ws:// DevTools endpoint is accepted.");
        var connection = new CdpConnection(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The browser may ask the user to allow the connection, so leave time to answer.
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await connection.socket.ConnectAsync(endpoint, timeout.Token);
        connection.receiving = Task.Run(connection.ReceiveLoopAsync, CancellationToken.None);
        return connection;
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters = null, string? sessionId = null,
        CancellationToken cancellationToken = default, int timeoutSeconds = 30) =>
        await await PostAsync(method, parameters, sessionId, cancellationToken, timeoutSeconds);

    /// <summary>
    /// Writes a command and returns once it is on the wire; the inner task completes with the reply.
    /// Lets callers keep command order without waiting for slow acknowledgements.
    /// </summary>
    public async Task<Task<JsonElement>> PostAsync(string method, object? parameters = null, string? sessionId = null,
        CancellationToken cancellationToken = default, int timeoutSeconds = 30)
    {
        var id = Interlocked.Increment(ref nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        var message = new JsonObject { ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = JsonSerializer.SerializeToNode(parameters);
        if (sessionId is not null) message["sessionId"] = sessionId;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            sendLock.Release();
        }

        return AwaitReplyAsync(id, method, completion, timeoutSeconds, cancellationToken);
    }

    private async Task<JsonElement> AwaitReplyAsync(int id, string method, TaskCompletionSource<JsonElement> completion,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        await using var registration = timeout.Token.Register(() =>
        {
            if (pending.TryRemove(id, out var waiting))
                waiting.TrySetException(new TimeoutException($"DevTools did not answer {method}."));
        });
        return await completion.Task;
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open && !lifetime.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, lifetime.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                Dispatch(message.ToArray());
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A closed or cancelled socket ends the loop; pending calls fail below.
        }
        finally
        {
            foreach (var id in pending.Keys)
            {
                if (pending.TryRemove(id, out var waiting))
                    waiting.TrySetException(new InvalidOperationException("The DevTools connection closed."));
            }
        }
    }

    /// <summary>
    /// Passes the events of one session to the handler until disposed. The handler runs on the receive loop: it must
    /// return quickly, not throw, and copy what it needs, because the event data is released afterwards.
    /// </summary>
    public IDisposable Listen(string sessionId, Action<string, JsonElement> handler)
    {
        listeners[sessionId] = handler;
        return new Subscription(() => listeners.TryRemove(new KeyValuePair<string, Action<string, JsonElement>>(sessionId, handler)));
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private void Dispatch(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var idElement))
        {
            if (root.TryGetProperty("sessionId", out var session) && root.TryGetProperty("method", out var method)
                && listeners.TryGetValue(session.GetString() ?? string.Empty, out var listener))
                listener(method.GetString() ?? string.Empty, root.TryGetProperty("params", out var data) ? data : default);
            return;
        }

        if (!pending.TryRemove(idElement.GetInt32(), out var waiting))
            return;
        if (root.TryGetProperty("error", out var error))
        {
            var text = error.TryGetProperty("message", out var m) ? m.GetString() : error.GetRawText();
            waiting.TrySetException(new CdpException(text ?? "DevTools error"));
            return;
        }

        waiting.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // Closing is best effort; the browser drops the session either way.
        }

        if (receiving is not null) await receiving;
        socket.Dispose();
        sendLock.Dispose();
        lifetime.Dispose();
    }
}

internal sealed class CdpException(string message) : Exception(message);
