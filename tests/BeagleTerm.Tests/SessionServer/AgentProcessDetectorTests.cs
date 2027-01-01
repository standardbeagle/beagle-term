using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

public class AgentProcessDetectorTests
{
    private static AgentProcessDetector.ProcInfo P(int pid, int ppid, string name, params string[] args) =>
        new(pid, ppid, name, args);

    [Fact]
    public void FindsAnAgentBelowTheShell_ByExecutableName()
    {
        var table = new[] { P(1, 0, "bash"), P(2, 1, "/usr/local/bin/claude"), P(3, 2, "git") };
        Assert.Equal("claude", AgentProcessDetector.Find(1, table));
    }

    [Fact]
    public void FindsAnInterpreterHostedAgent_ByItsScript()
    {
        var table = new[] { P(1, 0, "zsh"), P(2, 1, "node", "--no-warnings", "/opt/lib/codex.js") };
        Assert.Equal("codex", AgentProcessDetector.Find(1, table));
    }

    [Fact]
    public void ANodeProcessRunningSomethingElse_IsNotAnAgent()
    {
        var table = new[] { P(1, 0, "zsh"), P(2, 1, "node", "server.js") };
        Assert.Null(AgentProcessDetector.Find(1, table));
    }

    /// <summary>Unrelated programs are called <c>pi</c> and <c>atomic</c> too: only one that runs on node or bun, or from the agent's package, is it.</summary>
    [Theory]
    [InlineData("pi", "/usr/bin/node", "pi")]
    [InlineData("atomic", "/home/dev/.bun/bin/bun", "atomic")]
    [InlineData("pi", "/usr/local/bin/pi", null)]
    [InlineData("atomic", "/usr/bin/python3.12", null)]
    [InlineData("pi", null, null)]
    public void ANameOtherProgramsHaveToo_NeedsProof(string name, string? host, string? agent) =>
        Assert.Equal(agent, AgentProcessDetector.Match(P(2, 1, name) with { Host = host }));

    [Theory]
    [InlineData("pi", "node", "/home/dev/.local/bin/pi")]
    [InlineData("pi", "node.exe", @"C:\npm\node_modules\@earendil-works\pi-coding-agent\dist\bundle\cli.js")]
    [InlineData("atomic", "node", "/usr/lib/node_modules/@bastani/atomic/dist/cli.js")]
    [InlineData("kimi", "node", "/usr/lib/node_modules/@moonshot-ai/kimi-code/dist/main.mjs")]
    [InlineData("qwen", "node", "/usr/lib/node_modules/@qwen-code/qwen-code/cli-entry.js")]
    [InlineData("kimi", "kimi-code")]
    [InlineData("kiro-cli", "/home/dev/.local/bin/kiro-cli-chat")]
    [InlineData("cursor-agent", "/home/dev/.local/bin/agent", "/home/dev/.local/share/cursor-agent/versions/1/index.js")]
    [InlineData(null, "agent", "--serve")]
    [InlineData(null, "node", "pi.js")]
    [InlineData(null, "node", "/home/dev/bin/pi.js")]
    [InlineData(null, "python3", "/home/dev/bin/pi")]
    [InlineData(null, "node", "/home/dev/src/gemini-cli/scripts/build.js")]
    public void AnAgentUnderAnotherName_IsFoundByItsPackage(string? agent, string name, params string[] args) =>
        Assert.Equal(agent, AgentProcessDetector.Match(P(2, 1, name, args)));

    [Fact]
    public void OnlyTheShellsOwnDescendantsCount()
    {
        // claude runs under a DIFFERENT pane's shell.
        var table = new[] { P(1, 0, "bash"), P(10, 0, "bash"), P(11, 10, "claude") };
        Assert.Null(AgentProcessDetector.Find(1, table));
        Assert.Equal("claude", AgentProcessDetector.Find(10, table));
    }

    [Fact]
    public void TheNearestAgentWins_OverOneItStarted()
    {
        var table = new[] { P(1, 0, "bash"), P(2, 1, "claude"), P(3, 2, "codex") };
        Assert.Equal("claude", AgentProcessDetector.Find(1, table));
    }

    [Fact]
    public void ACyclicSnapshot_Terminates()
    {
        var table = new[] { P(1, 2, "bash"), P(2, 1, "sh") };
        Assert.Null(AgentProcessDetector.Find(1, table));
    }

    [Fact]
    public void WindowsExeNamesAndCase_AreNormalised()
    {
        Assert.Equal("claude", AgentProcessDetector.Match(P(2, 1, "Claude.EXE")));
        Assert.Equal("opencode", AgentProcessDetector.Match(P(2, 1, @"C:\tools\opencode.exe")));
    }

    [Fact]
    public void RulelessAgents_ReportWorkingAndIdleButNeverNeedsInput()
    {
        // A prompt-looking screen under a program with no rules is not believed.
        var v = ActivityClassifier.MatchPrompt("opencode", "Do you want to proceed?\n1. Yes\n2. No");
        Assert.Equal(ActivityClassifier.Idle, v.State);
        Assert.Equal(ActivityClassifier.Unknown, ActivityClassifier.MatchPrompt("vim", "x").State);
    }

    [Fact]
    public void TheLiveSnapshot_CanBeReadWithoutThrowing()
    {
        var snap = AgentProcessDetector.Snapshot();
        Assert.True(snap.Count > 0 || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()));
        Assert.Contains(snap, p => p.Pid == Environment.ProcessId);
    }

    /// <summary>The terminal's shell is 10, its agent 20; 30 is a shell the agent ran a command in, 40 a script of the agent's.</summary>
    [Theory]
    [InlineData(20, 20)] // its MCP server's parent
    [InlineData(30, 20)] // bash -c "bctl …"
    [InlineData(40, null)] // a script that asks for itself
    [InlineData(50, null)] // a shell the script ran
    [InlineData(10, null)] // the terminal's own shell
    [InlineData(99, null)] // no such process
    public void AgentAsking_IsTheAgentOrAShellItRanACommandIn(int asker, int? expected) =>
        Assert.Equal(expected, AgentProcessDetector.AgentAsking(10, asker,
        [
            new(10, 1, "bash", ["bash"]), new(20, 10, "claude", ["claude"]), new(30, 20, "bash", ["bash", "-c", "x"]),
            new(40, 30, "python3", ["python3", "deploy.py"]), new(50, 40, "sh", ["sh", "-c", "x"]),
        ]));
}
