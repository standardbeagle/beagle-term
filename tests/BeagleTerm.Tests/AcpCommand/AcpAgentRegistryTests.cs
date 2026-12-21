using BeagleTerm.Acp;
using Xunit;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes that namespace. Pure logic.
namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// <c>/acp &lt;agent&gt;</c> is how a user picks GitHub Copilot CLI, Antigravity or opencode: the daemon's registry
/// turns the name into the launch, and says how to install an agent a host does not have. The vendors' own docs
/// are the source of each launch (see <see cref="AcpAgentRegistry"/>).
/// </summary>
public class AcpAgentRegistryTests
{
    [Theory]
    [InlineData("copilot", "copilot", new[] { "--acp", "--stdio" })] // docs.github.com/en/copilot/reference/acp-server
    [InlineData("agy", "agy", new[] { "acp" })]                      // Antigravity's official ACP agent
    [InlineData("opencode", "opencode", new[] { "acp" })]            // opencode.ai/docs/acp
    [InlineData("codex", "codex-acp", new string[0])]                // the official codex-acp adapter
    [InlineData("cursor", "agent", new[] { "acp" })]                 // Cursor CLI: `agent acp`
    [InlineData("Cursor", "agent", new[] { "acp" })]
    public void ABuiltInAgent_LaunchesInAcpMode(string name, string program, string[] args)
    {
        var (command, launched) = AcpService.ResolveAgentCommand(name);
        Assert.Equal(program, command);
        Assert.Equal(args, launched);
    }

    /// <summary>
    /// The hub, 2026-12-13: <c>/acp agy --dangerously-skip-permissions</c> launched <c>agy --dangerously-skip-permissions</c>
    /// — the user's flag replaced <c>acp</c> — and agy on a pipe started its interactive mode, never answered
    /// <c>initialize</c>, and the chat failed after 120s of silence. A known agent's flags are options of its ACP mode.
    /// (The allow-all flags among them are not passed at all — they become the chat's Allow all level; see below.)
    /// </summary>
    [Theory]
    [InlineData("agy --model gemini-3-pro", "agy", new[] { "acp", "--model", "gemini-3-pro" })]
    [InlineData("/home/me/.local/bin/agy --model x", "/home/me/.local/bin/agy", new[] { "acp", "--model", "x" })]
    [InlineData("agy acp --model x", "agy", new[] { "acp", "--model", "x" })]
    [InlineData("agy --model x acp", "agy", new[] { "--model", "x", "acp" })]
    [InlineData("copilot --model gpt-5", "copilot", new[] { "--acp", "--stdio", "--model", "gpt-5" })]
    [InlineData("copilot --acp --stdio --model gpt-5", "copilot", new[] { "--acp", "--stdio", "--model", "gpt-5" })]
    [InlineData("copilot --acp", "copilot", new[] { "--acp" })]                  // the user's own way into ACP mode
    [InlineData("cursor --model sonnet", "agent", new[] { "acp", "--model", "sonnet" })]
    [InlineData("codex --some-flag", "codex-acp", new[] { "--some-flag" })]      // an adapter has no mode to add
    [InlineData("gemini --acp", "gemini", new[] { "--acp" })]                    // a newer spelling of the mode, as typed
    public void AKnownAgentsFlags_AreOptionsOfItsAcpMode_NeverAReplacementForIt(string typed, string program, string[] args)
    {
        var (command, launched) = AcpService.ResolveAgentCommand(typed);
        Assert.Equal(program, command);
        Assert.Equal(args, launched);
    }

    /// <summary>
    /// A typed "approve everything" flag is the chat's <b>Allow all</b> level, never an argument: BeagleTerm answers
    /// each permission request itself and records it in the chat, which an agent told to skip its own prompts would
    /// never send — and the level can then be lowered mid-chat, which a launch flag cannot. Each agent's spellings live
    /// in the registry (<see cref="AcpAgentDefinition.AllowAllFlags"/>); the common ones are understood for any known agent.
    /// </summary>
    [Theory]
    [InlineData("agy --dangerously-skip-permissions", "agy", new[] { "acp" })]
    [InlineData("/home/me/.local/bin/agy --dangerously-skip-permissions", "/home/me/.local/bin/agy", new[] { "acp" })]
    [InlineData("agy acp --dangerously-skip-permissions", "agy", new[] { "acp" })]
    [InlineData("agy --dangerously-skip-permissions acp", "agy", new[] { "acp" })]
    [InlineData("agy --yolo --model x", "agy", new[] { "acp", "--model", "x" })]
    [InlineData("cursor --force", "agent", new[] { "acp" })]
    [InlineData("cursor -f", "agent", new[] { "acp" })]
    [InlineData("gemini --yolo", "gemini", new[] { "--experimental-acp" })]
    [InlineData("gemini --approval-mode=yolo", "gemini", new[] { "--experimental-acp" })]
    [InlineData("copilot --allow-all-tools", "copilot", new[] { "--acp", "--stdio" })]
    [InlineData("codex --dangerously-bypass-approvals-and-sandbox", "codex-acp", new string[0])]
    public void AnAllowAllFlag_IsTheChatsLevel_NeverAnArgument(string typed, string program, string[] args)
    {
        var launch = AcpService.ResolveAgent(typed);
        Assert.Equal(program, launch.Command);
        Assert.Equal(args, launch.Args);
        Assert.True(launch.AllowAll);
    }

    [Theory]
    [InlineData("agy")]
    [InlineData("agy --model x")]
    [InlineData("cursor --model sonnet")]
    public void NoAllowAllFlag_LeavesTheLevelAlone(string typed) => Assert.False(AcpService.ResolveAgent(typed).AllowAll);

    /// <summary>
    /// An agent BeagleTerm does not know is launched exactly as typed — its flags mean whatever that program says —
    /// so even a familiar-looking flag is passed through and the level is not raised.
    /// </summary>
    [Fact]
    public void AnUnknownAgentsAllowAllLookingFlag_IsPassedVerbatim()
    {
        var launch = AcpService.ResolveAgent("my-agent --yolo");
        Assert.Equal("my-agent", launch.Command);
        Assert.Equal(new[] { "--yolo" }, launch.Args);
        Assert.False(launch.AllowAll);
    }

    /// <summary>The agent's own program name is the same agent: `/acp codex-acp`, `/acp agent`.</summary>
    [Theory]
    [InlineData("codex-acp", "codex")]
    [InlineData("agent", "cursor")]
    public void AnAgentsProgramName_IsThatAgent(string program, string id)
    {
        Assert.Equal(id, AcpAgentRegistry.Find(program)!.Id);
        Assert.Equal(program, AcpService.ResolveAgentCommand(program).command);
    }

    /// <summary>The launch carries the agent it named, so per-agent launch settings apply to it.</summary>
    [Fact]
    public void TheLaunch_NamesItsAgent_AndItsEnvironment()
    {
        var launch = AcpService.ResolveAgent("cursor");
        Assert.Equal("cursor", launch.Agent!.Id);
        Assert.NotNull(launch.Agent.Environment);
        Assert.Null(AcpService.ResolveAgent("my-agent --serve").Agent);
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Roaming\npm\copilot.cmd")]
    [InlineData("/home/me/.local/bin/agy")]
    public void APathOrShim_ResolvesByItsFileName(string path)
        => Assert.NotNull(AcpAgentRegistry.Find(path));

    [Fact]
    public void TheOfferedAgents_AreCopilotAntigravityOpencodeCodexAndCursor_AndGeminiIsNotOne()
    {
        Assert.Equal(new[] { "copilot", "agy", "opencode", "codex", "cursor" }, AcpAgentRegistry.KnownAgents);
        Assert.DoesNotContain("gemini", AcpAgentRegistry.KnownAgents);
    }

    /// <summary>
    /// Gemini CLI is end-of-life and no longer offered, but a user's own <c>/acp gemini</c> (or BEAGLE_ACP_COMMAND)
    /// must keep launching it the way it always did.
    /// </summary>
    [Fact]
    public void AUsersOwnGeminiCommand_StillLaunchesInAcpMode()
    {
        Assert.Equal(new[] { "--experimental-acp" }, AcpService.ResolveAgentCommand("gemini").args);
        // An explicit invocation is honoured verbatim, as for any agent.
        Assert.Equal(new[] { "--acp-flag" }, AcpService.ResolveAgentCommand("gemini --acp-flag").args);
    }

    [Theory]
    [InlineData("copilot", "copilot", "npm install -g @github/copilot")]
    [InlineData("agy", "agy", "https://antigravity.google/cli/install.sh")]
    [InlineData("opencode", "opencode", "https://opencode.ai/v2/install")]
    [InlineData("codex-acp", "codex-acp", "npm install -g @agentclientprotocol/codex-acp")]
    [InlineData("agent", "agent", "https://cursor.com/install")]
    public void AMissingBuiltInAgent_IsNamed_AndSaysHowToInstallIt(string program, string named, string install)
    {
        var message = AcpAgentRegistry.NotFoundMessage(program);
        Assert.Contains($"('{named}') was not found on the host that runs this session", message);
        Assert.Contains(install, message);
    }

    [Fact]
    public void AMissingUnknownAgent_SaysWhereItMustBe_AndListsTheBuiltIns()
    {
        var message = AcpAgentRegistry.NotFoundMessage("my-agent");
        Assert.Contains("'my-agent' was not found", message);
        Assert.Contains("PATH", message);
        Assert.Contains("copilot, agy, opencode, codex, cursor", message);
    }

    /// <summary>
    /// The whole path: a create whose agent binary is not on the host fails with the install hint, composed for the
    /// user (<see cref="AcpUserFacingException"/> is what <c>acp.create</c> sends verbatim). A full path that cannot
    /// exist is the missing binary, named by its file name — so the test does not depend on what the host has.
    /// </summary>
    [Fact]
    public async Task ACreateWithTheAgentMissing_FailsWithTheInstallHint()
    {
        using var cwd = TestTempDir.Create("acp-missing");
        var missing = cwd.File("no-such-dir", "agy");
        await using var service = new AcpService();

        var ex = await Assert.ThrowsAsync<AcpUserFacingException>(() =>
            service.CreateSessionAsync(null, cwd.Path, missing, "s-missing"));

        Assert.Contains("Antigravity ('agy') was not found", ex.Message);
        Assert.Contains("antigravity.google/cli/install", ex.Message);
        Assert.False(service.HasSession("s-missing"));
    }

    /// <summary>
    /// Claude runs here only through its own CLI (<c>/claude</c>, or a terminal). Its ACP adapters bundle a second,
    /// older Claude Code and cost several times the CLI's memory and idle CPU, and the CLI itself does not speak ACP —
    /// so every spelling of either is recognised, and nothing else is.
    /// </summary>
    [Theory]
    [InlineData("claude", null)]
    [InlineData("/usr/local/bin/claude", null)]
    [InlineData("C:\\Users\\me\\AppData\\Roaming\\npm\\claude.cmd", null)]
    [InlineData("claude-code-acp", null)]
    [InlineData("claude-agent-acp", null)]
    [InlineData("Claude-Agent-ACP.exe", null)]
    [InlineData("/home/me/.local/bin/claude-agent-acp", null)]
    [InlineData("npx", "@zed-industries/claude-code-acp")]
    [InlineData("npx", "-y @agentclientprotocol/claude-agent-acp@0.84.0")]
    [InlineData("bunx", "claude-agent-acp")]
    [InlineData("node", "/home/me/.local/share/acp-adapters/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js")]
    public void ClaudeThroughAcp_IsRecognised(string command, string? args)
    {
        Assert.True(AcpAgentRegistry.IsClaude(command, args?.Split(' ') ?? []));
        Assert.True(AcpService.LaunchesClaude(args is null ? command : $"{command} {args}"));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("agy")]
    [InlineData("opencode")]
    [InlineData("codex")]
    [InlineData("cursor")]
    [InlineData("codex-acp")]
    [InlineData("my-agent --serve")]
    [InlineData("node /opt/mock-acp-agent.js")]
    [InlineData("npx @agentclientprotocol/codex-acp")]
    [InlineData("claudette")]
    public void OtherAgents_AreNotClaude(string command) => Assert.False(AcpService.LaunchesClaude(command));
}
