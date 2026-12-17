using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace EdgeMcp.CLI.Native;

/// <summary>
/// edgecli-fast: sends a command to the running edgecli service without starting the .NET runtime, and hands
/// it to the managed edgecli when no service answers (which then starts one for the next call).
/// </summary>
internal static class Program
{
    private static readonly string ConfigurationPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "edgemcp", "native-client.txt");

    public static async Task<int> Main(string[] args)
    {
        string? managed = null;
        string? version = null;
        try
        {
            var lines = File.ReadAllLines(ConfigurationPath, Encoding.UTF8);
            managed = lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]) ? lines[0].Trim() : null;
            version = lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]) ? lines[1].Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not installed by the install script: fall through to the managed CLI on PATH.
        }

        var piped = DaemonProtocol.ReadsStandardInput(args, Console.IsInputRedirected) ? DaemonProtocol.ReadStandardInput() : null;
        if (version is not null && Forwardable(args) && await TryForwardAsync(DaemonProtocol.PipeName(version), args, piped) is { } reply)
        {
            using var stdout = Console.OpenStandardOutput();
            await stdout.WriteAsync(Encoding.UTF8.GetBytes(reply.Output));
            return reply.Exit;
        }

        return RunManaged(managed ?? "edgecli", args, piped);
    }

    private static bool Forwardable(string[] args) =>
        args.Length > 0
        && args[0].ToLowerInvariant() is not ("serve" or "help" or "--help" or "-h" or "version" or "--version" or "-v" or "decision")
        && !string.Equals(Environment.GetEnvironmentVariable("EDGEMCP_DAEMON"), "off", StringComparison.OrdinalIgnoreCase);

    private static async Task<(int Exit, string Output)?> TryForwardAsync(string pipeName, string[] args, string? input)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(100);
            await pipe.WriteAsync(Request(args, input));
            await pipe.FlushAsync();
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var line = await reader.ReadLineAsync();
            if (line is null) return null;
            using var response = JsonDocument.Parse(line);
            var exit = response.RootElement.GetProperty("Exit").GetInt32();
            return exit == DaemonProtocol.Declined ? null : (exit, response.RootElement.GetProperty("Output").GetString() ?? string.Empty);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static byte[] Request(string[] args, string? input)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("Args");
            foreach (var arg in args) json.WriteStringValue(arg);
            json.WriteEndArray();
            json.WriteString("Cwd", Environment.CurrentDirectory);
            json.WriteStartObject("Env");
            foreach (var (key, value) in DaemonProtocol.RelevantEnvironment()) json.WriteString(key, value);
            json.WriteEndObject();
            if (input is not null) json.WriteString("Input", input);
            json.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    private static int RunManaged(string managed, string[] args, string? input)
    {
        var start = new ProcessStartInfo(managed) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (input is not null)
        {
            // Standard input is already consumed, so the managed CLI gets the same text through a pipe.
            start.RedirectStandardInput = true;
            start.StandardInputEncoding = new UTF8Encoding(false);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null) return 1;
            if (input is not null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.Error.WriteLine($"edgecli-fast could not start {managed}: {ex.Message}");
            return 1;
        }
    }
}
