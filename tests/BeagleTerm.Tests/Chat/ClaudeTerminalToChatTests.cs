using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// "Open as chat panel": the rules for moving a terminal's Claude conversation into a <c>/claude</c> chat. Pure logic —
/// the verdict, the chat's command line, and the transcript the chat opens on.
/// </summary>
public sealed class ClaudeTerminalToChatTests
{
    private const string Session = "1921dc4d-f038-447b-928c-ca1fafc786d7";

    // ── When it may go ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnIdleClaudeWithNothingInTheBackground_MayGo()
    {
        Assert.Null(ClaudeTerminalToChat.Check(ActivityClassifier.Idle, false, null, confirmStop: false));
    }

    [Fact]
    public void ARunningTurn_IsRefused_EvenWithConfirmStop()
    {
        // Stopping a turn is the user's act in the terminal; this action never interrupts one.
        var r = ClaudeTerminalToChat.Check(ActivityClassifier.Working, false, null, confirmStop: true);
        Assert.Equal(ClaudeTerminalToChat.Refusals.TurnRunning, r?.Reason);
    }

    [Fact]
    public void AQuestionWaitingOnTheUser_IsRefused()
    {
        var r = ClaudeTerminalToChat.Check(ActivityClassifier.NeedsInput, false, null, confirmStop: true);
        Assert.Equal(ClaudeTerminalToChat.Refusals.NeedsInput, r?.Reason);
    }

    [Fact]
    public void BackgroundWork_IsNamed_AndGoesOnlyWithConfirmStop()
    {
        var work = new ActivityClassifier.BackgroundWork(1, 2, 0)
        {
            Subagents = [new ActivityClassifier.Subagent("general-purpose", "Append timestamps to agent log", null)],
        };
        // The turn is over and only the background keeps it "working": that is background work, not a turn.
        var r = ClaudeTerminalToChat.Check(ActivityClassifier.Working, inBackground: true, work, confirmStop: false);
        Assert.Equal(ClaudeTerminalToChat.Refusals.BackgroundWork, r?.Reason);
        Assert.Contains("1 subagent, 2 shells", r!.Value.Message);
        Assert.Contains("general-purpose — Append timestamps to agent log", r.Value.Message);
        Assert.Contains("stops all of it", r.Value.Message);
        Assert.Null(ClaudeTerminalToChat.Check(ActivityClassifier.Working, inBackground: true, work, confirmStop: true));
    }

    // ── The chat's command line ──────────────────────────────────────────────────────────────

    [Fact]
    public void TheChat_SpeaksStreamJson_KeepsTheUsersFlags_AndResumesTheConversation()
    {
        var argv = ClaudeTerminalToChat.ChatArgv(
            ["claude", "--model", "claude-haiku-5-5", "--dangerously-skip-permissions", "--resume", Session], Session)!;
        Assert.Equal("claude", argv[0]);
        Assert.Equal(["stream-json"], argv.SkipWhile(a => a != "--input-format").Skip(1).Take(1));
        Assert.Equal(["stream-json"], argv.SkipWhile(a => a != "--output-format").Skip(1).Take(1));
        Assert.Equal(["stdio"], argv.SkipWhile(a => a != "--permission-prompt-tool").Skip(1).Take(1));
        Assert.Contains("--print", argv);
        Assert.Contains("--verbose", argv);
        Assert.Equal(["claude-haiku-5-5"], argv.SkipWhile(a => a != "--model").Skip(1).Take(1));
        Assert.Contains("--dangerously-skip-permissions", argv);
        Assert.Equal(["--resume", Session], argv.TakeLast(2));
        Assert.Single(argv, a => a == "--resume");
    }

    [Fact]
    public void TheChat_NeverDoublesTheProtocol_AndNeverResendsAPrompt()
    {
        var argv = ClaudeTerminalToChat.ChatArgv(
            ["claude", "-p", "--output-format", "text", "--verbose", "--include-partial-messages", "fix the build", "--resume", Session], Session)!;
        Assert.Single(argv, a => a == "--output-format");
        Assert.Single(argv, a => a == "--verbose");
        Assert.Single(argv, a => a == "--include-partial-messages");
        Assert.DoesNotContain("text", argv);
        Assert.DoesNotContain("fix the build", argv);
    }

    [Theory]
    [InlineData("vim")]
    [InlineData("")]
    public void NotClaude_HasNoChat(string program)
    {
        Assert.Null(ClaudeTerminalToChat.ChatArgv([program, "--resume", Session], Session));
        Assert.Null(ClaudeTerminalToChat.ChatArgv(["claude"], "not-a-uuid"));
    }

    [Fact]
    public void TheChatsProtocol_IsTheWindowsOwn()
    {
        // The twin of CLAUDE_STREAM_JSON_ARGS (claude-pty.ts): a chat the daemon starts is opened by that window.
        var ts = File.ReadAllText(Path.Combine(RepoRoot(), "src", "BeagleTerm.Frontend", "src", "lib", "utils", "claude-pty.ts"));
        var block = ts[ts.IndexOf("CLAUDE_STREAM_JSON_ARGS = [", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("] as const", StringComparison.Ordinal)];
        var windowArgs = System.Text.RegularExpressions.Regex.Matches(block, "'([^']*)'").Select(m => m.Groups[1].Value);
        Assert.Equal(windowArgs, ClaudeTerminalToChat.StreamJsonArgs);
    }

    // ── Where its transcript is ──────────────────────────────────────────────────────────────

    [Fact]
    public void TheConfigDir_IsTheProcesssOwn_ElseHomeDotClaude()
    {
        // Absolute in this host's own terms: a rooted "/x" is not fully qualified on Windows.
        var root = Path.GetFullPath("/work/claude-cfg-paths");
        var cfg = Path.Combine(root, "cfg");
        var home = Path.Combine(root, "home");
        var fallback = Path.Combine(root, "fallback");
        Assert.Equal(cfg, ClaudeTerminalToChat.ConfigDirOf(
            new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = cfg, ["HOME"] = home }, fallback));
        // A relative CLAUDE_CONFIG_DIR is the process's own working directory's business: never taken against ours.
        Assert.Equal(Path.Combine(home, ".claude"), ClaudeTerminalToChat.ConfigDirOf(
            new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "relative", ["HOME"] = home }, fallback));
        Assert.Equal(Path.Combine(fallback, ".claude"), ClaudeTerminalToChat.ConfigDirOf(new Dictionary<string, string>(), fallback));
    }

    private sealed class Inspector(bool supported) : IResumeProcessInspector
    {
        public bool Supported => supported;
        public uint CurrentUid => 1000;
        public ProcInfo? Inspect(int pid) => null; // what /proc says for every pid on a host without it
        public string? Cwd(int pid) => null;
    }

    [Fact]
    public void AHostThatCannotSeeTheCliExit_RefusesTheSwitch()
    {
        // Without this, "no such pid" from a host with no /proc read as "Claude exited", and a second CLI started on a
        // conversation the terminal's was still running (Windows).
        var r = ClaudeTerminalToChat.HostCheck(new Inspector(supported: false));
        Assert.Equal(ClaudeTerminalToChat.Refusals.UnsupportedHost, r?.Reason);
        Assert.Contains("/exit", r!.Value.Message);
        Assert.Null(ClaudeTerminalToChat.HostCheck(new Inspector(supported: true)));
    }

    [Fact]
    public void TheDaemonsOwnInspector_RefusesTheSwitchOnAHostWithoutProc()
    {
        // Windows and macOS daemons: the switch is refused before anything is signalled or spawned.
        if (OperatingSystem.IsLinux()) return;
        Assert.Equal(ClaudeTerminalToChat.Refusals.UnsupportedHost,
            ClaudeTerminalToChat.HostCheck(ProcResumeInspector.Instance)?.Reason);
    }

    [Fact]
    public void TheTranscript_IsFoundByItsSessionId_InWhicheverProjectFolder()
    {
        using var temp = TestTempDir.Create("claude-cfg");
        var root = temp.Path;
        Directory.CreateDirectory(Path.Combine(root, "projects", "-some-other-project"));
        var dir = Path.Combine(root, "projects", "-tmp-scratch-work");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, Session + ".jsonl"), "{}\n");
        Assert.Equal(Path.Combine(dir, Session + ".jsonl"), ClaudeSessionDirectory.Find(ClaudeSessionDirectory.ProjectsRootIn(root), Session)?.FullName);
        Assert.Null(ClaudeSessionDirectory.Find(ClaudeSessionDirectory.ProjectsRootIn(root), "0f8fad5b-d9cb-469f-a165-70867728950e"));
        Assert.Null(ClaudeSessionDirectory.Find(ClaudeSessionDirectory.ProjectsRootIn(root), "../../etc/passwd"));
        Assert.Null(ClaudeSessionDirectory.Find(Path.Combine(root, "missing"), Session));
    }

    // ── What the chat opens on ───────────────────────────────────────────────────────────────

    /// <summary>A transcript shaped as Claude Code 2.1.352 writes one (bookkeeping lines included).</summary>
    private static readonly string[] Transcript =
    [
        """{"type":"permission-mode","permissionMode":"default","sessionId":"S"}""",
        """{"type":"user","message":{"role":"user","content":"Remember the codeword AUBERGINE-42. Reply only: noted."},"uuid":"u1","sessionId":"S","isSidechain":false}""",
        """{"type":"attachment","attachment":{"type":"skill_listing"}}""",
        """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"noted."}]},"uuid":"a1","isSidechain":false}""",
        """{"type":"user","message":{"role":"user","content":"<command-name>/model</command-name>"},"uuid":"u2"}""",
        """{"type":"user","isMeta":true,"message":{"role":"user","content":"Caveat: internal"},"uuid":"u3"}""",
        """{"type":"assistant","isSidechain":true,"message":{"role":"assistant","content":[{"type":"text","text":"a subagent's"}]},"uuid":"a2"}""",
        """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"ls"}}]},"uuid":"a3"}""",
        """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"x"}]},"uuid":"u4"}""",
        "not json",
        "",
    ];

    [Fact]
    public void TheSeed_IsTheMainThread_AsStreamLines_MarkedAsSeeded()
    {
        var lines = ClaudeTerminalToChat.SeedFrom(Transcript, Session)
            .Select(b => JsonDocument.Parse(Encoding.UTF8.GetString(b)).RootElement.Clone()).ToList();
        Assert.Equal(["u1", "a1", "a3", "u4"], lines.Select(l => l.GetProperty("uuid").GetString()));
        Assert.All(lines, l =>
        {
            Assert.Equal(Session, l.GetProperty("session_id").GetString());
            Assert.True(l.GetProperty(ClaudeTerminalToChat.SeedMarker).GetBoolean());
            Assert.Equal(JsonValueKind.Null, l.GetProperty("parent_tool_use_id").ValueKind);
        });
        Assert.Equal("user", lines[0].GetProperty("type").GetString());
        Assert.Equal("Remember the codeword AUBERGINE-42. Reply only: noted.",
            lines[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("noted.", lines[1].GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>Else a resumed conversation shows all its old messages with the time it was resumed at.</summary>
    [Fact]
    public void TheSeed_KeepsWhenEachMessageWasWritten()
    {
        var lines = ClaudeTerminalToChat.SeedFrom(
            [
                """{"type":"user","timestamp":"2026-12-29T09:15:00.123Z","message":{"role":"user","content":"hello"},"uuid":"u1"}""",
                """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"hi"}]},"uuid":"a1"}""",
            ], Session).Select(b => JsonDocument.Parse(b).RootElement).ToList();
        Assert.Equal("2026-12-29T09:15:00.123Z", lines[0].GetProperty("timestamp").GetString());
        Assert.False(lines[1].TryGetProperty("timestamp", out _)); // unknown is not made up
    }

    /// <summary>After a compaction the CLI writes its own summary as a user entry. The user never said it.</summary>
    [Fact]
    public void TheSeed_LeavesOutTheSummaryOfACompaction() =>
        Assert.Empty(ClaudeTerminalToChat.SeedFrom(
            ["""{"type":"user","isCompactSummary":true,"message":{"role":"user","content":"This session is being continued"},"uuid":"u1"}"""], Session));

    [Fact]
    public void EverySeedLine_IsOneLine()
    {
        Assert.All(ClaudeTerminalToChat.SeedFrom(Transcript, Session), b =>
        {
            var s = Encoding.UTF8.GetString(b);
            Assert.EndsWith("\n", s);
            Assert.DoesNotContain('\n', s[..^1]);
        });
    }

    [Fact]
    public void ALongTranscript_IsReadFromItsTail_InWholeLines()
    {
        using var temp = TestTempDir.Create("claude-tail");
        var path = temp.File("tail.jsonl");
        var line = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"PAD"}]}}""";
        var pad = line.Replace("PAD", new string('x', 1000));
        using (var w = new StreamWriter(path))
        {
            var count = (int)(ClaudeTerminalToChat.MaxSeedBytes / pad.Length) + 50;
            for (var i = 0; i < count; i++) w.WriteLine(pad);
            w.WriteLine(line.Replace("PAD", "LAST"));
        }
        var tail = ClaudeTerminalToChat.ReadTail(path).ToList();
        Assert.Equal("LAST", JsonDocument.Parse(tail[^1]).RootElement.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.All(tail, l => JsonDocument.Parse(l).Dispose()); // no torn first line
        Assert.True(tail.Sum(l => l.Length + 1) <= ClaudeTerminalToChat.MaxSeedBytes);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
