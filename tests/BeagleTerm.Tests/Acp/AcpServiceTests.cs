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
        // Unregistered agent: launched bare. Dedicated ACP adapters speak the protocol on
        // stdio immediately and take no activation flag.
        var (cmd, args) = AcpService.ResolveAgentCommand("claude-code-acp");
        Assert.Equal("claude-code-acp", cmd);
        Assert.Empty(args);
    }

    // --- Activation registry -------------------------------------------------------------
    // A CLI that is not asked for ACP mode starts its normal interactive interface and never
    // speaks the protocol, so `/acp opencode` has to become `opencode acp`. The registry holds
    // those activation arguments and nothing else.

    [Fact]
    public void ResolveAgentCommand_AddsActivationArgsForOpencode()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("opencode");
        Assert.Equal("opencode", cmd);
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_AddsActivationArgsForGemini()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("gemini");
        Assert.Equal("gemini", cmd);
        Assert.Equal(new[] { "--experimental-acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_DoesNotDoubleApplyActivationArgs()
    {
        // `/acp opencode acp` must not become `opencode acp acp`.
        var (cmd, args) = AcpService.ResolveAgentCommand("opencode acp");
        Assert.Equal("opencode", cmd);
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_ExplicitArgsWinOverRegistry()
    {
        // An explicit invocation is authoritative — the registry never overrides what was typed.
        var (cmd, args) = AcpService.ResolveAgentCommand("opencode --serve --port 9000");
        Assert.Equal("opencode", cmd);
        Assert.Equal(new[] { "--serve", "--port", "9000" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_ResolvesActivationArgsForAbsolutePath()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("/usr/local/bin/opencode");
        Assert.Equal("/usr/local/bin/opencode", cmd);
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_ResolvesActivationArgsForWindowsShim()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand(@"C:\tools\opencode.cmd");
        Assert.Equal(@"C:\tools\opencode.cmd", cmd);
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_ActivationLookupIsCaseInsensitive()
    {
        var (_, args) = AcpService.ResolveAgentCommand("OpenCode");
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void AcpAgentRegistry_ReturnsEmptyForUnknownAgent()
    {
        Assert.Empty(AcpAgentRegistry.GetActivationArgs("some-unknown-agent"));
        Assert.False(AcpAgentRegistry.IsRegistered("some-unknown-agent"));
    }

    [Fact]
    public void AcpAgentRegistry_ReturnsEmptyForBlankCommand()
    {
        Assert.Empty(AcpAgentRegistry.GetActivationArgs(""));
        Assert.Empty(AcpAgentRegistry.GetActivationArgs("   "));
    }

    [Fact]
    public void AcpAgentRegistry_KnownAgentsAreRegistered()
    {
        Assert.Contains("opencode", AcpAgentRegistry.KnownAgents);
        Assert.True(AcpAgentRegistry.IsRegistered("opencode"));
    }

    [Fact]
    public void ResolveAgentCommand_EnvVarStillWinsOverRegistryDefault()
    {
        // The registry only fills in args for a command someone named; it never selects one.
        var prior = Environment.GetEnvironmentVariable("BEAGLE_ACP_COMMAND");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", "opencode");
            var (cmd, args) = AcpService.ResolveAgentCommand(null);
            Assert.Equal("opencode", cmd);
            Assert.Equal(new[] { "acp" }, args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLE_ACP_COMMAND", prior);
        }
    }

    [Fact]
    public void ResolveAgentCommand_DefaultIsOpencodeInAcpMode()
    {
        // Pins the default itself, not just that the fallback path reaches it: the
        // fallback test compares against DefaultAgentCommand, so it passes for any value.
        var (cmd, args) = AcpService.ResolveAgentCommand(AcpService.DefaultAgentCommand);
        Assert.Equal("opencode", cmd);
        Assert.Equal(new[] { "acp" }, args);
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
