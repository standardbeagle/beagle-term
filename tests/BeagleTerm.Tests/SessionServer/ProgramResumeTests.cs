using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// OSC 7577, program resume: the wire (framing, MAC, time window, strict fields), the record rules
/// (owner must be a live same-user descendant, clear, owner exit, ancestor preference), where the record
/// is kept across a restart, and that the token goes nowhere but the terminal's environment.
/// </summary>
public class ProgramResumeTests
{
    // The spec's published vectors (token "dummy-token-replace-me", time 1795543200).
    private const string SpecToken = "dummy-token-replace-me";
    private const long SpecTime = 1795543200;
    private const string ClearBody =
        "pid=74877:time=1795543200:clear=1:mac=c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93";

    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);

    private static string Signed(string fields, string token, long time = SpecTime, int pid = 5)
    {
        var body = $"pid={pid}:time={time}:{fields}";
        return $"{body}:mac={Osc7577.Mac(B(body), token)}";
    }

    private static string Frame(string body, string terminator = "\u0007") => $"\u001b]7577;{body}{terminator}";

    // ── Authentication ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("pid=74877:time=1795543200:argv=bnZpbQ==,LVM=,L2hvbWUvdXNlci8ubG9jYWwvc3RhdGUvbnZpbS9zZXNzaW9ucy84ZjJjMWQudmlt:mac=9dbb99bfb856749a87563839d7ce9062818d78cf25909db93f309e0cd3b1909b", "nvim", null)]
    [InlineData("pid=74877:time=1795543200:argv=bGF6eWdpdA==:cwd=L2hvbWUvdXNlci9zcmMvcHJvamVjdA==:mac=35cb909805c380336efd3689a125acc774a9dec8422a1d21492ebec06ca758e1", "lazygit", "/home/user/src/project")]
    [InlineData("pid=90412:time=1795543200:argv=cmVzdW1lLXdyYXA=,c3No,ZGV2Ym94:mac=e76149d0ba54a83570ffab0583867dacdfa23928ba9d18604f0badea88b62b65", "resume-wrap", null)]
    public void ThePublishedReportsAuthenticate(string body, string program, string? cwd)
    {
        var report = Osc7577.Authenticate(B(body), SpecToken, SpecTime);
        var set = Assert.IsType<Osc7577.Set>(report?.Action);
        Assert.Equal(program, set.Argv[0]);
        Assert.Equal(cwd, set.Cwd);
    }

    [Fact]
    public void TheMacIsTheSpecsTestVector()
    {
        Assert.Equal("c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93",
            Osc7577.Mac(B("pid=74877:time=1795543200:clear=1"), SpecToken));
        var report = Osc7577.Authenticate(B(ClearBody), SpecToken, SpecTime);
        Assert.IsType<Osc7577.Clear>(report?.Action);
        Assert.Equal(74877, report!.Pid);
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(60, true)]
    [InlineData(-61, false)]
    [InlineData(61, false)]
    public void TheTimeWindowIsSixtySecondsEitherWay(long skew, bool accepted)
    {
        Assert.Equal(accepted, Osc7577.Authenticate(B(ClearBody), SpecToken, SpecTime + skew) is not null);
    }

    [Fact]
    public void AWrongMacIsIgnored_NotRejected()
    {
        Assert.Null(Osc7577.Authenticate(B(ClearBody), "other-token-other-token", SpecTime));
        Assert.Null(Osc7577.Authenticate(B(ClearBody.ToUpperInvariant()), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B(ClearBody[..^1] + "0"), SpecToken, SpecTime));
        // mac not last, missing, or the reserved "?" body
        Assert.Null(Osc7577.Authenticate(B(ClearBody + ":x=1"), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B("pid=74877:time=1795543200:clear=1"), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B("?"), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B(ClearBody), "", SpecTime));
    }

    [Fact]
    public void ATimeOrPidThatCannotBeReadIsIgnored()
    {
        Assert.Null(Osc7577.Authenticate(B(Signed("clear=1:time=99999999999999999999999", SpecToken)), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B(Signed("clear=1:pid=6", SpecToken)), SpecToken, SpecTime));
        Assert.Null(Osc7577.Authenticate(B(Signed("clear=1", SpecToken, pid: 0)), SpecToken, SpecTime));
    }

    [Theory]
    [InlineData("argv=Yg==:argv=Yg==")]  // duplicate key
    [InlineData("argv=Yg==:clear=1")]    // both
    [InlineData("argv=Yg==:need=later")] // a need we do not implement
    [InlineData("argv=Yg==:need=")]
    [InlineData("argv=Yg==:Tag=x")]      // key not lowercase
    [InlineData("argv=Yg==:unknown=!")]  // bad value char, even in an unknown key
    [InlineData("argv=Yg==:novalue")]
    [InlineData("argv=Yg=")]             // wrong padding
    [InlineData("argv=Yh==")]            // non-canonical trailing bits
    [InlineData("argv=Yg===")]
    [InlineData("argv=Yg==,wqA=,AA==")]  // NUL
    [InlineData("argv=Yg==,f4A=")]       // DEL
    [InlineData("argv=Yg==,woA=")]       // C1
    [InlineData("argv=Yg==,/w==")]       // invalid UTF-8
    [InlineData("argv=")]                // empty program
    [InlineData("argv=Li9h")]            // ./a, relative
    [InlineData("argv=LWE=")]            // -a, an option
    [InlineData("argv=Lg==")]            // .
    [InlineData("argv=Yg==:cwd=cmVs")]   // relative cwd
    [InlineData("clear=0")]
    [InlineData("cwd=Lw==")]             // neither argv nor clear
    public void AnAuthenticatedButMalformedReportIsRejected(string fields)
    {
        var report = Osc7577.Authenticate(B(Signed(fields, SpecToken)), SpecToken, SpecTime);
        Assert.NotNull(report);
        Assert.Null(report!.Action);
    }

    [Fact]
    public void UnknownKeysAreIgnored_EmptyArgumentsKept_PaddingOptional()
    {
        var report = Osc7577.Authenticate(B(Signed("argv=Yg,LA==,:unused=abc:need=cwd,argv", SpecToken)), SpecToken, SpecTime);
        var set = Assert.IsType<Osc7577.Set>(report?.Action);
        Assert.Equal(["b", ",", ""], set.Argv);
    }

    [Fact]
    public void ArgvIsCappedAtSixtyFour()
    {
        var args = "argv=Yg" + string.Concat(Enumerable.Repeat(",YQ", 63));
        Assert.NotNull(Osc7577.Authenticate(B(Signed(args, SpecToken)), SpecToken, SpecTime)?.Action);
        var report = Osc7577.Authenticate(B(Signed(args + ",YQ", SpecToken)), SpecToken, SpecTime);
        Assert.NotNull(report);
        Assert.Null(report!.Action);
    }

    [Fact]
    public void TheTokenIsLongRandomAndUrlSafe()
    {
        var a = Osc7577.NewToken();
        Assert.InRange(a.Length, 22, 64);
        Assert.Matches("^[A-Za-z0-9_-]+$", a);
        Assert.NotEqual(a, Osc7577.NewToken());
    }

    // ── Framing ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("\u0007")]
    [InlineData("\u001b\\")]
    public void AReportFramesAtEverySplitPoint(string terminator)
    {
        var frame = B(Frame(ClearBody, terminator));
        for (var split = 0; split <= frame.Length; split++)
        {
            var framer = new Osc7577Framer();
            var bodies = framer.Feed(frame.AsSpan(0, split));
            bodies.AddRange(framer.Feed(frame.AsSpan(split)));
            Assert.Equal(ClearBody, Encoding.ASCII.GetString(Assert.Single(bodies)));
        }
    }

    [Fact]
    public void AReportFramesWhenEveryByteIsItsOwnChunk()
    {
        var framer = new Osc7577Framer();
        var bodies = new List<byte[]>();
        foreach (var b in B("noise " + Frame(ClearBody) + " more"))
            bodies.AddRange(framer.Feed([b]));
        Assert.Single(bodies);
    }

    [Theory]
    [InlineData("\u0007")]
    [InlineData("\u001b\\")]
    public void AnOversizeReportIsDiscarded_AndTheNextOneStillFrames(string terminator)
    {
        var framer = new Osc7577Framer();
        var max = Osc7577.Limit - Osc7577.Open.Length - B(terminator).Length;
        Assert.Single(framer.Feed(B(Frame(new string('a', max), terminator))));
        Assert.Empty(framer.Feed(B(Frame(new string('a', max + 1), terminator))));
        Assert.Empty(framer.Feed(B(Frame(new string('a', 100_000), terminator))));
        Assert.Single(framer.Feed(B(Frame(ClearBody, terminator))));
    }

    [Fact]
    public void ACutShortReportIsNeverSeen()
    {
        var framer = new Osc7577Framer();
        Assert.Empty(framer.Feed(B("\u001b]7577;" + ClearBody + "\u0018")));          // CAN
        Assert.Empty(framer.Feed(B("\u001b]7577;" + ClearBody + "\u001b[0m")));       // a new escape
        Assert.Single(framer.Feed(B("output\u001b]0;title" + Frame(ClearBody))));     // after an unterminated OSC
        // A DCS's body is skipped whole, and a BEL does not end it — only ST (or a new escape) does.
        Assert.Empty(framer.Feed(B("\u001bP]7577;" + ClearBody + "\u0007 still the DCS")));
        Assert.Single(framer.Feed(B("\u001b\\" + Frame(ClearBody))));                // the DCS ended
        Assert.Empty(framer.Feed(B("\u001b]75770;" + ClearBody + "\u0007")));         // another OSC number
    }

    // ── The record rules ──────────────────────────────────────────────────────────────

    private sealed class FakeInspector : IResumeProcessInspector
    {
        public readonly ConcurrentDictionary<int, ProcInfo> Procs = new();
        public readonly ConcurrentDictionary<int, string> Cwds = new();
        public bool Unknown;
        public bool Supported => true;
        public uint CurrentUid => 1000;
        public ProcInfo? Inspect(int pid)
        {
            if (Unknown) throw new InvalidOperationException("cannot tell");
            return Procs.TryGetValue(pid, out var p) ? p : null;
        }
        public string? Cwd(int pid) => Cwds.TryGetValue(pid, out var c) ? c : null;
        public void Add(int pid, int parent, ulong start, uint uid = 1000) =>
            Procs[pid] = new ProcInfo(new ProcIdentity(pid, start), parent, uid);
    }

    private const string Token = "test-token-0123456789abcdef";

    private sealed class Rig
    {
        public readonly FakeInspector Procs = new();
        public readonly FakeTimeProvider Clock = new(DateTimeOffset.FromUnixTimeSeconds(SpecTime));
        public readonly List<ResumeCommand?> Saved = new();
        public readonly ProgramResumeTracker Tracker;

        public Rig()
        {
            // root shell 100 -> 200 -> 300; 400 is unrelated
            Procs.Add(100, 1, 10);
            Procs.Add(200, 100, 20);
            Procs.Add(300, 200, 30);
            Procs.Add(400, 1, 40);
            Tracker = new ProgramResumeTracker(Token, Procs, c => { lock (Saved) Saved.Add(c); }, Clock, pollOwners: false);
            Tracker.SetRoot(100);
        }

        public void Report(int pid, string fields, long? time = null) =>
            Tracker.Feed(B(Frame(Signed(fields, Token, time ?? Clock.GetUtcNow().ToUnixTimeSeconds(), pid))));
    }

    private static string Argv(params string[] args) =>
        "argv=" + string.Join(',', args.Select(a => Convert.ToBase64String(Encoding.UTF8.GetBytes(a))));

    private static string Cwd(string dir) => "cwd=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(dir));

    [Fact]
    public void ADescendantsReportBecomesTheResumeCommand_AndIsSaved()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim", "-S", "/work/s.vim") + ":" + Cwd("/src"));
        Assert.Equal(["nvim", "-S", "/work/s.vim"], rig.Tracker.Current!.Argv);
        Assert.Equal("/src", rig.Tracker.Current.Cwd);
        Assert.Single(rig.Saved);
    }

    [Fact]
    public void WithoutACwdTheOwnersDirectoryAtAcceptanceIsUsed()
    {
        var rig = new Rig();
        rig.Procs.Cwds[300] = "/home/u/proj";
        rig.Report(300, Argv("lazygit"));
        Assert.Equal("/home/u/proj", rig.Tracker.Current!.Cwd);
    }

    [Fact]
    public void TheOwnerOfTheRecordIsTheVerifiedReporter_AndNoneForASynthesisedOne()
    {
        var rig = new Rig();
        Assert.Null(rig.Tracker.CurrentOwner);
        rig.Tracker.Synthesize(new ResumeCommand(["claude", "--resume", "0f8fad5b-d9cb-469f-a165-70867728950e"], "/w"));
        Assert.Null(rig.Tracker.CurrentOwner); // BeagleTerm built it: no process to end
        rig.Report(300, Argv("claude", "--resume", "0f8fad5b-d9cb-469f-a165-70867728950e"));
        Assert.Equal(new ProcIdentity(300, 30), rig.Tracker.CurrentOwner);
        rig.Report(400, Argv("claude")); // not a descendant: never an owner
        Assert.Equal(300, rig.Tracker.CurrentOwner!.Value.Pid);
    }

    [Fact]
    public void TheRootItselfMayReport()
    {
        var rig = new Rig();
        rig.Report(100, Argv("claude", "--resume", "abc"));
        Assert.Equal("claude", rig.Tracker.Current!.Argv[0]);
    }

    [Theory]
    [InlineData(400)] // not a descendant
    [InlineData(999)] // not running
    public void AnOwnerThatIsNotALiveDescendantIsRejected(int pid)
    {
        var rig = new Rig();
        rig.Report(pid, Argv("nvim"));
        Assert.Null(rig.Tracker.Current);
        Assert.Empty(rig.Saved);
    }

    [Fact]
    public void AnOwnerOfAnotherUserIsRejected()
    {
        var rig = new Rig();
        rig.Procs.Add(300, 200, 30, uid: 0);
        rig.Report(300, Argv("nvim"));
        Assert.Null(rig.Tracker.Current);
    }

    [Fact]
    public void ARootPidReusedByAnotherProcessIsNotTheRoot()
    {
        var rig = new Rig();
        rig.Procs.Add(100, 1, 99);  // pid 100 restarted: different start time
        rig.Procs.Add(300, 100, 100);
        rig.Report(300, Argv("nvim"));
        Assert.Null(rig.Tracker.Current);
    }

    [Fact]
    public void AnOwnerThatCannotBeVerifiedFailsClosed()
    {
        var rig = new Rig();
        rig.Procs.Unknown = true;
        rig.Report(300, Argv("nvim"));
        Assert.Null(rig.Tracker.Current);
    }

    [Fact]
    public void WithNoRootNothingIsAccepted()
    {
        var procs = new FakeInspector();
        var saved = new List<ResumeCommand?>();
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(SpecTime));
        var tracker = new ProgramResumeTracker(Token, procs, saved.Add, clock, pollOwners: false);
        procs.Add(300, 1, 30);
        tracker.Feed(B(Frame(Signed(Argv("nvim"), Token, SpecTime, 300))));
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void ClearWithdrawsTheRecord()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        rig.Report(300, "clear=1");
        Assert.Null(rig.Tracker.Current);
        Assert.Null(rig.Saved[^1]);
    }

    [Fact]
    public void ARejectionRemovesThatOwnersRecord()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        rig.Report(300, "argv=Li9h"); // relative program: authenticated, rejected
        Assert.Null(rig.Tracker.Current);
    }

    [Fact]
    public void AnIgnoredReportChangesNothing()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        rig.Tracker.Feed(B(Frame(Signed("clear=1", "wrong-token-wrong-token", SpecTime, 300))));
        rig.Report(300, "clear=1", time: SpecTime - 120); // outside the window
        Assert.NotNull(rig.Tracker.Current);
    }

    [Fact]
    public void AReportOlderThanTheLastAcceptedOneIsIgnored()
    {
        var rig = new Rig();
        rig.Report(300, Argv("new"), time: SpecTime);
        rig.Report(300, Argv("old"), time: SpecTime - 5);
        Assert.Equal("new", rig.Tracker.Current!.Argv[0]);
        rig.Report(300, Argv("same-second"), time: SpecTime);
        Assert.Equal("same-second", rig.Tracker.Current!.Argv[0]);
    }

    [Fact]
    public void AnAncestorsRecordBeatsItsDescendants_AnUnrelatedOneGoesByRecency()
    {
        var rig = new Rig();
        rig.Report(200, Argv("ssh", "devbox"));
        rig.Report(300, Argv("nvim"));
        Assert.Equal("ssh", rig.Tracker.Current!.Argv[0]);
        rig.Report(200, "clear=1");
        Assert.Equal("nvim", rig.Tracker.Current!.Argv[0]);
    }

    [Fact]
    public void AnOwnerThatExitsIsDroppedAfterTheGrace_NotBefore()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        rig.Procs.Procs.TryRemove(300, out _);
        rig.Tracker.CheckOwners();
        rig.Clock.Advance(ProgramResumeTracker.ExitGrace - TimeSpan.FromMilliseconds(1));
        rig.Tracker.CheckOwners();
        Assert.NotNull(rig.Tracker.Current);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        rig.Tracker.CheckOwners();
        Assert.Null(rig.Tracker.Current);
        Assert.Null(rig.Saved[^1]);
    }

    [Fact]
    public void AnOwnerBackWithinTheGraceKeepsItsRecord_AReusedPidDoesNot()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        var original = rig.Procs.Procs[300];
        rig.Procs.Procs.TryRemove(300, out _);
        rig.Tracker.CheckOwners();
        rig.Procs.Procs[300] = original;
        rig.Tracker.CheckOwners();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Tracker.CheckOwners();
        Assert.NotNull(rig.Tracker.Current);

        rig.Procs.Add(300, 200, 31); // same pid, another process
        rig.Tracker.CheckOwners();
        rig.Clock.Advance(ProgramResumeTracker.ExitGrace);
        rig.Tracker.CheckOwners();
        Assert.Null(rig.Tracker.Current);
    }

    [Fact]
    public void AnOwnerTheHostCannotAnswerForIsLeftAlone()
    {
        var rig = new Rig();
        rig.Report(300, Argv("nvim"));
        rig.Procs.Unknown = true;
        rig.Tracker.CheckOwners();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Tracker.CheckOwners();
        Assert.NotNull(rig.Tracker.Current);
    }

    [Fact]
    public void ForgetDeletesTheRecord_DisposeKeepsIt()
    {
        var kept = new Rig();
        kept.Report(300, Argv("nvim"));
        kept.Tracker.Dispose();
        Assert.NotNull(Assert.Single(kept.Saved));
        kept.Report(300, "clear=1"); // after disposal nothing is accepted
        Assert.Single(kept.Saved);

        var ended = new Rig();
        ended.Report(300, Argv("nvim"));
        ended.Tracker.Forget();
        Assert.Null(ended.Saved[^1]);
    }

    // ── Persistence ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheRecordSurvivesInTheTranscriptStore_AndIsAnsweredForResumeFor()
    {
        using var temp = TestTempDir.Create("resume");
        var root = temp.File("root");
        await using (var store = new TranscriptStore(root))
        {
            ProgramResumeStore.Save(store, "proc-a", new ResumeCommand(["nvim", "-S", "a b.vim"], "/src"));
            ProgramResumeStore.Save(store, "proc-b", new ResumeCommand(["htop"], null));
            ProgramResumeStore.Save(store, "proc-c", new ResumeCommand(["gone"], null));
            ProgramResumeStore.Save(store, "proc-c", null);
            await store.FlushAsync();
        }

        // A new daemon, the same data directory: the record is read back by process id.
        await using var reopened = new TranscriptStore(root);
        var a = await ProgramResumeStore.LoadAsync(reopened, "proc-a", CancellationToken.None);
        Assert.Equal(["nvim", "-S", "a b.vim"], a!.Argv);
        Assert.Equal("/src", a.Cwd);
        Assert.Null(await ProgramResumeStore.LoadAsync(reopened, "proc-c", CancellationToken.None));

        using var asked = JsonDocument.Parse("""["proc-a","proc-b","proc-c","unknown",7]""");
        var resumable = await ProgramResumeStore.ResumableAsync(reopened, asked.RootElement, CancellationToken.None);
        var json = JsonSerializer.Serialize(resumable);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(["proc-a", "proc-b"], parsed.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("/src", parsed.RootElement.GetProperty("proc-a").GetProperty("cwd").GetString());
        Assert.False(parsed.RootElement.GetProperty("proc-b").TryGetProperty("cwd", out _));
        Assert.Null(await ProgramResumeStore.ResumableAsync(reopened, null, CancellationToken.None));
    }

    // ── Through a process ─────────────────────────────────────────────────────────────

    private sealed class FeedablePty : IPtyConnection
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
        public FeedablePty() => ReaderStream = new Reader(this);
        public void Feed(byte[] chunk) { _q.Enqueue(chunk); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePty p) : Stream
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

    private static (ManagedProcess Proc, FeedablePty Pty, List<ResumeCommand?> Saved, string Token) ProcessRig()
    {
        var procs = new FakeInspector();
        procs.Add(100, 1, 10);
        procs.Add(300, 100, 30);
        var saved = new List<ResumeCommand?>();
        var token = Osc7577.NewToken();
        var tracker = new ProgramResumeTracker(token, procs, c => { lock (saved) saved.Add(c); }, pollOwners: false);
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = "p-resume", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30, Pid = 100,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        proc.BindResume(tracker);
        proc.AttachAndStartReading(null);
        return (proc, pty, saved, token);
    }

    private static async Task<ResumeCommand?> WaitForCommand(ManagedProcess proc)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && proc.ResumeCommandForTest is null;) await Task.Delay(10);
        return proc.ResumeCommandForTest;
    }

    [Fact]
    public async Task AReportSplitAcrossReadsReachesTheRecord_AndADaemonLettingGoKeepsIt()
    {
        var (proc, pty, saved, token) = ProcessRig();
        var frame = B("before " + Frame(Signed(Argv("nvim"), token, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 300), "\u001b\\") + " after");
        pty.Feed(frame[..20]);
        pty.Feed(frame[20..]);
        Assert.Equal("nvim", (await WaitForCommand(proc))!.Argv[0]);

        proc.Dispose();
        lock (saved) Assert.DoesNotContain(null, saved); // a daemon shutdown is not the user ending it
    }

    [Fact]
    public async Task TheUserEndingTheTerminalForgetsTheRecord()
    {
        var (proc, pty, saved, token) = ProcessRig();
        using var _ = proc;
        pty.Feed(B(Frame(Signed(Argv("htop"), token, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 300))));
        Assert.NotNull(await WaitForCommand(proc));
        await proc.DeleteTranscriptAsync(CancellationToken.None); // what process.kill / sm.stop run
        lock (saved) Assert.Null(saved[^1]);
        Assert.Null(proc.ResumeCommandForTest);
    }

    // ── The token goes nowhere ────────────────────────────────────────────────────────

    [Fact]
    public void AnInheritedTokenIsNeverPassedOn()
    {
        var parent = new System.Collections.Hashtable { [Osc7577.TokenEnvVar] = "inherited-token-inherited", ["PATH"] = "/bin" };
        var env = PtyEnvironment.Build(80, 24, overlay: new Dictionary<string, string?> { [Osc7577.TokenEnvVar] = "overlay-token-overlay-tok" },
            parent: parent, autoSecrets: false);
        Assert.False(env.ContainsKey(Osc7577.TokenEnvVar));
        Assert.Equal("/bin", env["PATH"]);
    }

    [Fact]
    public void TheTokenAppearsInNoLogLineAndNoRecord()
    {
        var token = Osc7577.NewToken();
        var procs = new FakeInspector();
        procs.Add(100, 1, 10);
        procs.Add(300, 100, 30);
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(SpecTime));
        ResumeCommand? seen = null;
        // A persist that fails is logged: the line must say what failed, never with what.
        var tracker = new ProgramResumeTracker(token, procs, c => { seen = c; throw new IOException(token); }, clock, pollOwners: false);
        tracker.SetRoot(100);
        tracker.Feed(B(Frame(Signed(Argv("nvim"), token, SpecTime, 300))));
        tracker.Feed(B(Frame(Signed(Argv("x"), "not-the-token-not-the-token", SpecTime, 300))));

        Assert.NotNull(seen);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(seen));
        Assert.DoesNotContain(token, seen!.ToString());
        Assert.DoesNotContain(token, tracker.Current!.ToString());
        if (Environment.GetEnvironmentVariable("BEAGLE_SERVER_LOG") is { Length: > 0 } log && File.Exists(log))
        {
            // The log is written by its own thread: read it only once what was logged has reached the file. Read before
            // that, the file held only the banner whenever another suite kept the machine busy.
            Assert.True(ServerLog.Flush(TestTimeouts.Hang), "the server log did not drain");
            string text;
            using (var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                text = reader.ReadToEnd();
            Assert.Contains("OSC 7577: resume record not saved", text);
            Assert.DoesNotContain(token, text);
        }
    }

    [Fact]
    public void AnExitGrace_ThatThrows_DoesNotEscapeTheTimer()
    {
        var clock = new FakeTimeProvider();
        var asked = 0;
        using var tracker = ProgramResumeTracker.SynthesisOnly(_ => { },
            daemonStopping: () => { asked++; throw new InvalidOperationException("stopping?"); }, time: clock);
        tracker.ForgetAfterGrace();

        clock.Advance(ProgramResumeTracker.ExitGrace);

        Assert.Equal(1, asked);
    }

    private sealed class FailingInspector : IResumeProcessInspector
    {
        public bool Fails;
        public int Failed;
        public bool Supported => true;
        public uint CurrentUid => 1000;
        public string? Cwd(int pid) => null;
        public ProcInfo? Inspect(int pid)
        {
            if (Fails) { Failed++; throw new UnauthorizedAccessException("proc"); }
            return new ProcInfo(new ProcIdentity(pid, (ulong)pid), pid == 100 ? 1 : 100, 1000);
        }
    }

    [Fact]
    public void AnOwnerCheck_ThatThrows_DoesNotEscapeTheTimer_AndRunsAgain()
    {
        var procs = new FailingInspector();
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(SpecTime));
        var token = Osc7577.NewToken();
        using var tracker = new ProgramResumeTracker(token, procs, _ => { }, clock);
        tracker.SetRoot(100);
        tracker.Feed(B(Frame(Signed(Argv("nvim"), token, SpecTime, 300))));
        Assert.NotNull(tracker.Current);
        procs.Fails = true;

        clock.Advance(ProgramResumeTracker.OwnerPollInterval);
        clock.Advance(ProgramResumeTracker.OwnerPollInterval);

        Assert.Equal(2, procs.Failed);
    }
}
