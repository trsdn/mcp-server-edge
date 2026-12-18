using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using EdgeMcp.Core.Browser;

namespace EdgeMcp.Tests;

public sealed class UnknownTabTests
{
    [Fact]
    public async Task AttachingAGuessedTabIdNamesTheTabAndWhereIdsComeFrom()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = AnswerWithUnknownTargetAsync(listener);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        ArgumentException error;
        await using (var connection = await CdpConnection.ConnectAsync(new Uri($"ws://localhost:{port}/devtools/browser/x"),
            CancellationToken.None))
            error = await Assert.ThrowsAsync<ArgumentException>(() => WebDriver.AttachAsync(connection, "t1", CancellationToken.None));
        await server.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("'t1' is not open", error.Message, StringComparison.Ordinal);
        Assert.Contains("edge_open", error.Message, StringComparison.Ordinal);
    }

    private static async Task AnswerWithUnknownTargetAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = await ReadHeadersAsync(stream);
        var key = request.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))[18..].Trim();
#pragma warning disable CA5350 // RFC 6455 fixes SHA-1 for the WebSocket handshake.
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));

        using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        var buffer = new byte[4096];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
        Assert.Contains("Target.attachToTarget", Encoding.UTF8.GetString(buffer, 0, received.Count), StringComparison.Ordinal);
        var reply = Encoding.UTF8.GetBytes("{\"id\":1,\"error\":{\"code\":-32602,\"message\":\"No target with given id found\"}}");
        await socket.SendAsync(reply, WebSocketMessageType.Text, true, CancellationToken.None);
        try
        {
            await socket.ReceiveAsync(buffer, CancellationToken.None);
        }
        catch (WebSocketException)
        {
            // The client drops the socket after its close frame; the reply above is all this test needs.
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (!(bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0) break;
            bytes.Add(one[0]);
        }

        return Encoding.ASCII.GetString(bytes.ToArray());
    }
}
