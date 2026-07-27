using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.Acp;

public class AcpServiceTests
{
    [Fact]
    public void ResolveAgentCommand_SplitsExplicitOverride()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("gemini --experimental-acp");
        Assert.Equal("gemini", cmd);
        Assert.Equal(new[] { "--experimental-acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_SingleTokenHasNoArgs()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("claude-code-acp");
        Assert.Equal("claude-code-acp", cmd);
        Assert.Empty(args);
    }

    [Fact]
    public void ResolveAgentCommand_FallsBackToDefaultWhenNullAndNoEnv()
    {
        var prior = Environment.GetEnvironmentVariable("BEAGLE_ACP_COMMAND");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", null);
            var (cmd, args) = AcpService.ResolveAgentCommand(null);
            var (expectedCmd, expectedArgs) = AcpService.ResolveAgentCommand(AcpService.DefaultAgentCommand);
            Assert.Equal(expectedCmd, cmd);
            Assert.Equal(expectedArgs, args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", prior);
        }
    }

    [Fact]
    public void ResolveAgentCommand_PrefersEnvVarOverDefault()
    {
        var prior = Environment.GetEnvironmentVariable("BEAGLE_ACP_COMMAND");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", "myagent --acp");
            var (cmd, args) = AcpService.ResolveAgentCommand(null);
            Assert.Equal("myagent", cmd);
            Assert.Equal(new[] { "--acp" }, args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", prior);
        }
    }
}
