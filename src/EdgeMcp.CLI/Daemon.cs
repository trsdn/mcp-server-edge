using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace EdgeMcp.CLI;

/// <summary>
/// Background service for edgecli: keeps the DevTools connection and compiled code warm, so a command costs a
/// pipe round trip instead of a .NET start and a browser handshake. Requests run one at a time because each sets
/// the caller's working directory. EDGEMCP_DAEMON=off disables forwarding.
/// </summary>
internal static class Daemon
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    // decision only reads or writes the configuration file: once .NET runs, that is quicker here than starting a
    // service for it (edgecli-fast forwards it to a running one instead). Help needs no service either.
    private static readonly HashSet<string> LocalOnly = new(StringComparer.OrdinalIgnoreCase) { "serve", "help", "version", "decision" };

    /// <summary>The package version without the source revision, as recorded for edgecli-fast at install.</summary>
    public static string Version =>
        (typeof(Daemon).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0").Split('+')[0];

    public static bool ShouldForward(string[] args) =>
        args.Length > 0 && !LocalOnly.Contains(args[0]) && !DaemonProtocol.AsksForHelp(args)
        && !string.Equals(Environment.GetEnvironmentVariable("EDGEMCP_DAEMON"), "off", StringComparison.OrdinalIgnoreCase);

    public static async Task<(int ExitCode, string Output)?> TryForwardAsync(string[] args, string? input, CancellationToken cancellationToken)
    {
        var name = DaemonProtocol.PipeName(Version);
        var reply = await SendAsync(name, args, input, 150, cancellationToken);
        if (reply is null)
        {
            // This call runs in-process; the service started now answers the next one.
            Launch();
            return null;
        }

        return reply is { ExitCode: not DaemonProtocol.Declined } ? reply : null;
    }

    private static async Task<(int ExitCode, string Output)?> SendAsync(string name, string[] args, string? input, int connectMs,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(connectMs, cancellationToken);
            var request = JsonSerializer.Serialize(new Request(args, Environment.CurrentDirectory, DaemonProtocol.RelevantEnvironment(), input));
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), cancellationToken);
            await pipe.FlushAsync(cancellationToken);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) return null;
            var response = JsonSerializer.Deserialize<Response>(line);
            return response is null ? null : (response.Exit, response.Output);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the service through the shell so it inherits none of the caller's handles; an inherited stdout pipe
    /// would keep the caller's shell waiting until the service exits.
    /// </summary>
    private static void Launch()
    {
        var path = Environment.ProcessPath;
        if (path is null) return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(path, "serve")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Without a service the command runs in this process.
        }
    }

    public static async Task<int> ServeAsync()
    {
        var name = DaemonProtocol.PipeName(Version);
        var environment = DaemonProtocol.RelevantEnvironment();
        using var gate = new SemaphoreSlim(1, 1);
        using var idle = new CancellationTokenSource(IdleTimeout);
        try
        {
            while (!idle.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(idle.Token);
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync();
                    break;
                }
                catch (IOException)
                {
                    // Another service already owns the name.
                    await pipe.DisposeAsync();
                    return 0;
                }

                idle.CancelAfter(IdleTimeout);
                _ = HandleAsync(pipe, environment, gate);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }

        return 0;
    }

    private static async Task HandleAsync(NamedPipeServerStream pipe, SortedDictionary<string, string> environment, SemaphoreSlim gate)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                var line = await reader.ReadLineAsync();
                var request = line is null ? null : JsonSerializer.Deserialize<Request>(line);
                Response response;
                if (request?.Args is not { Length: > 0 } args || request.Env is null
                    || !request.Env.SequenceEqual(environment))
                {
                    response = new Response(DaemonProtocol.Declined, string.Empty);
                }
                else
                {
                    await gate.WaitAsync();
                    try
                    {
                        Environment.CurrentDirectory = Directory.Exists(request.Cwd) ? request.Cwd : Environment.CurrentDirectory;
                        using var output = new StringWriter();
                        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                        var exit = await CliApp.RunAsync(args, output, request.Input is null ? null : new StringReader(request.Input), timeout.Token);
                        response = new Response(exit, output.ToString());
                    }
                    finally
                    {
                        gate.Release();
                    }
                }

                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response) + "\n"));
                await pipe.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
            {
                // The client went away; nothing to answer.
            }
        }
    }

    private sealed record Request(string[] Args, string Cwd, SortedDictionary<string, string> Env, string? Input = null);

    private sealed record Response(int Exit, string Output);
}
