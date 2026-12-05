using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// <see cref="ClaudeTurnTail"/>: whether a Claude Code conversation's turn was open at the cut, read from the end
/// of its JSONL. Claude's format is not a stable interface: each shape below is a fixture of a line Claude Code
/// writes, and anything else must read as unknown ("don't send").
/// </summary>
public class ClaudeTurnTailTests
{
    private const string Sid = "0f8b3c1e-6a2d-4e5f-9b7a-1c2d3e4f5a6b";

    // ---- fixture lines (shapes Claude Code writes) ----
    private const string Prompt =
        """{"type":"user","sessionId":"S","cwd":"/w","message":{"role":"user","content":"fix the failing test"},"uuid":"u1"}""";
    private const string PromptBlocks =
        """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"and then run it"}]}}""";
    private const string ToolResult =
        """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"t1","type":"tool_result","content":"ok"}]},"toolUseResult":{"stdout":"ok"}}""";
    private const string ToolUse =
        """{"type":"assistant","message":{"role":"assistant","stop_reason":null,"content":[{"type":"tool_use","id":"t1","name":"Bash","input":{}}]}}""";
    private const string ToolUseStop =
        """{"type":"assistant","message":{"role":"assistant","stop_reason":"tool_use","content":[{"type":"text","text":"Running it."}]}}""";
    private const string EndTurn =
        """{"type":"assistant","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"Done."}]}}""";
    private const string ApiError =
        """{"type":"assistant","isApiErrorMessage":true,"message":{"role":"assistant","model":"<synthetic>","stop_reason":"stop_sequence","content":[{"type":"text","text":"API Error: 529 Overloaded"}]}}""";
    private const string Interrupted =
        """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"[Request interrupted by user]"}]}}""";
    private const string InterruptedToolUse =
        """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"[Request interrupted by user for tool use]","is_error":true}]}}""";
    private const string InterruptedString =
        """{"type":"user","message":{"role":"user","content":"[Request interrupted by user]"}}""";
    private const string ThinkingOnly =
        """{"type":"assistant","message":{"role":"assistant","stop_reason":null,"content":[{"type":"thinking","thinking":"hm"}]}}""";
    private const string TextNoStop =
        """{"type":"assistant","message":{"role":"assistant","stop_reason":null,"content":[{"type":"text","text":"partial"}]}}""";
    private const string LocalCommand =
        """{"type":"user","message":{"role":"user","content":"<command-name>/clear</command-name>\n<command-message>clear</command-message>"}}""";
    private const string Summary = """{"type":"summary","summary":"Fixing tests","leafUuid":"u9"}""";
    private const string SystemEntry = """{"type":"system","subtype":"compact_boundary","content":"Conversation compacted"}""";
    private const string Snapshot = """{"type":"file-history-snapshot","messageId":"m1","snapshot":{}}""";
    private const string Meta = """{"type":"user","isMeta":true,"message":{"role":"user","content":"Caveat: local commands"}}""";
    private const string Sidechain =
        """{"type":"assistant","isSidechain":true,"message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"sub done"}]}}""";

    private static TurnAtCut Classify(params string[] lines) =>
        ClaudeTurnTail.Classify(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"), fromStart: true);

    [Fact] public void ALastPrompt_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(EndTurn, Prompt));
    [Fact] public void ALastPromptInBlocks_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(EndTurn, PromptBlocks));
    [Fact] public void ALastToolResult_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(Prompt, ToolUse, ToolResult));
    [Fact] public void AnUnansweredToolUse_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(Prompt, ToolUse));
    [Fact] public void AToolUseStopReason_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(Prompt, ToolUseStop));
    [Fact] public void ThinkingWithNothingAfter_IsOpen() => Assert.Equal(TurnAtCut.Open, Classify(Prompt, ThinkingOnly));
    [Fact] public void EndTurn_IsEnded() => Assert.Equal(TurnAtCut.Ended, Classify(Prompt, ToolUse, ToolResult, EndTurn));
    [Fact] public void AnApiErrorMessage_IsEndedError() => Assert.Equal(TurnAtCut.EndedError, Classify(Prompt, ApiError));
    [Fact] public void AnInterruption_IsUserInterrupted() => Assert.Equal(TurnAtCut.UserInterrupted, Classify(Prompt, ToolUse, Interrupted));
    [Fact] public void AnInterruptedToolUse_IsUserInterrupted() => Assert.Equal(TurnAtCut.UserInterrupted, Classify(Prompt, ToolUse, InterruptedToolUse));
    [Fact] public void AnInterruptionAsAString_IsUserInterrupted() => Assert.Equal(TurnAtCut.UserInterrupted, Classify(Prompt, InterruptedString));

    [Fact]
    public void EntriesThatAreNotTurns_AreSkipped()
    {
        Assert.Equal(TurnAtCut.Open, Classify(EndTurn, Prompt, Summary, SystemEntry, Snapshot, Meta, Sidechain));
        Assert.Equal(TurnAtCut.Ended, Classify(Prompt, EndTurn, Snapshot, Summary));
    }

    [Fact] public void ATextReplyWithNoStopReason_IsUnknown() => Assert.Equal(TurnAtCut.Unknown, Classify(Prompt, TextNoStop));
    [Fact] public void ALocalSlashCommand_IsUnknown() => Assert.Equal(TurnAtCut.Unknown, Classify(EndTurn, LocalCommand));
    [Fact] public void NothingButNonTurns_IsUnknown() => Assert.Equal(TurnAtCut.Unknown, Classify(Summary, Snapshot));
    [Fact] public void AnEmptyFile_IsUnknown() => Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Classify([], fromStart: true));
    [Fact] public void Garbage_IsUnknown() => Assert.Equal(TurnAtCut.Unknown, Classify("not json", "{\"type\":42}", "[1,2]"));
    [Fact] public void AnUnrecognisedEntryType_IsUnknown() =>
        Assert.Equal(TurnAtCut.Unknown, Classify(Prompt, """{"type":"assistant","message":"just a string"}"""));

    [Fact]
    public void ATornLastLine_IsSkipped_AndTheLineBeforeDecides()
    {
        var bytes = Encoding.UTF8.GetBytes(Prompt + "\n" + EndTurn + "\n" + """{"type":"user","message":{"role":"us""");
        Assert.Equal(TurnAtCut.Ended, ClaudeTurnTail.Classify(bytes, fromStart: true));
    }

    [Fact]
    public void ATailFromMidFile_DropsItsCutOffFirstLine()
    {
        // The first line is the end of an entry the bounded read cut: it must not be read as one.
        var bytes = Encoding.UTF8.GetBytes("ssage\":{\"content\":\"x\"}}\n" + Summary + "\n");
        Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Classify(bytes, fromStart: false));
        Assert.Equal(TurnAtCut.Open, ClaudeTurnTail.Classify(Encoding.UTF8.GetBytes("junk\n" + Prompt + "\n"), fromStart: false));
    }

    [Theory]
    [InlineData("claude --resume " + Sid, Sid, false)]
    [InlineData("claude -r " + Sid + " --model opus", Sid, false)]
    [InlineData("claude --resume=" + Sid, Sid, false)]
    [InlineData("claude --session-id " + Sid, Sid, false)]
    [InlineData("/usr/bin/claude --continue", null, true)]
    [InlineData("claude -c --model opus", null, true)]
    public void FromArgv_FindsTheConversation(string line, string? id, bool cont)
    {
        var r = ClaudeTurnTail.FromArgv(line.Split(' '));
        Assert.NotNull(r);
        Assert.Equal(id, r!.SessionId);
        Assert.Equal(cont, r.Continue);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("claude --resume ../../etc/passwd")]
    [InlineData("claude --resume")]
    [InlineData("codex --continue")]
    [InlineData("bash -c claude --continue")]
    public void FromArgv_NamesNothing(string line) => Assert.Null(ClaudeTurnTail.FromArgv(line.Split(' ')));

    private sealed class Root : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bt-turntail-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(Path);
        public string Write(string project, string name, params string[] lines)
        {
            var dir = System.IO.Path.Combine(Path, project);
            Directory.CreateDirectory(dir);
            var file = System.IO.Path.Combine(dir, name);
            File.WriteAllText(file, string.Join("\n", lines) + "\n");
            return file;
        }
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    [Fact]
    public void Read_ByResumeId_ClassifiesThatConversation()
    {
        using var root = new Root();
        root.Write("-w-proj", Sid + ".jsonl", Prompt, ToolUse);
        var turn = ClaudeTurnTail.Read(root.Path, new(Sid, false), null, DateTime.UtcNow.AddMinutes(1), out var id);
        Assert.Equal(TurnAtCut.Open, turn);
        Assert.Equal(Sid, id);
    }

    [Fact]
    public void Read_AnIdThatIsNotAUuid_ReadsNothing()
    {
        using var root = new Root();
        root.Write("p", "x.jsonl", Prompt);
        Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Read(root.Path, new("x", false), null, DateTime.UtcNow, out var id));
        Assert.Null(id);
    }

    [Fact]
    public void Read_Continue_TakesTheDirectorysNewestConversation_NotOneWrittenAfterTheSpawn()
    {
        using var root = new Root();
        var cwd = OperatingSystem.IsWindows() ? @"C:\work\proj" : "/work/proj";
        var project = BeagleTerm.SessionServer.Capabilities.ClaudeSessionDirectory.Encode(cwd);
        var spawn = DateTime.UtcNow;
        var older = root.Write(project, "11111111-1111-4111-8111-111111111111.jsonl", Prompt, EndTurn);
        File.SetLastWriteTimeUtc(older, spawn.AddMinutes(-30));
        var cut = root.Write(project, Sid + ".jsonl", Prompt, ToolUse);
        File.SetLastWriteTimeUtc(cut, spawn.AddMinutes(-1));
        // The resumed program's own new file: newer than the spawn, so never the cut's.
        var after = root.Write(project, "22222222-2222-4222-8222-222222222222.jsonl", Prompt, EndTurn);
        File.SetLastWriteTimeUtc(after, spawn.AddSeconds(5));
        // Another directory's newer conversation is not this one's.
        File.SetLastWriteTimeUtc(root.Write("-elsewhere", "33333333-3333-4333-8333-333333333333.jsonl", EndTurn), spawn.AddMinutes(-0.5));

        var turn = ClaudeTurnTail.Read(root.Path, new(null, true), cwd, spawn, out var id);
        Assert.Equal(TurnAtCut.Open, turn);
        Assert.Equal(Sid, id);
    }

    [Fact]
    public void Read_ABigConversation_ReadsOnlyItsEnd()
    {
        using var root = new Root();
        var filler = Enumerable.Repeat(Prompt.Replace("fix the failing test", new string('x', 1000)), 600).ToArray();
        var file = root.Write("p", Sid + ".jsonl", [.. filler, EndTurn]);
        Assert.True(new FileInfo(file).Length > ClaudeTurnTail.MaxTailBytes);
        Assert.Equal(TurnAtCut.Ended, ClaudeTurnTail.Read(root.Path, new(Sid, false), null, DateTime.UtcNow, out _));
    }

    [Fact]
    public void Read_AProjectDirectoryThatIsALink_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return; // a directory symlink needs privileges there
        using var root = new Root();
        using var outside = new Root();
        outside.Write("real", Sid + ".jsonl", Prompt);
        Directory.CreateSymbolicLink(Path.Combine(root.Path, "linked"), Path.Combine(outside.Path, "real"));
        Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Read(root.Path, new(Sid, false), null, DateTime.UtcNow, out _));
    }

    [Fact]
    public void Read_AConversationFileThatIsALink_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var root = new Root();
        using var outside = new Root();
        var target = outside.Write("real", "target.jsonl", Prompt);
        Directory.CreateDirectory(Path.Combine(root.Path, "p"));
        File.CreateSymbolicLink(Path.Combine(root.Path, "p", Sid + ".jsonl"), target);
        Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Read(root.Path, new(Sid, false), null, DateTime.UtcNow, out _));
    }

    [Fact]
    public void Read_AMissingRoot_IsUnknown() =>
        Assert.Equal(TurnAtCut.Unknown, ClaudeTurnTail.Read(Path.Combine(Path.GetTempPath(), "bt-none-" + Guid.NewGuid()), new(Sid, false), null, DateTime.UtcNow, out _));
}
