using EdgeMcp.CLI;

namespace EdgeMcp.Tests;

public sealed class DaemonProtocolTests
{
    [Fact]
    public void PipeNameIsStableAndChangesWithTheBuild()
    {
        Assert.Equal(DaemonProtocol.PipeName("0.1.0-local.4"), DaemonProtocol.PipeName("0.1.0-local.4"));
        Assert.NotEqual(DaemonProtocol.PipeName("0.1.0-local.4"), DaemonProtocol.PipeName("0.1.0-local.5"));
        Assert.DoesNotContain('+', DaemonProtocol.PipeName("1.0.0+abc"));
    }

    [Theory]
    [InlineData("decision status", true)]
    [InlineData("decision set --escalate none", true)]
    [InlineData("run --goal x", true)]
    [InlineData("serve", false)]
    [InlineData("help", false)]
    [InlineData("--help", false)]
    [InlineData("-h", false)]
    [InlineData("version", false)]
    [InlineData("-v", false)]
    [InlineData("run --help", false)]
    [InlineData("decision set -h", false)]
    public void NativeClientForwardsDecisionCommandsButNotServeHelpOrVersion(string command, bool forwards)
    {
        Assert.Equal(forwards, DaemonProtocol.NativeForwards(command.Split(' ')));
    }

    [Theory]
    [InlineData("run --help", true)]
    [InlineData("decision set -h", true)]
    [InlineData("run --goal x", false)]
    public void CliCommandHelpNeedsNoService(string command, bool help)
    {
        Assert.Equal(help, DaemonProtocol.AsksForHelp(command.Split(' ')));
    }

    [Fact]
    public void OnlyBehaviourChangingVariablesAreCompared()
    {
        Environment.SetEnvironmentVariable("EDGEMCP_TEST_SETTING", "x");
        Environment.SetEnvironmentVariable("EDGEMCP_DAEMON", "on");
        try
        {
            var env = DaemonProtocol.RelevantEnvironment();
            Assert.Equal("x", env["EDGEMCP_TEST_SETTING"]);
            Assert.False(env.ContainsKey("EDGEMCP_DAEMON"));
            Assert.All(env.Keys, key => Assert.StartsWith("EDGEMCP_", key, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("EDGEMCP_TEST_SETTING", null);
            Environment.SetEnvironmentVariable("EDGEMCP_DAEMON", null);
        }
    }
}
