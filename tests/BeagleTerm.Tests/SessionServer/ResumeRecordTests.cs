using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using System.Collections.Concurrent;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Resume records as the one mechanism behind every restart and restore: what the daemon synthesises
/// when a program reports nothing (claude's argv rule, a /claude chat's init line, an ACP
/// chat's provider id), how a program's own report beats a synthesised record, and the lifecycle —
/// cleared when the owner exits on its own (after a grace), kept when the daemon stops, discarded
/// when the user closes the chat — across a daemon restart (a reopened store).
/// </summary>
public class ResumeRecordTests
{
    private const string Uuid = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b";

    // ── The claude rule, shared with bctl's SessionStart hook ──────────────────────

    private static JsonElement Vectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "claude-resume-vectors.json"));
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static TheoryData<string> VectorNames()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("cases").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void TheClaudeRuleGivesTheSharedVectorsAnswers(string name)
    {
        var c = Vectors().GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var argv = c.GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToArray();
        var got = ClaudeResumeArgv.Build(argv, c.GetProperty("sessionId").GetString(), c.GetProperty("keepPrint").GetBoolean());
        var want = c.GetProperty("want");
        if (want.ValueKind == JsonValueKind.Null) Assert.Null(got);
        else Assert.Equal(want.EnumerateArray().Select(a => a.GetString()!).ToArray(), got);
    }

    [Fact]
    public void ATerminalWhoseArgvNamesItsConversationGetsASynthesisedRecord_ContinueDoesNot()
    {
        var named = ClaudeResumeArgv.ForNamedSession(["claude", "--dangerously-skip-permissions", "--resume", Uuid], "/src");
        Assert.NotNull(named);
        Assert.True(named!.Synthesized);
        Assert.Equal(["claude", "--dangerously-skip-permissions", "--resume", Uuid], named.Argv);
        Assert.Equal("/src", named.Cwd);
        // The newest conversation of a directory is never guessed: the hook reports the real id.
        Assert.Null(ClaudeResumeArgv.ForNamedSession(["claude", "--continue"], "/src"));
        Assert.Null(ClaudeResumeArgv.ForNamedSession(["claude"], "/src"));
    }

    /// <summary>A fork names the conversation it copies. Recorded under that id it would be resumed, and followed, as the original.</summary>
    [Fact]
    public void AForkIsRecordedOnlyUnderTheIdItWasGiven()
    {
        const string own = "11111111-2222-4333-8444-555555555555";
        Assert.Null(ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid, "--fork-session"], "/src"));
        var given = ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid, "--fork-session", "--session-id", own], "/src");
        Assert.Contains(own, given!.Argv);
        Assert.DoesNotContain(Uuid, given.Argv);
    }

    [Fact]
    public void TheInitScannerFindsTheConversation_SplitAnywhere_OnceEach()
    {
        var found = new List<string>();
        var scanner = new ClaudeInitScanner(found.Add);
        var stream = Encoding.UTF8.GetBytes(
            "{\"type\":\"assistant\",\"message\":\"init\"}\n" +
            $"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Uuid}\",\"model\":\"m\"}}\n" +
            $"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Uuid}\"}}\n" +
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"../../etc\"}\n" +
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"11111111-2222-4333-8444-555555555555\"}\n");
        for (var i = 0; i < stream.Length; i += 7) scanner.Feed(stream.AsSpan(i, Math.Min(7, stream.Length - i)));
        Assert.Equal([Uuid, "11111111-2222-4333-8444-555555555555"], found);
    }

    [Fact]
    public void TheInitScannerThatLostItsPlace_BeginsAtTheNextLine()
    {
        var found = new List<string>();
        var scanner = new ClaudeInitScanner(found.Add);
        var line = Encoding.UTF8.GetBytes($"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Uuid}\"}}\n");
        scanner.Feed(line.AsSpan(..30));
        scanner.LosePlace();
        scanner.Feed(line.AsSpan(30..));
        Assert.Empty(found);
        scanner.Feed(line);
        Assert.Equal([Uuid], found);
    }

    /// <summary>An init line as the CLI writes it with many plugins: the lists behind the id make it longer than what is kept of it.</summary>
    private static byte[] LongInit(string id) => ClaudeInitScanner.Line(
        $"{{\"type\":\"system\",\"subtype\":\"init\",\"cwd\":\"/src\",\"session_id\":\"{id}\",\"tools\":[\"{new string('t', ClaudeInitScanner.MaxHeadBytes)}\"],\"model\":\"m\"}}");

    [Theory]
    [InlineData(7)]
    [InlineData(4096)]
    [InlineData(1 << 20)]
    public void AnInitLineOfAnyLength_NamesTheConversation_AndTheNextLineIsRead(int chunk)
    {
        const string next = "11111111-2222-4333-8444-555555555555";
        var found = new List<string>();
        var scanner = new ClaudeInitScanner(found.Add);
        byte[] stream = [.. LongInit(Uuid), .. LongInit(Uuid), .. LongInit(next)];
        for (var i = 0; i < stream.Length; i += chunk) scanner.Feed(stream.AsSpan(i, Math.Min(chunk, stream.Length - i)));
        Assert.Equal([Uuid, next], found);
    }

    [Fact]
    public void ALongLineThatOnlyQuotesAnInit_NamesNothing()
    {
        var found = new List<string>();
        var scanner = new ClaudeInitScanner(found.Add);
        var quoted = $"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Uuid}\"}}";
        scanner.Feed(ClaudeInitScanner.Line($"{{\"type\":\"user\",\"message\":{quoted},\"rest\":\"{new string('x', ClaudeInitScanner.MaxHeadBytes)}\"}}"));
        scanner.Feed(Encoding.UTF8.GetBytes(new string('x', ClaudeInitScanner.MaxHeadBytes + 10) + quoted + "\n"));
        Assert.Empty(found);
    }

    /// <summary>A <c>/clear</c> late in a long chat: under the old id it would be resumed as the conversation the user left.</summary>
    [Fact]
    public void AConversationBegunAfterMuchOutput_IsTheOneRecorded()
    {
        const string next = "11111111-2222-4333-8444-555555555555";
        var found = new List<string>();
        var scanner = new ClaudeInitScanner(found.Add);
        scanner.Feed(LongInit(Uuid));
        var output = ClaudeInitScanner.Line($"{{\"type\":\"assistant\",\"message\":\"{new string('x', 100_000)}\"}}");
        for (var i = 0; i < 50; i++) scanner.Feed(output);
        scanner.Feed(LongInit(next));
        Assert.Equal([Uuid, next], found);
    }

    // ── Synthesised records in the tracker ──────────────────────────────────────────────

    private sealed class Rig
    {
        public readonly FakeTimeProvider Clock = new(DateTimeOffset.FromUnixTimeSeconds(1795543200));
        public readonly List<ResumeCommand?> Saved = new();
        public bool Stopping;
        public readonly ProgramResumeTracker Tracker;
        public Rig() => Tracker = ProgramResumeTracker.SynthesisOnly(c => Saved.Add(c), () => Stopping, Clock);
    }

    private static ResumeCommand ClaudeChat(string id = Uuid) =>
        new(ClaudeResumeArgv.Build(["claude", "-p", "--input-format", "stream-json"], id, keepPrint: true)!, "/src");

    [Fact]
    public void ASynthesisOnlyTrackerIssuesNoToken_AndAcceptsNoReport()
    {
        var rig = new Rig();
        Assert.Null(rig.Tracker.Token);
        rig.Tracker.Feed(Encoding.ASCII.GetBytes("\u001b]7577;pid=1:time=1795543200:clear=1:mac=" + new string('0', 64) + "\u0007"));
        Assert.Empty(rig.Saved);
    }

    [Fact]
    public void ASynthesisedRecordIsSaved_MarkedSynthesised_AndReplacedByANewConversation()
    {
        var rig = new Rig();
        rig.Tracker.Synthesize(ClaudeChat());
        Assert.True(rig.Tracker.Current!.Synthesized);
        Assert.Equal(Uuid, rig.Tracker.Current.Argv[^1]);
        rig.Tracker.Synthesize(ClaudeChat("11111111-2222-4333-8444-555555555555"));
        Assert.Equal(2, rig.Saved.Count);
        rig.Tracker.Synthesize(ClaudeChat("11111111-2222-4333-8444-555555555555")); // unchanged: not saved again
        Assert.Equal(2, rig.Saved.Count);
    }

    [Fact]
    public void ARelativeOrEmptyProgramIsNeverARecord()
    {
        Assert.False(new ResumeCommand([""], null).IsValid);
        Assert.False(new ResumeCommand([], null).IsValid);
        Assert.False(ResumeCommand.Agent(ResumeKinds.Acp, "", null).IsValid);
        var rig = new Rig();
        rig.Tracker.Synthesize(new ResumeCommand([""], null));
        Assert.Null(rig.Tracker.Current);
        Assert.Empty(rig.Saved);
    }

    [Fact]
    public void AnOwnerExitForgetsAfterTheGrace_NotBefore()
    {
        var rig = new Rig();
        rig.Tracker.Synthesize(ClaudeChat());
        rig.Tracker.ForgetAfterGrace();
        rig.Clock.Advance(ProgramResumeTracker.ExitGrace - TimeSpan.FromMilliseconds(1));
        Assert.NotNull(rig.Saved[^1]);
        // A disposal by retention in between does not save it: the program exited.
        rig.Tracker.Dispose();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(rig.Saved[^1]);
    }

    [Fact]
    public void AnExitWhileTheDaemonStopsIsTheTerminalEnding_TheRecordIsKept()
    {
        var rig = new Rig();
        rig.Tracker.Synthesize(ClaudeChat());
        rig.Tracker.ForgetAfterGrace();
        rig.Stopping = true; // SaveState / DisposeAsync within the grace
        rig.Tracker.Dispose();
        rig.Clock.Advance(ProgramResumeTracker.ExitGrace * 2);
        Assert.NotNull(Assert.Single(rig.Saved));
    }

    [Fact]
    public void TheUserClosingItForgetsAtOnce_EvenAfterADisposal()
    {
        var rig = new Rig();
        rig.Tracker.Synthesize(ClaudeChat());
        rig.Tracker.Dispose();
        rig.Tracker.Forget();
        Assert.Null(rig.Saved[^1]);
    }

    // ── The store: every kind, across a daemon restart ───────────────────────────────────

    /// <summary>
    /// A chat recorded while Claude could still be started through an ACP adapter: BeagleTerm no longer starts those,
    /// so its record reads back as the /claude chat that resumes the same conversation (the adapter's session id is
    /// Claude Code's), in the chat's directory. Nothing is dropped; another agent's ACP record is untouched.
    /// </summary>
    [Theory]
    [InlineData("claude-agent-acp")]
    [InlineData("/home/me/.local/bin/claude-code-acp")]
    [InlineData("npx @agentclientprotocol/claude-agent-acp@0.84.0")]
    public async Task AClaudeAdapterChat_ReadsBackAsTheClaudeChatThatResumesIt(string command)
    {
        using var temp = TestTempDir.Create("resume-rec");
        var root = temp.File("root");
        await using (var store = new TranscriptStore(root))
        {
            ProgramResumeStore.Save(store, "sess-claude-acp", ResumeCommand.Agent(ResumeKinds.Acp, Uuid, "/w", command: command));
            ProgramResumeStore.Save(store, "sess-claude-acp-odd", ResumeCommand.Agent(ResumeKinds.Acp, "not-a-uuid", "/w", command: command));
            ProgramResumeStore.Save(store, "sess-codex", ResumeCommand.Agent(ResumeKinds.Acp, Uuid, "/w", command: "codex-acp"));
            await store.FlushAsync();
        }

        await using var reopened = new TranscriptStore(root);
        var record = await ProgramResumeStore.LoadAsync(reopened, "sess-claude-acp", CancellationToken.None);
        Assert.NotNull(record);
        Assert.Equal(ResumeKinds.Argv, record!.Kind);
        Assert.Equal("/w", record.Cwd);
        Assert.True(record.Synthesized);
        Assert.Equal("claude", record.Argv[0]);
        Assert.Contains("stream-json", record.Argv);
        Assert.Equal(["--resume", Uuid], record.Argv.TakeLast(2));

        // An id that is not Claude's cannot be resumed by claude: the record stays as it was (its restart is refused
        // with the reason), never dropped.
        var odd = await ProgramResumeStore.LoadAsync(reopened, "sess-claude-acp-odd", CancellationToken.None);
        Assert.Equal(ResumeKinds.Acp, odd!.Kind);

        var codex = await ProgramResumeStore.LoadAsync(reopened, "sess-codex", CancellationToken.None);
        Assert.Equal(ResumeKinds.Acp, codex!.Kind);
        Assert.Equal("codex-acp", codex.Command);
    }

    [Fact]
    public async Task EveryKindSurvivesARestart_AndIsAnsweredOnTheWire()
    {
        using var temp = TestTempDir.Create("resume-rec");
        var root = temp.File("root");
        await using (var store = new TranscriptStore(root))
        {
            ProgramResumeStore.Save(store, "proc-claude", ClaudeChat() with { Synthesized = true });
            // A record the removed Copilot SDK surface wrote. Nothing can resume it any more.
            ProgramResumeStore.Save(store, "sess-copilot", ResumeCommand.Agent("copilot", "sdk-1", "/w", model: "gpt-5"));
            ProgramResumeStore.Save(store, "sess-acp", ResumeCommand.Agent(ResumeKinds.Acp, "agent-1", "/w", command: "gemini --experimental-acp"));
            await store.FlushAsync();
        }

        await using var reopened = new TranscriptStore(root);
        // The legacy Copilot record reads as no record: it is ignored, never offered as a resume.
        Assert.Null(await ProgramResumeStore.LoadAsync(reopened, "sess-copilot", CancellationToken.None));

        using var asked = JsonDocument.Parse("""["proc-claude","sess-copilot","sess-acp","none"]""");
        var wire = JsonSerializer.Serialize(await ProgramResumeStore.ResumableAsync(reopened, asked.RootElement, CancellationToken.None));
        using var parsed = JsonDocument.Parse(wire);
        var r = parsed.RootElement;
        Assert.False(r.TryGetProperty("none", out _));
        Assert.False(r.TryGetProperty("sess-copilot", out _));
        Assert.False(r.GetProperty("proc-claude").TryGetProperty("kind", out _)); // an argv: OSC 7577's own shape
        Assert.True(r.GetProperty("proc-claude").GetProperty("synthesized").GetBoolean());
        Assert.Equal(Uuid, r.GetProperty("proc-claude").GetProperty("argv").EnumerateArray().Last().GetString());
        Assert.Equal("acp", r.GetProperty("sess-acp").GetProperty("kind").GetString());
        Assert.Equal("agent-1", r.GetProperty("sess-acp").GetProperty("agentSessionId").GetString());
        Assert.Equal("gemini --experimental-acp", r.GetProperty("sess-acp").GetProperty("command").GetString());
    }

    [Fact]
    public async Task ADeferredForgetIsVoid_WhenTheDaemonStops_OrTheRecordWasWrittenAgain()
    {
        using var temp = TestTempDir.Create("resume-rec");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        var clock = new FakeTimeProvider();
        var record = ResumeCommand.Agent(ResumeKinds.Acp, "agent-1", "/w");

        ProgramResumeStore.Save(store, "exits", record);
        ProgramResumeStore.Save(store, "rewritten", record);
        ProgramResumeStore.ForgetAfterGrace(store, "exits", clock);
        ProgramResumeStore.ForgetAfterGrace(store, "rewritten", clock);
        ProgramResumeStore.Save(store, "rewritten", record with { AgentSessionId = "agent-2" }); // a restart under the same id
        clock.Advance(ProgramResumeTracker.ExitGrace);
        await store.FlushAsync();
        Assert.Null(await ProgramResumeStore.LoadAsync(store, "exits", CancellationToken.None));
        Assert.Equal("agent-2", (await ProgramResumeStore.LoadAsync(store, "rewritten", CancellationToken.None))!.AgentSessionId);

        ProgramResumeStore.Save(store, "kept", record);
        ProgramResumeStore.ForgetAfterGrace(store, "kept", clock);
        store.DaemonStopping = true;
        clock.Advance(ProgramResumeTracker.ExitGrace);
        await store.FlushAsync();
        Assert.NotNull(await ProgramResumeStore.LoadAsync(store, "kept", CancellationToken.None));
    }

    // ── Agent chats: the journal produces their records ──────────────────────────────────

    [Theory]
    [InlineData("acp")]
    public async Task AChatsRecordIsWrittenAtCreate_ClearedWhenItsAgentExits_DiscardedWhenClosed(string kind)
    {
        if (!ResumePolicy.Allowed) return; // an elevated test host keeps no records, by design
        using var temp = TestTempDir.Create("resume-rec");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        var clock = new FakeTimeProvider();
        var journal = new AgentSessionJournal(kind, store) { ResumeTime = clock };

        foreach (var id in new[] { "exits", "closed", "restart" })
        {
            var entry = journal.ReserveCreate(id, "client", "agy acp", "/w", out _)!;
            journal.CommitCreate(entry, "provider-" + id);
        }
        await store.FlushAsync();
        var made = await ProgramResumeStore.LoadAsync(store, "exits", CancellationToken.None);
        Assert.Equal(kind, made!.Kind);
        Assert.Equal("provider-exits", made.AgentSessionId);
        Assert.True(made.Synthesized);
        Assert.Equal("agy acp", made.Command);

        // The agent exits on its own: gone after the grace.
        journal.MarkExited("exits");
        clock.Advance(ProgramResumeTracker.ExitGrace);
        // The user closes the chat: gone at once.
        await journal.ForgetAsync("closed");
        await store.FlushAsync();
        Assert.Null(await ProgramResumeStore.LoadAsync(store, "exits", CancellationToken.None));
        Assert.Null(await ProgramResumeStore.LoadAsync(store, "closed", CancellationToken.None));

        // The daemon stopping takes the agent down: that is not an exit, the record is kept.
        store.DaemonStopping = true;
        journal.MarkExited("restart");
        clock.Advance(ProgramResumeTracker.ExitGrace);
        await store.FlushAsync();
        Assert.NotNull(await ProgramResumeStore.LoadAsync(store, "restart", CancellationToken.None));
    }

    [Fact]
    public async Task ARefusedResumeUnderARecoveredIdLeavesTheRecoveredRecordAlone()
    {
        if (!ResumePolicy.Allowed) return;
        using var temp = TestTempDir.Create("resume-rec");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        var clock = new FakeTimeProvider();
        var journal = new AgentSessionJournal("acp", store) { ResumeTime = clock };
        ProgramResumeStore.Save(store, "s", ResumeCommand.Agent(ResumeKinds.Acp, "agent-1", "/w"));

        // A create that is reserved but never committed (the agent refused) is marked exited.
        journal.ReserveCreate("s", "client", "gemini", "/w", out _);
        journal.MarkExited("s");
        clock.Advance(ProgramResumeTracker.ExitGrace);
        await store.FlushAsync();
        Assert.NotNull(await ProgramResumeStore.LoadAsync(store, "s", CancellationToken.None));
    }

    [Fact]
    public void AnElevatedDaemonKeepsNoRecordsWithoutTheOptIn()
    {
        // The rule itself: privileged and not opted in means no records.
        Assert.Equal(!Environment.IsPrivilegedProcess || ResumePolicy.ElevatedOptIn, ResumePolicy.Allowed);
    }

    // ── A /claude pipes process produces its own record ─────────────────────────────────

    private sealed class FeedablePipe : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 100;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public FeedablePipe() => ReaderStream = new Reader(this);
        public void Feed(byte[] chunk) { _q.Enqueue(chunk); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePipe p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                if (!p._q.TryDequeue(out var chunk)) return 0;
                chunk.CopyTo(b); return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    [Fact]
    public async Task AClaudeChatsInitLineBecomesItsRecord_WithItsFlagsAndDirectory()
    {
        var saved = new List<ResumeCommand?>();
        var tracker = ProgramResumeTracker.SynthesisOnly(c => { lock (saved) saved.Add(c); });
        var pipe = new FeedablePipe();
        var model = new ProcessModel
        {
            Id = "p-claude", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24, Pid = 100,
        };
        using var proc = new ManagedProcess(model, pipe, onExited: null, hasScreen: false) { ProcessTable = () => [] };
        string[] spawn = ["claude", "-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--dangerously-skip-permissions"];
        proc.BindClaudeResume(tracker, spawn, "/home/u/proj");
        proc.AttachAndStartReading(null);

        foreach (var part in LongInit(Uuid).Chunk(4096)) pipe.Feed(part); // as a pipe hands it over: never more than the reader's buffer
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && proc.ResumeCommandForTest is null;)
            await Task.Delay(10);

        var record = proc.ResumeCommandForTest;
        Assert.NotNull(record);
        Assert.True(record!.Synthesized);
        Assert.Equal([.. spawn, "--resume", Uuid], record.Argv);
        Assert.Equal("/home/u/proj", record.Cwd);

        // The user closing the chat discards it.
        proc.DeleteTranscript();
        lock (saved) Assert.Null(saved[^1]);
    }
}
