using System.Text.Json;
using System.Text.Json.Serialization;
using EdgeMcp.CLI;

namespace EdgeMcp.Tests;

public class BatchRunnerTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class FakeCli
    {
        public List<(string Command, string[] Args)> Calls { get; } = [];
        public Func<string, CliArgs, object> Answer { get; init; } = (_, _) => new { ok = true };

        public Task<object> ExecuteAsync(string command, CliArgs args, CancellationToken _)
        {
            Calls.Add((command, Tokens(args)));
            return Task.FromResult(Answer(command, args));
        }

        private static string[] Tokens(CliArgs args) =>
            [.. args.GetPositionals(), .. new[] { "--tab", "--url", "--n", "--action", "--values" }
                .Where(o => args.GetOption(o) is not null).SelectMany(o => new[] { o, args.GetOption(o)! })];
    }

    private static async Task<(int Exit, List<JsonElement> Lines)> RunAsync(FakeCli cli, string input, params string[] flags)
    {
        using var output = new StringWriter();
        var exit = await BatchRunner.RunAsync(new CliArgs(flags), new StringReader(input), output, cli.ExecuteAsync, Options,
            CancellationToken.None);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
        return (exit, lines);
    }

    [Fact]
    public async Task InvalidLineRejectsTheWholeBatchBeforeAnythingRuns()
    {
        var cli = new FakeCli();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(cli,
            "{\"command\":\"open\",\"args\":{\"url\":\"https://example.com\"}}\n{\"command\":\"act\",\"args\":{\"n\":1}\n"));

        Assert.Contains("line 2", error.Message, StringComparison.Ordinal);
        Assert.Empty(cli.Calls);
    }

    [Theory]
    [InlineData("serve")]
    [InlineData("batch")]
    [InlineData("decision status")]
    public async Task CommandsThatCannotRunInABatchAreRejected(string command)
    {
        var cli = new FakeCli();
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(cli,
            "{\"command\":\"tabs\"}\n" + JsonSerializer.Serialize(new { command })));
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public void ArgsBecomeCliTokens()
    {
        var steps = BatchRunner.Parse("""
            [{"command":"act","args":{"n":3,"action":"click","pretty":true,"gone":false,"version":null,"values":{"a":"b"}}},
             {"command":"mode headless"},
             {"command":"key","args":["--keys","Control+A","--n",2]}]
            """);

        Assert.Equal(["--n", "3", "--action", "click", "--pretty", "--values", "{\"a\":\"b\"}"], steps[0].Arguments);
        Assert.Equal("mode", steps[1].Command);
        Assert.Equal(["headless"], steps[1].Arguments);
        Assert.Equal(["--keys", "Control+A", "--n", "2"], steps[2].Arguments);
    }

    [Fact]
    public async Task TabFromOpenFillsLaterStepsUntilItIsClosed()
    {
        var cli = new FakeCli { Answer = (command, _) => command == "open" ? new { tab = "T1", title = "Page" } : new { ok = true } };

        var (exit, _) = await RunAsync(cli, """
            {"command":"tabs"}
            {"command":"open","args":{"url":"https://example.com"}}
            {"command":"act","args":{"n":1,"action":"click"}}
            {"command":"observe","args":{"tab":"OTHER"}}
            {"command":"run","args":{"url":"https://example.org"}}
            {"command":"close"}
            {"command":"observe"}
            """);

        Assert.Equal(0, exit);
        Assert.Equal(["--url", "https://example.com"], cli.Calls[1].Args);
        Assert.Equal(["--tab", "T1", "--n", "1", "--action", "click"], cli.Calls[2].Args);
        Assert.Equal(["--tab", "OTHER"], cli.Calls[3].Args);
        Assert.Equal(["--url", "https://example.org"], cli.Calls[4].Args);
        Assert.Equal(["--tab", "T1"], cli.Calls[5].Args);
        Assert.Empty(cli.Calls[6].Args);
    }

    [Fact]
    public async Task RunThatClosedItsTabClearsIt()
    {
        var cli = new FakeCli
        {
            Answer = (command, args) => command switch
            {
                "open" => new { tab = "T1" },
                "run" when args.GetOption("--url") is not null => new { tab = "OWN", closedTab = true },
                "run" => new { tab = "T1", closedTab = true },
                _ => new { ok = true }
            }
        };

        var (_, lines) = await RunAsync(cli, """
            {"command":"open","args":{"url":"https://example.com"}}
            {"command":"run","args":{"goal":"g","url":"https://example.org"}}
            {"command":"observe"}
            {"command":"run","args":{"goal":"g"}}
            {"command":"observe"}
            """);

        Assert.Equal(["--tab", "T1"], cli.Calls[2].Args);
        Assert.Equal(["--tab", "T1"], cli.Calls[3].Args);
        Assert.Empty(cli.Calls[4].Args);
        Assert.False(lines[^1].GetProperty("summary").TryGetProperty("tab", out _));
    }

    [Fact]
    public async Task CommandsThatRestartEdgeReplaceOrClearTheTab()
    {
        var cli = new FakeCli
        {
            Answer = (command, args) => command switch
            {
                "open" => new { tab = "T1" },
                "handover" => new { handedOver = true, tab = "T2" },
                "start" => new { started = false },
                "mode" => new { started = true },
                _ => new { ok = true }
            }
        };

        await RunAsync(cli, """
            {"command":"open","args":{"url":"https://example.com"}}
            {"command":"handover"}
            {"command":"start"}
            {"command":"observe"}
            {"command":"mode headless"}
            {"command":"observe"}
            {"command":"open","args":{"url":"https://example.com"}}
            {"command":"stop"}
            {"command":"observe"}
            """);

        Assert.Equal(["--tab", "T1"], cli.Calls[1].Args);
        Assert.Equal(["--tab", "T2"], cli.Calls[3].Args);
        Assert.Empty(cli.Calls[5].Args);
        Assert.Empty(cli.Calls[8].Args);
    }

    [Fact]
    public async Task TimeoutInsideAStepFailsOnlyThatStep()
    {
        var cli = new FakeCli
        {
            Answer = (command, _) => command == "run" ? throw new TaskCanceledException("The request timed out.") : new { ok = true }
        };

        var (exit, lines) = await RunAsync(cli, """
            {"command":"run","args":{"goal":"g","url":"https://example.org"}}
            {"command":"tabs"}
            """);

        Assert.Equal(1, exit);
        Assert.Equal(2, cli.Calls.Count);
        Assert.Equal("TaskCanceledException", lines[0].GetProperty("errorType").GetString());
        Assert.Equal(1, lines[^1].GetProperty("summary").GetProperty("succeeded").GetInt32());
    }

    [Fact]
    public async Task CancellingTheBatchStopsIt()
    {
        using var cancel = new CancellationTokenSource();
        var cli = new FakeCli
        {
            Answer = (command, _) =>
            {
                if (command != "run") return new { ok = true };
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }
        };

        using var output = new StringWriter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BatchRunner.RunAsync(new CliArgs([]),
            new StringReader("""
                {"command":"run","args":{"goal":"g","url":"https://example.org"}}
                {"command":"tabs"}
                """), output, cli.ExecuteAsync, Options, cancel.Token));
        Assert.Single(cli.Calls);
    }

    [Theory]
    [InlineData(true, 2, 1)]
    [InlineData(false, 3, 0)]
    public async Task StopOnErrorEndsTheBatchAtTheFirstFailure(bool stop, int ran, int skipped)
    {
        var cli = new FakeCli
        {
            Answer = (command, _) => command == "act" ? throw new InvalidOperationException("Control 9 is gone.") : new { ok = true }
        };

        var (exit, lines) = await RunAsync(cli, """
            {"command":"tabs"}
            {"command":"act","args":{"n":9,"action":"click"}}
            {"command":"tabs"}
            """, stop ? ["--stop-on-error"] : []);

        Assert.Equal(1, exit);
        Assert.Equal(ran, cli.Calls.Count);
        Assert.Equal(ran + 1, lines.Count);
        var failed = lines[1];
        Assert.False(failed.GetProperty("success").GetBoolean());
        Assert.Equal("Control 9 is gone.", failed.GetProperty("error").GetString());
        Assert.Equal("InvalidOperationException", failed.GetProperty("errorType").GetString());
        var summary = lines[^1].GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("failed").GetInt32());
        Assert.Equal(skipped, summary.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task StepResultIsWrittenWithTheCommandsJsonOptions()
    {
        var cli = new FakeCli { Answer = (_, _) => new { PageTitle = "Done", Missing = (string?)null } };

        var (_, lines) = await RunAsync(cli, "{\"command\":\"observe\",\"args\":{\"tab\":\"T\"}}", "--pretty");

        Assert.Equal("{\"pageTitle\":\"Done\"}", lines[0].GetProperty("result").GetRawText());
    }

    [Theory]
    [InlineData(new[] { "batch" }, true, true)]
    [InlineData(new[] { "batch" }, false, false)]
    [InlineData(new[] { "batch", "--input", "-" }, false, true)]
    [InlineData(new[] { "batch", "--input", "steps.ndjson" }, true, false)]
    [InlineData(new[] { "batch", "--input=steps.ndjson", "--input", "-" }, false, true)]
    [InlineData(new[] { "batch", "--input", "-", "--input", "steps.ndjson" }, true, false)]
    [InlineData(new[] { "act", "--n", "1" }, true, false)]
    public void OnlyBatchWithoutAnInputFileReadsStandardInput(string[] args, bool redirected, bool reads) =>
        Assert.Equal(reads, DaemonProtocol.ReadsStandardInput(args, redirected));
}
