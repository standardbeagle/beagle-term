using BeagleTerm.Acp;
using Xunit;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes that namespace (it holds the
// SDK-backed /acp suites), and these are pure path/command-line-parsing logic tests with no
// agent process involved, that must run on every change. See AgentExecutableResolverTests for
// the same move made earlier, and AGENTS.md's note on this class of bug.
namespace BeagleTerm.Tests.AcpCommand;

[Collection("ProcessEnvironment")] // mutates BEAGLE_ACP_COMMAND
public class AcpServiceTests
{
    // -- ResolvePath (fs/read_text_file, fs/write_text_file) ------------------
    //
    // ResolvePath is pure path logic over (cwd, path), tested directly rather than through the
    // agent-process wiring HandleRequestAsync needs.

    private static string ResolveAgentPath(string cwd, string path) =>
        AcpService.ResolvePath(cwd, path);

    [Fact]
    public void ResolvePath_AbsolutePath_IsAllowedThrough()
    {
        var abs = OperatingSystem.IsWindows() ? @"C:\elsewhere\file.txt" : "/elsewhere/file.txt";
        Assert.Equal(abs, ResolveAgentPath("/home/user/project", abs));
    }

    [Fact]
    public void ResolvePath_PlainRelativePath_ResolvesUnderCwd()
    {
        var cwd = Path.GetTempPath();
        var resolved = ResolveAgentPath(cwd, "subdir/file.txt");
        Assert.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)), resolved);
        Assert.EndsWith(Path.Combine("subdir", "file.txt"), resolved);
    }

    [Fact]
    public void ResolvePath_RelativeTraversal_EscapingCwd_Throws()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "acp-cwd-test");
        Assert.Throws<ArgumentException>(() => ResolveAgentPath(cwd, "../../etc/passwd"));
    }

    [Fact]
    public void ResolvePath_RelativeTraversal_StayingUnderCwd_IsAllowed()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "acp-cwd-test", "nested");
        // Dips out and back in — never actually escapes the cwd.
        var resolved = ResolveAgentPath(cwd, Path.Combine("..", "nested", "file.txt"));
        var expectedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        Assert.StartsWith(expectedRoot, resolved);
    }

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
    public void ResolveAgentCommand_AKnownAgentsOptions_FollowItsAcpModeArgs()
    {
        // Options are not a mode: without `acp` opencode starts its TUI and never speaks the protocol.
        var (cmd, args) = AcpService.ResolveAgentCommand("opencode --serve --port 9000");
        Assert.Equal("opencode", cmd);
        Assert.Equal(new[] { "acp", "--serve", "--port", "9000" }, args);
    }

    [Fact]
    public void ResolveAgentCommand_AnUnknownAgentsArgs_AreHonouredVerbatim()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand("my-agent --serve --port 9000");
        Assert.Equal("my-agent", cmd);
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

/// <summary>
/// The command spec is tokenized shell-style. A plain whitespace split turned
/// <c>"C:\Program Files\Agent\agent.exe"</c> into a command named <c>"C:\Program</c>, which the
/// resolver then reported as not found — the quotes were the user's way of saying otherwise.
/// </summary>
public class AcpCommandLineTokenizerTests
{
    [Fact]
    public void DoubleQuotedPathWithSpace_IsOneToken()
    {
        var parts = AcpService.SplitCommandLine(@"""C:\Program Files\Agent\agent.exe"" --serve");
        Assert.Equal(new[] { @"C:\Program Files\Agent\agent.exe", "--serve" }, parts);
    }

    [Fact]
    public void SingleQuotesGroupToo()
    {
        var parts = AcpService.SplitCommandLine("'/opt/my agent/bin/agent' acp");
        Assert.Equal(new[] { "/opt/my agent/bin/agent", "acp" }, parts);
    }

    [Fact]
    public void EscapedSpace_JoinsTokens()
    {
        var parts = AcpService.SplitCommandLine(@"/opt/my\ agent/agent --flag");
        Assert.Equal(new[] { "/opt/my agent/agent", "--flag" }, parts);
    }

    [Fact]
    public void BackslashesInWindowsPaths_AreLiteral()
    {
        // `\A` is not an escape outside quotes; a Windows path must survive untouched.
        var parts = AcpService.SplitCommandLine(@"C:\Tools\agent.exe");
        Assert.Equal(new[] { @"C:\Tools\agent.exe" }, parts);
    }

    [Fact]
    public void RunsOfWhitespace_AreOneSeparator()
    {
        Assert.Equal(new[] { "a", "b", "c" }, AcpService.SplitCommandLine("  a \t b   c  "));
    }

    [Fact]
    public void ResolveAgentCommand_UsesTheTokenizer()
    {
        var (cmd, args) = AcpService.ResolveAgentCommand(@"""C:\Program Files\opencode\opencode.exe""");
        Assert.Equal(@"C:\Program Files\opencode\opencode.exe", cmd);
        // Registry match is on the file name, so the quoted path still gets its activation arg.
        Assert.Equal(new[] { "acp" }, args);
    }

    [Fact]
    public void EmptySpec_IsAUserFacingError()
    {
        // Composed for the user and allowed through both scrubbers — see AcpUserFacingException.
        Assert.Throws<AcpUserFacingException>(() => AcpService.ResolveAgentCommand("\"\""));
    }
}
