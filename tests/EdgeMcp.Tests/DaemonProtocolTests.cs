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
