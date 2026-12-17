using System.Text.Json;
using EdgeMcp.CLI;
using EdgeMcp.Core;
using EdgeMcp.Core.Decisions;

namespace EdgeMcp.Tests;

public sealed class DecisionConfigurationTests
{
    [Theory]
    [InlineData("set")]
    [InlineData("set --help")]
    [InlineData("set -h")]
    [InlineData("set /?")]
    public void DecisionSetWithoutOptionsOrWithHelpShowsUsageAndWritesNothing(string command)
    {
        using var config = new TemporaryConfig();

        var error = Assert.Throws<ArgumentException>(
            () => DecisionConfiguration.RunCommand(new CliArgs(command.Split(' ')), config.Environment));

        Assert.Contains("edgecli decision set", error.Message, StringComparison.Ordinal);
        Assert.Contains("--escalate", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(config.Path));
    }

    [Fact]
    public void DecisionHelpDoesNotChangeAnExistingConfiguration()
    {
        using var config = new TemporaryConfig();
        DecisionConfiguration.RunCommand(new CliArgs(["enable"]), config.Environment);
        var before = File.ReadAllText(config.Path);

        Assert.Throws<ArgumentException>(() => DecisionConfiguration.RunCommand(new CliArgs(["disable", "--help"]), config.Environment));
        Assert.Throws<ArgumentException>(() => DecisionConfiguration.RunCommand(new CliArgs(["set", "--escalate", "none", "-h"]), config.Environment));

        Assert.Equal(before, File.ReadAllText(config.Path));
    }

    [Fact]
    public void DecisionSetPersistsEscalationAndStatusShowsTheResolvedModel()
    {
        using var config = new TemporaryConfig();
        JsonElement Run(params string[] args) =>
            JsonSerializer.SerializeToElement(DecisionConfiguration.RunCommand(new CliArgs(args), config.Environment));

        var defaults = Run("status");
        Assert.Equal("auto", defaults.GetProperty("escalate").GetString());
        Assert.Equal("gpt-6-luna-decisions", defaults.GetProperty("escalation").GetString());

        var none = Run("set", "--escalate", "none");
        Assert.Equal("none", none.GetProperty("escalate").GetString());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("escalation").ValueKind);
        Assert.Equal("none", DecisionConfiguration.Load(config.Environment).Settings.Escalate);

        var custom = Run("set", "--escalate", "slow-decider");
        Assert.Equal("slow-decider", custom.GetProperty("escalation").GetString());

        var preset = Run("set", "--preset", "luna");
        Assert.Equal("slow-decider", preset.GetProperty("escalate").GetString());
        Assert.Equal("gpt-6-luna-decisions", preset.GetProperty("model").GetString());

        var reset = Run("set", "--escalate=");
        Assert.Equal("auto", reset.GetProperty("escalate").GetString());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("escalation").ValueKind);
        Assert.Null(DecisionConfiguration.Load(config.Environment).Settings.Escalate);
    }

    [Theory]
    [InlineData(null, null, "gpt-6-luna-decisions")]
    [InlineData("none", null, null)]
    [InlineData("slow-decider", null, "slow-decider")]
    [InlineData("none", "luna", "gpt-6-luna-decisions")]
    [InlineData("luna", "none", null)]
    public void RunLoopEscalationUsesThePerCallValueThenThePersistedOneThenAuto(string? persisted, string? perCall, string? expected)
    {
        var state = new DecisionState(new DecisionSettings { Escalate = persisted }, "unused", true, true, "config");
        var primary = DecisionConfiguration.Validate(state.Settings);

        var escalation = RunLoop.ResolveEscalation(state, primary, allowCloud: true, perCall);

        Assert.Equal(expected, escalation?.Model);
    }

    [Theory]
    [InlineData("run --help", "Usage: edgecli run")]
    [InlineData("run -h --goal x", "Usage: edgecli run")]
    [InlineData("decision --help", "Usage: edgecli decision [")]
    [InlineData("decision set --help", "Usage: edgecli decision set")]
    public async Task CliCommandHelpPrintsUsageWithoutRunningTheCommand(string command, string expected)
    {
        using var output = new StringWriter();

        var exit = await CliApp.RunAsync(command.Split(' '), output, null, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.StartsWith(expected, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("allow-cloud to proceed", output.ToString(), StringComparison.Ordinal);
    }

    private sealed class TemporaryConfig : IDisposable
    {
        private readonly string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "edgemcp-tests-" + Guid.NewGuid().ToString("N"));

        public string Path => System.IO.Path.Combine(directory, "decision.json");

        public string? Environment(string name) => name == DecisionConfiguration.ConfigPathVariable ? Path : null;

        public void Dispose()
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
