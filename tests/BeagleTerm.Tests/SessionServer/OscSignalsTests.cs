using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;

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
    public void Osc99_TitleIsTheDefault_AndBodyIsMarked()
    {
        var title = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("99;i=1:d=0;Build"));
        Assert.Equal("Build", title.Title);
        Assert.Equal("", title.Body);
        var body = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("99;i=1:p=body;all green"));
        Assert.Equal("", body.Title);
        Assert.Equal("all green", body.Body);
    }

    [Fact]
    public void Osc99_Base64PayloadIsDecoded_AndBadBase64OrOtherPartsAreIgnored()
    {
        var n = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("99;e=1;" + Convert.ToBase64String("héllo"u8.ToArray())));
        Assert.Equal("héllo", n.Title);
        Assert.Null(OscSignals.Parse("99;e=1;!!notbase64!!"));
        Assert.Null(OscSignals.Parse("99;p=icon;x"));
        Assert.Null(OscSignals.Parse("99;i=1;"));
    }

    [Fact]
    public void Osc99_StripsControlCharacters()
    {
        var n = Assert.IsType<OscSignals.Notify>(OscSignals.Parse("99;;a\u0007b\u001bc"));
        Assert.Equal("abc", n.Title);
    }

    [Theory]
    [InlineData("7501;state=blocked:app=claude", "needs-input", "claude needs your input")]
    [InlineData("7501;app=codex:state=working", "working", "codex")]
    [InlineData("7501;state=idle", "idle", null)]
    [InlineData("7501;state=done:app=pi", "idle", "pi")]
    public void Osc7501_IsAnAgentSelfReport(string payload, string state, string? evidence)
    {
        var s = Assert.IsType<OscSignals.State>(OscSignals.Parse(payload));
        Assert.Equal(state, s.Value);
        Assert.Equal(evidence, s.Evidence);
    }

    [Theory]
    [InlineData("7501;state=bogus")]
    [InlineData("7501;app=claude")]
    [InlineData("7501;")]
    public void Osc7501_UnknownOrMissingState_SaysNothing(string payload) =>
        Assert.Null(OscSignals.Parse(payload));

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
    [InlineData("9;9;\"C:\\Users\\me\\src\"")]        // ConEmu cwd report, sent on every prompt
    [InlineData("9;9;/home/me/src")]
    [InlineData("9;1;500")]                        // ConEmu sleep
    [InlineData("9;12")]                           // ConEmu prompt start
    [InlineData("0;window title")]                 // not ours
    [InlineData("")]
    [InlineData(null)]
    public void NotOurs_IsIgnored(string? payload) => Assert.Null(OscSignals.Parse(payload));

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
        var proc = new ManagedProcess(model, pty, onExited: null);
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest("p1", client.Id);
        return (new ActivityPublisher(handler), pty, sink, proc);
    }

    private static List<JsonElement> Sent(MemoryStream sink, string method) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == method).ToList();

    /// <summary>Polls the publisher until <paramref name="method"/> has been sent <paramref name="count"/> times (bounded).</summary>
    private static async Task<List<JsonElement>> PollUntil(ActivityPublisher pub, MemoryStream sink, string method, int count)
    {
        for (var i = 0; i < 300; i++)
        {
            pub.Poll(DateTime.UtcNow);
            var s = Sent(sink, method);
            if (s.Count >= count) return s;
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

    [Fact]
    public async Task AFloodOfNotifications_IsBoundedNotRelayedOneForOne()
    {
        var (pub, pty, sink, proc) = Rig();
        pty.Feed(string.Concat(Enumerable.Range(0, 200).Select(i => Osc($"9;note {i}"))));

        // The bound is on what is QUEUED between two publisher ticks. Let the whole flood be parsed first,
        // or a tick landing mid-flood drains the queue and the rest refills it (16 under load, not 8).
        DateTime? last = null;
        for (var i = 0; i < 200; i++)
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

        var sent = await PollUntil(pub, sink, "process.activity", 1);
        var p = sent[^1].GetProperty("params");
        Assert.Equal("compiling 3/10", p.GetProperty("status").GetString());
        Assert.Equal(30, p.GetProperty("progress").GetInt32());
        Assert.Equal("normal", p.GetProperty("progressState").GetString());
    }

    [Fact]
    public async Task ExplicitState_OverridesAnUnrecognisedProgram()
    {
        var (pub, pty, sink, _) = Rig("bash");
        pty.Feed(Osc("1337;BeagleState=needs-input;Allow edit to x.cs?"));

        var sent = await PollUntil(pub, sink, "process.activity", 1);
        var p = sent[^1].GetProperty("params");
        Assert.Equal("needs-input", p.GetProperty("state").GetString());
        Assert.Equal("Allow edit to x.cs?", p.GetProperty("evidence").GetString());
    }

    [Fact]
    public async Task APlainShellWithNothingToSay_ProducesNoTraffic()
    {
        var (pub, pty, sink, proc) = Rig("bash");
        pty.Feed("user@host:~$ ls\r\nfile.txt\r\n");
        for (var i = 0; i < 200 && proc.LastOutputAt is null; i++) await Task.Delay(10);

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
        for (var i = 0; i < 300 && !(preview?.Contains("five") ?? false); i++)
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
