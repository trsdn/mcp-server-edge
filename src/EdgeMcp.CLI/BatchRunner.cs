using System.Diagnostics;
using System.Text.Json;

namespace EdgeMcp.CLI;

/// <summary>
/// Runs several edgecli commands in one call, so a sequence costs one process start and one service round trip.
/// Input is NDJSON or a JSON array of {"command":"act","args":{"n":3,"action":"click"}}; each step writes one line
/// {"index","command","success","result"|"error","errorType","elapsedMs"}, the same result a single call prints,
/// and a summary line ends the output. The tab from open, handover or run is used by later steps without --tab;
/// stop, and start or mode when they (re)launch Edge, drop it because the page ids change.
/// </summary>
internal static class BatchRunner
{
    private static readonly HashSet<string> NotInBatch = new(StringComparer.OrdinalIgnoreCase)
    {
        // decision changes configuration and may prompt; it never runs in the service.
        "batch", "serve", "help", "version", "decision"
    };

    private static readonly HashSet<string> NeedsTab = new(StringComparer.OrdinalIgnoreCase)
    {
        "navigate", "close", "observe", "act", "key", "scroll", "upload", "drag", "wait", "screenshot", "handover"
    };

    public static async Task<int> RunAsync(CliArgs input, TextReader? stdin, TextWriter output,
        Func<string, CliArgs, CancellationToken, Task<object>> execute, JsonSerializerOptions resultOptions,
        CancellationToken cancellationToken)
    {
        var steps = Parse(await ReadAsync(input.GetOption("--input"), stdin, cancellationToken));
        if (steps.Count == 0) throw new ArgumentException("No commands for edgecli batch: pass --input <file>, or pipe NDJSON or a JSON array.");

        var lineOptions = new JsonSerializerOptions(resultOptions) { WriteIndented = false };
        var stopOnError = input.HasFlag("--stop-on-error");
        var total = Stopwatch.StartNew();
        string? tab = null;
        int succeeded = 0, failed = 0;
        for (var index = 0; index < steps.Count; index++)
        {
            var (command, arguments) = steps[index];
            var watch = Stopwatch.StartNew();
            var line = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = index, ["command"] = command };
            try
            {
                var args = WithTab(command, arguments, tab);
                var result = JsonSerializer.SerializeToElement(await execute(command, new CliArgs(args), cancellationToken), resultOptions);
                tab = TabAfter(command, args, result, tab);
                line["success"] = true;
                line["result"] = result;
                succeeded++;
            }
            // A cancellation that is not the batch's own (an HTTP timeout) is one failed step, not the end of the batch.
            catch (Exception ex) when (ex is not OutOfMemoryException
                && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                line["success"] = false;
                line["error"] = ex.Message;
                line["errorType"] = ex.GetType().Name;
                failed++;
            }

            line["elapsedMs"] = watch.ElapsedMilliseconds;
            output.WriteLine(JsonSerializer.Serialize(line, lineOptions));
            if (failed > 0 && stopOnError) break;
        }

        output.WriteLine(JsonSerializer.Serialize(new
        {
            summary = new
            {
                steps = steps.Count,
                succeeded,
                failed,
                skipped = steps.Count - succeeded - failed,
                tab,
                elapsedMs = total.ElapsedMilliseconds
            }
        }, lineOptions));
        return failed > 0 ? 1 : 0;
    }

    /// <summary>
    /// Every step, checked before the first one runs: a broken line must not leave a half-done sequence behind.
    /// </summary>
    internal static List<(string Command, string[] Arguments)> Parse(string content)
    {
        var trimmed = content.Trim();
        var entries = new List<(JsonElement Entry, int Line)>();
        if (trimmed.StartsWith('['))
        {
            using var document = Document(trimmed, "the JSON array");
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new ArgumentException("Batch input must be a JSON array or NDJSON.");
            var position = 0;
            foreach (var entry in document.RootElement.EnumerateArray()) entries.Add((entry.Clone(), ++position));
        }
        else
        {
            var lines = trimmed.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() is not { Length: > 0 } text) continue;
                using var document = Document(text, $"line {i + 1}");
                entries.Add((document.RootElement.Clone(), i + 1));
            }
        }

        return entries.Select(e => ToInvocation(e.Entry, e.Line)).ToList();
    }

    /// <summary>
    /// The command and its CLI tokens. args is an object whose keys become options (true: a bare flag, false or null:
    /// left out, arrays and objects: their JSON, as --steps and --values expect) or an array of raw tokens.
    /// </summary>
    private static (string Command, string[] Arguments) ToInvocation(JsonElement entry, int line)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("command", out var commandElement) || commandElement.ValueKind != JsonValueKind.String
            || commandElement.GetString()!.Trim() is not { Length: > 0 } commandText)
            throw new ArgumentException($"Batch line {line}: expected {{\"command\":\"...\",\"args\":{{...}}}}.");

        var words = commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = words[0].ToLowerInvariant();
        if (NotInBatch.Contains(command) || command.StartsWith('-'))
            throw new ArgumentException($"Batch line {line}: '{words[0]}' cannot run inside a batch.");

        var arguments = new List<string>(words.Skip(1));
        if (entry.TryGetProperty("args", out var args))
        {
            switch (args.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in args.EnumerateObject())
                    {
                        var option = property.Name.StartsWith('-') ? property.Name : "--" + property.Name;
                        if (property.Value.ValueKind is JsonValueKind.False or JsonValueKind.Null) continue;
                        arguments.Add(option);
                        if (property.Value.ValueKind != JsonValueKind.True) arguments.Add(Token(property.Value));
                    }

                    break;
                case JsonValueKind.Array:
                    arguments.AddRange(args.EnumerateArray().Select(Token));
                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    throw new ArgumentException($"Batch line {line}: args must be an object of options or an array of tokens.");
            }
        }

        return (command, [.. arguments]);
    }

    private static string Token(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText()
    };

    private static string[] WithTab(string command, string[] arguments, string? tab)
    {
        if (tab is null) return arguments;
        var parsed = new CliArgs(arguments);
        if (parsed.GetOption("--tab") is not null) return arguments;
        // run takes the tab unless it opens its own page.
        return NeedsTab.Contains(command) || (command == "run" && parsed.GetOption("--url") is null)
            ? [.. arguments, "--tab", tab]
            : arguments;
    }

    private static string? TabAfter(string command, string[] arguments, JsonElement result, string? tab)
    {
        var produced = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("tab", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool Is(string name, JsonValueKind kind) => result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty(name, out var flag) && flag.ValueKind == kind;
        return command switch
        {
            "open" or "run" when produced is not null =>
                Is("closedTab", JsonValueKind.True) ? (produced == tab ? null : tab) : produced,
            // Handing over may restart Edge, which reopens every page under a new id; the result names the new one.
            "handover" => produced,
            // A (re)started Edge has none of the old page ids.
            "start" or "mode" => Is("started", JsonValueKind.False) ? tab : null,
            "stop" => null,
            "close" => new CliArgs(arguments).GetOption("--tab") == tab ? null : tab,
            _ => tab
        };
    }

    private static JsonDocument Document(string text, string where)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Batch {where} is not valid JSON: {ex.Message}", ex);
        }
    }

    private static async Task<string> ReadAsync(string? inputFile, TextReader? stdin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(inputFile) || inputFile == "-")
        {
            return stdin is null
                ? throw new ArgumentException("Pass --input <file>, or pipe NDJSON or a JSON array to edgecli batch.")
                : await stdin.ReadToEndAsync(cancellationToken);
        }

        var path = Path.GetFullPath(inputFile);
        return File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken)
            : throw new ArgumentException($"Batch input file not found: {path}");
    }
}
