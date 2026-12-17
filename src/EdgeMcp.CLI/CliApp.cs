using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeMcp.Core;
using EdgeMcp.Core.Decisions;

namespace EdgeMcp.CLI;

/// <summary>The edgecli commands, run either in this process or inside the background service.</summary>
internal static class CliApp
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextReader? stdin, CancellationToken token)
    {
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var command = args[0].ToLowerInvariant();
        try
        {
            var input = new CliArgs(args.Skip(1));
            jsonOptions.WriteIndented = input.HasFlag("--pretty");
            if (DecisionConfiguration.WantsHelp(input))
            {
                if (CommandUsage(command, input) is { } usage) output.WriteLine(usage);
                else WriteHelp(output);
                return 0;
            }

            if (command == "batch") return await BatchRunner.RunAsync(input, stdin, output, ExecuteAsync, jsonOptions, token);
            output.WriteLine(JsonSerializer.Serialize(await ExecuteAsync(command, input, token), jsonOptions));
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.WriteLine(JsonSerializer.Serialize(new { success = false, error = ex.Message }, jsonOptions));
            return 1;
        }
    }

    /// <summary>One command's result; batch steps call it the same way a single command does.</summary>
    private static async Task<object> ExecuteAsync(string command, CliArgs input, CancellationToken token) =>
        command switch
        {
            "start" => await EdgeService.StartAsync(input.HasFlag("--visible") ? true : input.HasFlag("--headless") ? false : null,
                input.GetOption("--profile"), token),
            "stop" => await EdgeService.StopAsync(token),
            "status" => EdgeService.Status(),
            "mode" => await EdgeService.SetModeAsync(input.GetPositionals() is [var mode, ..] ? mode
                : throw new ArgumentException("Usage: edgecli mode visible|headless"), token),
            "handover" => await EdgeService.HandoverAsync(input.GetOption("--tab"), input.GetOption("--url"),
                input.GetOption("--message"), token),
            "tabs" => await EdgeService.TabsAsync(input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "open" => await EdgeService.OpenAsync(input.RequireOption("--url"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "navigate" => await EdgeService.NavigateAsync(input.RequireOption("--tab"), input.RequireOption("--url"),
                input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "close" => await EdgeService.CloseAsync(input.RequireOption("--tab"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "observe" => await EdgeService.ObserveAsync(input.RequireOption("--tab"), input.GetOption("--filter"),
                Int(input, "--limit", 0), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "act" => await EdgeService.ActAsync(input.RequireOption("--tab"), Int(input, "--n", 0), input.RequireOption("--action"),
                input.GetOption("--value"), input.GetOption("--version"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "run" => await RunAsync(input, token),
            "key" => await EdgeService.KeyAsync(input.RequireOption("--tab"), input.RequireOption("--keys"), OptInt(input, "--n"),
                input.GetOption("--version"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "scroll" => await EdgeService.ScrollAsync(input.RequireOption("--tab"), input.GetOption("--direction") ?? "down",
                Int(input, "--amount", 600), OptInt(input, "--n"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "upload" => await EdgeService.UploadAsync(input.RequireOption("--tab"), Int(input, "--n", 0),
                input.RequireOption("--file").Split('|', StringSplitOptions.RemoveEmptyEntries), input.GetOption("--version"),
                input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "drag" => await EdgeService.DragAsync(input.RequireOption("--tab"), Int(input, "--from", 0), Int(input, "--to", 0),
                input.GetOption("--version"), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "wait" => await EdgeService.WaitAsync(input.RequireOption("--tab"), input.RequireOption("--text"), input.HasFlag("--gone"),
                Int(input, "--timeout", 10_000), input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "screenshot" => await EdgeService.ScreenshotAsync(input.RequireOption("--tab"), input.GetOption("--path"),
                input.GetOption("--browser"), input.GetOption("--cdp"), token),
            "decision" => DecisionConfiguration.RunCommand(input, null, Environment.CurrentDirectory),
            _ => throw new ArgumentException($"Unknown command '{command}'. Run edgecli help.")
        };

    private static int Int(CliArgs input, string name, int fallback) =>
        input.TryGetOption(name, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;

    private static int? OptInt(CliArgs input, string name) =>
        input.TryGetOption(name, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : null;

    private static Task<object> RunAsync(CliArgs input, CancellationToken token)
    {
        var state = DecisionConfiguration.Load(null, Environment.CurrentDirectory);
        var endpoint = DecisionConfiguration.ResolveForCall(state, input);
        var threshold = input.TryGetOption("--threshold", out var t) ? double.Parse(t, CultureInfo.InvariantCulture) : 0.75;
        var settings = new RunLoop.Settings(input.RequireOption("--goal"), RunLoop.ParseValues(input.GetOption("--values")),
            Int(input, "--max-steps", 8), threshold, Steps: RunLoop.ParseSteps(input.GetOption("--steps")));
        var escalation = RunLoop.ResolveEscalation(state, endpoint, input.HasFlag("--allow-cloud"), input.GetOption("--escalate"));
        return EdgeService.RunAsync(endpoint, escalation, settings, input.GetOption("--tab"), input.GetOption("--url"),
            input.HasFlag("--close-tab"), input.GetOption("--browser"), input.GetOption("--cdp"), null, token);
    }

    public const string RunUsage = """
        Usage: edgecli run --goal <intent> (--tab <id> | --url <address>) --steps '["step 1","step 2"]'
                           [--values '{"slot":"text"}'] [--close-tab] [--escalate auto|luna|ms11|none|<model>]
                           [--model ms11|luna|<model-id>] [--account <gh-user>] [--threshold 0.5..1]
                           [--max-steps n] [--browser <name> | --cdp <ws-url>] --allow-cloud
        Runs a plan on a page: System One maps each step to a numbered control, the page settles, the next step follows.
          --goal <intent>           what the run should achieve
          --tab <id> | --url <url>  an open tab, or a new tab for this address
          --steps <JSON array>      planned steps, one control action each, written with the visible labels
          --values <JSON>           text the run may type, by slot name; only slot names reach the model
          --close-tab               close the tab when the run completed (an unfinished run keeps it for handover)
          --escalate <value>        model asked once for a step the fast model is unsure about: auto (Luna behind
                                    the default System One endpoint), luna, ms11, none or a model id.
                                    Default: `edgecli decision set --escalate`, else auto
          --model, --account        per-call preset or model id, and GitHub account for --auth gh
          --threshold <p>           minimum probability to act (default 0.75)
          --max-steps <n>           step limit (default 8)
          --allow-cloud             required unless the decision endpoint is loopback
        Decisions are off until `edgecli decision enable` (or EDGEMCP_DECISIONS=on).
        """;

    /// <summary>The usage for a command's --help, or null when the general help applies.</summary>
    internal static string? CommandUsage(string command, IDecisionOptions input) => command switch
    {
        "run" => RunUsage,
        "decision" => input.GetPositionals().FirstOrDefault(p => !p.StartsWith('-') && !p.StartsWith('/'))
            ?.Equals("set", StringComparison.OrdinalIgnoreCase) == true
            ? DecisionConfiguration.SetUsage
            : DecisionConfiguration.Usage,
        _ => null
    };

    public static void WriteHelp(TextWriter output)
    {
        output.WriteLine("""
            edgecli - fast, plan-driven Microsoft Edge automation (own Edge session, DevTools, System One)

            Session (the agent's own Edge, separate profile %LOCALAPPDATA%\edgemcp\profile):
              start [--visible|--headless] [--profile <dir>]   start or return the session
              stop                                              close it
              status                                            running?, mode, default mode
              mode visible|headless                             set the default and switch a running session
                                                                (restarts Edge on the same profile, reopens pages)
              handover [--tab <id>] [--url <address>] [--message <text>]
                                                                make the session visible and bring the tab to the
                                                                front so the user can take over (sign-in, captcha)

            Pages:
              tabs                                              list tabs
              open --url <address>                              new tab (own window in the headless session, so
                                                                its timers run at full speed); returns its controls
              navigate --tab <id> --url <address>
              close --tab <id>
              observe --tab <id> [--filter <text>] [--limit <n>]
                                                                numbered controls, visible headings, page version
              act --tab <id> --n <number> --action click|type|choose|toggle|select [--value <text>] [--version <v>]
                                                                acts on control n; refuses if the page version changed
              key --tab <id> --keys "Enter" [--n <number>]        keys: Enter, Tab, Escape, Backspace, Delete, Space,
                                                                arrows, Home, End, PageUp/Down, F5, letters/digits,
                                                                chords like Control+A or Shift+Tab, space-separated
              scroll --tab <id> [--direction down|up|left|right] [--amount <px>] [--n <number>]
              upload --tab <id> --n <number> --file "<path>[|<path>...]"   file upload control (also hidden inputs)
              drag --tab <id> --from <number> --to <number>     HTML5 drag-and-drop or mouse drag
              wait --tab <id> --text "<text>" [--gone] [--timeout <ms>]    text in the page or its frames
              screenshot --tab <id> [--path <file.png>]

            Plan loop (System One decides each step; unsure steps are re-asked with Luna):
              run --goal <intent> (--tab <id> | --url <address>) --steps '["step 1","step 2"]'
                  [--values '{"slot":"text"}'] [--close-tab] [--escalate auto|luna|ms11|none|<model>] [--model ms11|luna]
                  [--threshold 0.5..1] [--max-steps n] --allow-cloud
                Only slot names reach the model, never the values. Unfinished runs keep their tab for handover.
                `edgecli run --help` lists every option.

            Batch (several commands in one call and one service round trip):
              batch [--input <file>|-] [--stop-on-error]        NDJSON or a JSON array of {"command":"act","args":{"n":3,
                                                                "action":"click"}} (args: options without "--", true for
                                                                a flag, or an array of raw tokens); piped when no --input.
                One line per step {"index","command","success","result"|"error","errorType","elapsedMs"}, then
                {"summary":{...}}. The tab from open/handover/run fills --tab for later steps that leave it out;
                stop, and start/mode when they restart Edge, drop it (page ids change).
                Any invalid line rejects the whole batch before anything runs; exit code 1 when a step failed.

            Decisions: decision status|enable|disable|reset|set ...  (EDGEMCP_DECISIONS=on|off overrides)
              decision set [--preset ms11|luna] [--endpoint <url>] [--format decisions|systemone] [--model <id>]
                  [--auth gh|none|env:<VAR>] [--account <gh-user>] [--escalate auto|luna|ms11|none|<model>]
                needs at least one option (`edgecli decision set --help`); a per-call --escalate wins over the
                persisted one; status shows escalate and the resolved escalation model.
            Other browsers: --browser edge|chrome|... uses that browser's remote debugging (edge://inspect),
                            --cdp ws://127.0.0.1:<port>/devtools/browser/<id> any loopback endpoint.
            Output is JSON (--pretty to indent). Errors: {"success":false,"error":...} with exit code 1.
            Calls run in a background service (started on first use, ends after 15 idle minutes); EDGEMCP_DAEMON=off
            runs in-process. edgecli-fast is the native client with the same commands and no .NET start.
            """);
    }
}
