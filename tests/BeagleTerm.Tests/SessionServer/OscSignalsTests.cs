using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>What a program says about itself in-band (OSC) reaches the owner: parsed, bounded, delivered once.</summary>
public class OscSignalsTests
{
    // ── The parser: pure ─────────────────────────────────────────────────────────────

    [Theory]
    // Claude Code: a spinner frame while working, a static glyph at rest — the same title either way.
    [InlineData("0;⠐ Fix the login flow", "Fix the login flow")]
    [InlineData("0;✳ Fix the login flow", "Fix the login flow")]
    [InlineData("2;user@host: ~/src", "user@host: ~/src")]
    [InlineData("2;", "")]
    [InlineData("0;✳", "")]
    [InlineData("0;*nix tools", "*nix tools")]
    public void Osc0And2_SetTheTitle_WithoutItsActivityGlyph(string payload, string expected)
    {
        Assert.Equal(expected, OscSignals.ParseTitle(payload));
    }

    [Theory]
    [InlineData("9;Build finished")]
    [InlineData("1;icon name")]
    [InlineData("7;file:///home")]
    [InlineData("0")]
    public void OtherOscs_AreNotTitles(string payload)
    {
        Assert.Null(OscSignals.ParseTitle(payload));
    }

    [Fact]
    public void ATitle_IsBoundedAndControlStripped()
    {
        var title = OscSignals.ParseTitle("0;" + new string('x', 500) + "\u0007");
        Assert.Equal(OscSignals.MaxTitleChars, title!.Length);
    }

    [Fact]
    public void Osc9_IsANotification()
    {
        var n = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("9;Build finished"));
        Assert.Equal("", n.Title);
        Assert.Equal("Build finished", n.Body);
    }

    [Fact]
    public void Osc777_CarriesTitleAndBody_AndABodyMayContainSemicolons()
    {
        var n = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("777;notify;Claude;needs; your input"));
        Assert.Equal("Claude", n.Title);
        Assert.Equal("needs; your input", n.Body);
    }

    [Fact]
    public void Osc99_ParsesAPiece_WithItsIdPartAndDoneFlag()
    {
        var title = Assert.IsType<OscSignals.NotifyPart>(OscSignals.Parse("99;i=1:d=0;Build"));
        Assert.Equal(("1", "title", "Build", false), (title.Id, title.Part, title.Text, title.Done));
        var body = Assert.IsType<OscSignals.NotifyPart>(OscSignals.Parse("99;i=1:p=body;all green"));
        Assert.Equal(("1", "body", "all green", true), (body.Id, body.Part, body.Text, body.Done));
    }

    [Fact]
    public void Osc99_Base64PayloadIsDecoded_AndBadBase64OrOtherPartsOrBadIdsAreIgnored()
    {
        var n = Assert.IsType<OscSignals.NotifyPart>(OscSignals.Parse("99;e=1;" + Convert.ToBase64String("héllo"u8.ToArray())));
        Assert.Equal("héllo", n.Text);
        Assert.Null(OscSignals.Parse("99;e=1;!!notbase64!!"));
        Assert.Null(OscSignals.Parse("99;p=icon;x"));
        Assert.Null(OscSignals.Parse("99;i=" + new string('x', OscSignals.MaxNotifyIdChars + 1) + ";t"));
        Assert.Null(OscSignals.Parse("99;i=a\u202Eb;t"));
    }

    /// <summary>
    /// kitty's documented two-piece form: the title with d=0, then the body under the same id. Piece by
    /// piece the body replaced the title; joined, the owner gets one notification with both.
    /// </summary>
    [Fact]
    public void Osc99_PiecesUnderOneId_AreJoinedIntoOneNotification()
    {
        var asm = new Osc99Assembler();
        var t0 = DateTime.UtcNow;
        Assert.Null(asm.Feed(Part("99;i=7:d=0;Build "), t0));
        Assert.Null(asm.Feed(Part("99;i=7:d=0;finished"), t0));
        Assert.Null(asm.Feed(Part("99;i=7:p=body:d=0;all "), t0));
        var n = asm.Feed(Part("99;i=7:p=body;green\u0007"), t0);
        Assert.Equal(new OscSignals.Notify("Build finished", "all green"), n);
        Assert.Equal(0, asm.PendingCount);
    }

    [Fact]
    public void Osc99_ASinglePiece_IsDeliveredAsItIs_ControlsStripped_AndAnEmptyOneSaysNothing()
    {
        var asm = new Osc99Assembler();
        Assert.Equal(new OscSignals.Notify("abc", ""), asm.Feed(Part("99;;a\u0007b\u001bc"), DateTime.UtcNow));
        Assert.Null(asm.Feed(Part("99;i=1;"), DateTime.UtcNow));
    }

    [Fact]
    public void Osc99_PendingState_IsBoundedByIdsBytesAndAge()
    {
        var t0 = DateTime.UtcNow;
        // Ids: past the cap, the oldest is evicted (its pieces never complete).
        var asm = new Osc99Assembler();
        for (var i = 0; i < Osc99Assembler.MaxPendingIds + 5; i++) asm.Feed(Part($"99;i=n{i}:d=0;t{i}"), t0);
        Assert.Equal(Osc99Assembler.MaxPendingIds, asm.PendingCount);
        Assert.Equal(new OscSignals.Notify("", "b"), asm.Feed(Part("99;i=n0:p=body;b"), t0));
        // Bytes: a part keeps at most MaxPartChars raw characters, and the result is cut as usual.
        var big = new Osc99Assembler();
        for (var i = 0; i < 50; i++) big.Feed(Part("99;i=b:p=body:d=0;" + new string('x', 1000)), t0);
        var n = big.Feed(Part("99;i=b:p=body;end"), t0)!;
        Assert.Equal(OscSignals.MaxTextChars, n.Body.Length);
        // Age: a notification whose last piece never came is dropped, not held forever.
        var aged = new Osc99Assembler();
        aged.Feed(Part("99;i=a:d=0;old title"), t0);
        Assert.Equal(new OscSignals.Notify("", "late"),
            aged.Feed(Part("99;i=a:p=body;late"), t0 + Osc99Assembler.MaxAge + TimeSpan.FromSeconds(1)));
    }

    private static OscSignals.NotifyPart Part(string payload) => Assert.IsType<OscSignals.NotifyPart>(OscSignals.Parse(payload));

    // ── OSC 1337 SetUserVar ──────────────────────────────────────────────────────────

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void SetUserVar_DecodesAndSanitizesTheValue()
    {
        var v = Assert.IsType<OscSignals.UserVar>(OscSignals.Parse("1337;SetUserVar=git_branch=" + B64("main\u001b[31m\u202Eevil")));
        Assert.Equal("git_branch", v.Name);
        Assert.Equal("main[31mevil", v.Value);
        var cut = Assert.IsType<OscSignals.UserVar>(OscSignals.Parse("1337;SetUserVar=x=" + B64(new string('y', 1000))));
        Assert.Equal(OscSignals.MaxUserVarValue, cut.Value.Length);
    }

    [Theory]
    [InlineData("1337;SetUserVar=1bad=eA==")]
    [InlineData("1337;SetUserVar=a b=eA==")]
    [InlineData("1337;SetUserVar==eA==")]
    [InlineData("1337;SetUserVar=name=!!notbase64")]
    [InlineData("1337;SetUserVar=name=/w==")]
    [InlineData("1337;SetUserVar=noequals")]
    public void SetUserVar_BadNamesOrValues_AreRefused(string payload) => Assert.Null(OscSignals.Parse(payload));

    [Fact]
    public void SetUserVar_ANameOverTheLengthCap_IsRefused() =>
        Assert.Null(OscSignals.Parse("1337;SetUserVar=" + new string('n', OscSignals.MaxUserVarName + 1) + "=eA=="));

    [Fact]
    public void UserVarMap_IsBounded_RefusesNewNamesPastTheCap_AndUnsetsOnEmpty()
    {
        var map = new UserVarMap();
        Assert.Null(map.Snapshot);
        for (var i = 0; i < UserVarMap.MaxVars; i++) Assert.True(map.Apply(new OscSignals.UserVar($"v{i}", "x")));
        Assert.False(map.Apply(new OscSignals.UserVar("one_more", "x")));
        Assert.True(map.Apply(new OscSignals.UserVar("v0", "changed")));
        var before = map.Snapshot;
        Assert.False(map.Apply(new OscSignals.UserVar("v0", "changed")));
        Assert.Same(before, map.Snapshot);
        Assert.True(map.Apply(new OscSignals.UserVar("v1", "")));
        Assert.Equal(UserVarMap.MaxVars - 1, map.Snapshot!.Count);
        Assert.False(map.Snapshot.ContainsKey("one_more"));
    }

    /// <summary>herdr's short form is a Program Status report (OSC 7501); the rules are ProgramStatusTests'.</summary>
    [Theory]
    [InlineData("7501;state=blocked:app=claude", "blocked", "claude")]
    [InlineData("7501;app=codex:state=working", "working", "codex")]
    [InlineData("7501;state=idle", "idle", null)]
    [InlineData("7501;state=done:app=pi", "done", "pi")]
    public void Osc7501_IsAProgramStatusReport(string payload, string state, string? app)
    {
        var s = Assert.IsType<OscSignals.ProgramStatus>(OscSignals.Parse(payload));
        var r = Assert.IsType<ProgramStatusProtocol.Report>(s.Parsed);
        Assert.Equal(state, r.State);
        Assert.Equal(app, r.App);
    }

    [Theory]
    [InlineData("7501;state=bogus")]
    [InlineData("7501;app=claude")]
    [InlineData("7501;")]
    public void Osc7501_UnknownOrMissingState_SaysNothing(string payload) =>
        Assert.Null(OscSignals.Parse(payload));

    [Theory]
    [InlineData("133;A")]
    [InlineData("133;A;cl=m")]
    public void Osc133A_IsAPromptStart(string payload) =>
        Assert.IsType<OscSignals.PromptStart>(OscSignals.Parse(payload));

    [Theory]
    [InlineData("133;B")]
    [InlineData("133;C")]
    [InlineData("133;D;0")]
    [InlineData("133;AB")]
    public void Osc133_OtherMarks_AreNotAPromptStart(string payload) => Assert.Null(OscSignals.Parse(payload));

    [Theory]
    [InlineData("9;4;1;42", "normal", 42)]
    [InlineData("9;4;2;90", "error", 90)]
    [InlineData("9;4;1;250", "normal", 100)]   // clamped
    [InlineData("9;4;3", "indeterminate", null)]
    [InlineData("9;4;0", "clear", null)]
    public void Osc9_4_IsProgress(string payload, string state, int? percent)
    {
        var p = Assert.IsType<OscSignals.Progress>(OscSignals.Parse(payload));
        Assert.Equal(state, p.State);
        Assert.Equal(percent, p.Percent);
    }

    [Fact]
    public void BeagleState_NamesAKnownStateWithOptionalEvidence()
    {
        var s = Assert.IsType<OscSignals.State>(OscSignals.Parse("1337;BeagleState=needs-input;Allow edit to x.cs?"));
        Assert.Equal("needs-input", s.Value);
        Assert.Equal("Allow edit to x.cs?", s.Evidence);
        Assert.Null(Assert.IsType<OscSignals.State>(OscSignals.Parse("1337;BeagleState=idle")).Evidence);
    }

    [Theory]
    [InlineData("1337;BeagleState=exploding")]     // unknown state
    [InlineData("1337;SomethingElse=1")]           // someone else's iTerm2 sequence
    [InlineData("777;nope;a;b")]                   // not 'notify'
    [InlineData("9;")]                             // empty text
    [InlineData("9;4;9;1")]                        // unknown progress state
    [InlineData("9;1;500")]                        // ConEmu sleep
    [InlineData("9;12")]                           // ConEmu prompt start
    [InlineData("0;window title")]                 // not ours
    [InlineData("")]
    [InlineData(null)]
    public void NotOurs_IsIgnored(string? payload) => Assert.Null(OscSignals.Parse(payload));

    [Theory]
    [InlineData("9;9;\"C:\\Users\\me\\src\"", "C:\\Users\\me\\src", null)]   // ConEmu / Windows Terminal, quoted
    [InlineData("9;9;/home/me/src", "/home/me/src", null)]
    [InlineData("7;file://box/home/me/my%20src", "/home/me/my src", "box")]               // OSC 7, percent-decoded
    [InlineData("7;file:///C:/Users/me/src", @"C:\Users\me\src", "")]                   // a drive path loses the URL's slash, takes Windows' separator
    public void AWorkingDirectoryReport_IsACwdNeverANotification(string payload, string path, string? host)
    {
        var r = Assert.IsType<OscSignals.CwdReport>(OscSignals.Parse(payload));
        Assert.Equal(path, r.Path);
        Assert.Equal(host, r.Host);
    }

    [Theory]
    [InlineData("7;http://box/home")]      // not a file URL
    [InlineData("7;file://box")]           // no path
    [InlineData("9;9;")]                   // nothing reported
    [InlineData("9;9;\"/a\u0007b\"")]      // a control character
    public void AMalformedWorkingDirectoryReport_IsIgnored(string payload) => Assert.Null(OscSignals.Parse(payload));

    [Fact]
    public void Text_IsBoundedAndStrippedOfControlCharacters()
    {
        var n = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("9;" + "ab\u001b[31m\u0007" + new string('x', 3000)));
        Assert.True(n.Body.Length <= OscSignals.MaxTextChars);
        Assert.DoesNotContain('\u001b', n.Body);
        Assert.DoesNotContain('\u0007', n.Body);
        Assert.Null(OscSignals.Parse("9;" + new string('y', 5000))); // beyond the payload cap: refused outright
    }

    // ── Through a live process ───────────────────────────────────────────────────────

    private sealed class FeedablePty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public FeedablePty() => ReaderStream = new Reader(this);
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                chunk!.CopyTo(b); return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private static (ActivityPublisher Pub, FeedablePty Pty, MemoryStream Sink, ManagedProcess Proc) Rig(string command = "bash")
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        // The fake's pid is 1, under which the REAL process table holds every process on the
        // machine — an agent the developer runs would be "found" under this shell and named on the
        // wire. Nothing runs under a fake.
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest("p1", client.Id);
        return (new ActivityPublisher(handler), pty, sink, proc);
    }

    private static List<JsonElement> Sent(MemoryStream sink, string method) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == method).ToList();

    /// <summary>
    /// Polls the publisher until <paramref name="method"/> has been sent <paramref name="count"/> times and,
    /// when given, the latest one satisfies <paramref name="last"/> (bounded).
    /// </summary>
    private static async Task<List<JsonElement>> PollUntil(ActivityPublisher pub, MemoryStream sink, string method, int count,
        Func<JsonElement, bool>? last = null)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            pub.Poll(DateTime.UtcNow);
            var s = Sent(sink, method);
            if (s.Count >= count && (last is null || last(s[^1]))) return s;
            await Task.Delay(10);
        }
        return Sent(sink, method);
    }

    private static string Osc(string payload) => $"\u001b]{payload}\u0007";

    [Fact]
    public async Task ANotificationEmittedByTheProgram_IsPushedToTheOwnerExactlyOnce()
    {
        var (pub, pty, sink, _) = Rig();
        pty.Feed(Osc("777;notify;Build;done in 12s"));

        var sent = Assert.Single(await PollUntil(pub, sink, "process.notify", 1));
        var p = sent.GetProperty("params");
        Assert.Equal("p1", p.GetProperty("processId").GetString());
        Assert.Equal("Build", p.GetProperty("title").GetString());
        Assert.Equal("done in 12s", p.GetProperty("body").GetString());

        for (var i = 0; i < 5; i++) { pub.Poll(DateTime.UtcNow); await Task.Delay(5); }
        Assert.Single(Sent(sink, "process.notify")); // news once, never replayed
    }

    /// <summary>
    /// A program's last words - "build finished", then exit - waited for the activity tick, which
    /// visits only live processes, so a notification raised within one tick of exiting was never sent.
    /// </summary>
    [Fact]
    public async Task ANotificationRaisedJustBeforeExit_IsDelivered_WithTheExit()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = "p-last", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "make", Name = "make",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        using var proc = new ManagedProcess(model, pty, onExited: null);
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest("p-last", client.Id);

        pty.Feed(Osc("777;notify;Build;finished"));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && proc.PendingNotificationCount == 0;) await Task.Delay(10);
        Assert.Equal(1, proc.PendingNotificationCount);

        handler.OnProcessExited("sm", "p-last", 0);

        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && Sent(sink, "process.exited").Count == 0;) await Task.Delay(10);
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && Sent(sink, "process.notify").Count == 0;) await Task.Delay(10);
        var note = Assert.Single(Sent(sink, "process.notify"));
        Assert.Equal("finished", note.GetProperty("params").GetProperty("body").GetString());
        Assert.Single(Sent(sink, "process.exited"));
    }

    [Fact]
    public async Task AFloodOfNotifications_IsBoundedNotRelayedOneForOne()
    {
        var (pub, pty, sink, proc) = Rig();
        pty.Feed(string.Concat(Enumerable.Range(0, 200).Select(i => Osc($"9;note {i}"))));

        // The bound is on what is QUEUED between two publisher ticks. Let the whole flood be parsed first,
        // or a tick landing mid-flood drains the queue and the rest refills it (16 under load, not 8).
        DateTime? last = null;
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until;)
        {
            await Task.Delay(50);
            var seen = proc.LastOutputAt;
            if (seen is not null && seen == last) break;
            last = seen;
        }

        await PollUntil(pub, sink, "process.notify", 1);
        for (var i = 0; i < 20; i++) { pub.Poll(DateTime.UtcNow); await Task.Delay(5); }
        var sent = Sent(sink, "process.notify");
        Assert.InRange(sent.Count, 1, ManagedProcess.MaxPendingNotifications);
        // The newest survive: a stale "note 0" must not outrank "note 199".
        Assert.Equal("note 199", sent[^1].GetProperty("params").GetProperty("body").GetString());
    }

    [Fact]
    public async Task StatusAndProgress_RideTheActivityPush_EvenForAPlainShell()
    {
        var (pub, pty, sink, _) = Rig("bash"); // no classifier rule: this is the program talking, not a guess
        pty.Feed(Osc("1337;BeagleStatus=compiling 3/10") + Osc("9;4;1;30"));

        // The two sequences are parsed one after the other on the read loop, and a tick can land
        // between them: a first push may carry the status alone, and the progress follows on the next
        // (a changed surface is pushed again). What is asserted is where the pushes settle.
        var sent = await PollUntil(pub, sink, "process.activity", 1,
            e => e.GetProperty("params").TryGetProperty("progress", out _));
        var p = sent[^1].GetProperty("params");
        Assert.Equal("compiling 3/10", p.GetProperty("status").GetString());
        Assert.Equal(30, p.GetProperty("progress").GetInt32());
        Assert.Equal("normal", p.GetProperty("progressState").GetString());
    }

    [Fact]
    public async Task AKittyNotificationInPieces_ReachesTheOwnerAsOne()
    {
        var (pub, pty, sink, _) = Rig();
        pty.Feed(Osc("99;i=build:d=0;Build done") + Osc("99;i=build:p=body;all 42 tests green"));

        var sent = Assert.Single(await PollUntil(pub, sink, "process.notify", 1));
        var p = sent.GetProperty("params");
        Assert.Equal("Build done", p.GetProperty("title").GetString());
        Assert.Equal("all 42 tests green", p.GetProperty("body").GetString());
    }

    /// <summary>
    /// SetUserVar is parsed by the daemon and kept per process, so it rides the activity push (and the
    /// process list) to every window — sanitized text, never something to act on.
    /// </summary>
    [Fact]
    public async Task UserVars_RideTheActivityPush_AndTheProcessKeepsThem()
    {
        var (pub, pty, sink, proc) = Rig("bash");
        pty.Feed(Osc("1337;SetUserVar=git_branch=" + B64("main")) + Osc("1337;SetUserVar=host=" + B64("box\u0007‮1")));

        var sent = await PollUntil(pub, sink, "process.activity", 1);
        var vars = sent[^1].GetProperty("params").GetProperty("userVars");
        Assert.Equal("main", vars.GetProperty("git_branch").GetString());
        Assert.Equal("box1", vars.GetProperty("host").GetString());
        Assert.Equal("main", proc.UserVars()!["git_branch"]);

        // An empty value unsets; the change is pushed again.
        pty.Feed(Osc("1337;SetUserVar=git_branch="));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && proc.UserVars()?.ContainsKey("git_branch") == true;) await Task.Delay(10);
        Assert.False(proc.UserVars()!.ContainsKey("git_branch"));
    }

    [Fact]
    public async Task ExplicitState_OverridesAnUnrecognisedProgram()
    {
        var (pub, pty, sink, _) = Rig("bash");
        pty.Feed(Osc("1337;BeagleState=needs-input;Allow edit to x.cs?"));

        // A tick can land before the read loop has parsed the sequence, so a first push may still say
        // "unknown"; the parsed state is pushed next. What is asserted is where the pushes settle.
        var sent = await PollUntil(pub, sink, "process.activity", 1,
            e => e.GetProperty("params").GetProperty("state").GetString() == "needs-input");
        var p = sent[^1].GetProperty("params");
        Assert.Equal("needs-input", p.GetProperty("state").GetString());
        Assert.Equal("Allow edit to x.cs?", p.GetProperty("evidence").GetString());
    }

    [Fact]
    public async Task APlainShellWithNothingToSay_ProducesNoTraffic()
    {
        var (pub, pty, sink, proc) = Rig("bash");
        pty.Feed("user@host:~$ ls\r\nfile.txt\r\n");
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && proc.LastOutputAt is null;) await Task.Delay(10);

        for (var i = 0; i < 5; i++) pub.Poll(DateTime.UtcNow + TimeSpan.FromSeconds(10));
        Assert.Empty(Sent(sink, "process.activity"));
        Assert.Empty(Sent(sink, "process.notify"));
    }

    [Fact]
    public async Task Preview_IsTheLastScreenLines_PlainText()
    {
        var (_, pty, _, proc) = Rig("tail");
        pty.Feed("one\r\ntwo\r\n\u001b[31mthree\u001b[0m\r\nfour\r\nfive\r\n");

        string? preview = null;
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && !(preview?.Contains("five") ?? false);)
        {
            preview = proc.Preview();
            await Task.Delay(10);
        }
        Assert.NotNull(preview);
        var lines = preview!.Split('\n');
        Assert.Equal(ManagedProcess.PreviewLines, lines.Length);
        Assert.Equal(["two", "three", "four", "five"], lines);
    }
}
