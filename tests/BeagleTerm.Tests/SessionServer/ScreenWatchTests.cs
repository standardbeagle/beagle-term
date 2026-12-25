using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>process.watch</c> (docs/features/term-watch.md): a read-only subscription to a terminal's screen.
/// The hub is driven with synthetic frames and a hand-cranked tick, so what it sends is deterministic; the
/// handler tests run a real <see cref="ManagedProcess"/> over a scripted PTY.
/// </summary>
public class ScreenWatchTests
{
    // ---- the hub, on synthetic frames ------------------------------------------------------------------

    /// <summary>A terminal the test draws by hand, and the lines one watcher was sent.</summary>
    private sealed class Rig
    {
        public string[] Lines = ["$ ", "", "", ""];
        public int Cols = 20;
        public int CursorRow, CursorCol = 2;
        public bool Alt;
        public bool[]? Wrapped;
        public WatchInput? Input;
        public long Rev = 1;
        public string? State = "idle";
        public int Captures;
        public readonly ScreenWatchHub Hub;
        public readonly FakeTimeProvider Clock = new();

        public Rig() => Hub = new ScreenWatchHub("p1", _ => Capture(), () => State, Clock);

        private (WatchFrame, long)? Capture()
        {
            Interlocked.Increment(ref Captures);
            return (new WatchFrame(Cols, Lines.Length, (string[])Lines.Clone(), null, CursorRow, CursorCol, true, Alt,
                (bool[]?)Wrapped?.Clone(), Input), Rev);
        }

        public void Draw(int row, string text)
        {
            Lines[row] = text;
            Rev++;
        }

        public Sink Watch(Func<string, Task>? write = null, int capacity = ScreenWatcher.QueueCapacity)
        {
            var sink = new Sink();
            var w = new ScreenWatcher("w" + Guid.NewGuid().ToString("N")[..6], "c1", styles: false,
                write ?? sink.Write, Hub.MarkDirty, Clock, capacity);
            Assert.True(Hub.Add(w));
            return sink;
        }
    }

    private sealed class Sink
    {
        private readonly ConcurrentQueue<JsonElement> _events = new();

        public Task Write(string line)
        {
            _events.Enqueue(EventOf(line));
            return Task.CompletedTask;
        }

        public JsonElement[] Events => _events.ToArray();

        public async Task<JsonElement[]> WaitForAsync(int count)
        {
            var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (_events.Count < count && Environment.TickCount64 < deadline) await Task.Delay(5);
            Assert.True(_events.Count >= count, $"expected {count} lines, got {_events.Count}");
            return Events;
        }
    }

    private static JsonElement EventOf(string notification)
    {
        using var doc = JsonDocument.Parse(notification);
        Assert.Equal("process.watchEvent", doc.RootElement.GetProperty("method").GetString());
        return doc.RootElement.GetProperty("params").GetProperty("event").Clone();
    }

    private static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    private static int[] ChangedRows(JsonElement delta) =>
        delta.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("row").GetInt32()).ToArray();

    [Fact]
    public async Task AWatchStartsWithTheWholeScreen_ThenSendsOnlyWhatChanged()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        rig.Draw(2, "hello");
        rig.Hub.Tick();
        rig.CursorRow = 3; rig.CursorCol = 0; rig.Rev++;
        rig.Hub.Tick();
        rig.Alt = true; rig.Rev++;
        rig.Hub.Tick();

        var e = await sink.WaitForAsync(4);
        var snap = e[0];
        Assert.Equal("snapshot", Type(snap));
        Assert.Equal("start", snap.GetProperty("reason").GetString());
        Assert.Equal(1, snap.GetProperty("seq").GetInt64());
        Assert.Equal(20, snap.GetProperty("cols").GetInt32());
        Assert.Equal(4, snap.GetProperty("rows").GetInt32());
        Assert.Equal("$ ", snap.GetProperty("lines")[0].GetString());
        Assert.Equal("idle", snap.GetProperty("state").GetString());
        Assert.Equal(2, snap.GetProperty("cursor").GetProperty("col").GetInt32());

        Assert.Equal("delta", Type(e[1]));
        Assert.Equal(2, e[1].GetProperty("seq").GetInt64());
        Assert.Equal(new[] { 2 }, ChangedRows(e[1]));
        Assert.Equal("hello", e[1].GetProperty("changes")[0].GetProperty("text").GetString());
        Assert.False(e[1].TryGetProperty("cursor", out _), "an unmoved cursor is not resent");

        Assert.Equal("delta", Type(e[2]));
        Assert.Empty(ChangedRows(e[2]));
        Assert.Equal(3, e[2].GetProperty("cursor").GetProperty("row").GetInt32());
        Assert.False(e[2].TryGetProperty("alt", out _), "an unchanged buffer is not resent");

        Assert.True(e[3].GetProperty("alt").GetBoolean());
    }

    [Fact]
    public async Task EverythingInOneInterval_IsOneDelta_LatestTextPerRow()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        await sink.WaitForAsync(1);

        for (var i = 0; i < 20; i++)
        {
            rig.Draw(1, $"progress {i}");
            rig.Draw(3, $"tail {i}");
            rig.Hub.MarkDirty();
        }
        Assert.Equal(1, rig.Captures);
        rig.Clock.Advance(rig.Hub.Interval);

        var e = await sink.WaitForAsync(2);
        Assert.Equal(2, rig.Captures);
        var delta = Assert.Single(e, x => Type(x) == "delta");
        Assert.Equal(new[] { 1, 3 }, ChangedRows(delta));
        Assert.Equal("progress 19", delta.GetProperty("changes")[0].GetProperty("text").GetString());
        Assert.Equal("tail 19", delta.GetProperty("changes")[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AWatcherThatFallsBehind_IsSentASnapshotAfterTheGap_AndTheOthersAreNot()
    {
        var rig = new Rig();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Sink();
        var written = 0;
        rig.Watch(async line =>
        {
            if (Interlocked.Increment(ref written) == 1) await stuck.Task.WaitAsync(TestTimeouts.Hang);
            await slow.Write(line);
        }, capacity: 4);
        var fast = rig.Watch();

        // Far more frames than the slow watcher's queue holds. Each tick returns at once: nobody waits for it.
        for (var i = 0; i < 50; i++)
        {
            rig.Draw(i % 4, $"frame {i}");
            rig.Hub.Tick();
        }

        var f = await fast.WaitForAsync(50);
        Assert.Equal("snapshot", Type(f[0]));
        Assert.All(f.Skip(1), x => Assert.Equal("delta", Type(x)));
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), f.Select(x => x.GetProperty("seq").GetInt64()));

        stuck.SetResult();
        rig.Draw(0, "after");
        rig.Hub.Tick();
        // What the slow watcher can rebuild — its last snapshot plus the deltas after it — is the screen.
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (!Rebuild(slow.Events).SequenceEqual(rig.Lines) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            rig.Hub.Tick(); // a snapshot still pending finds room once the drain has written a line
        }
        Assert.Equal(rig.Lines, Rebuild(slow.Events));

        var s = slow.Events;
        var gaps = s.Where(x => Type(x) == "snapshot" && x.GetProperty("reason").GetString() == "gap").ToArray();
        Assert.NotEmpty(gaps);
        Assert.All(gaps, g => Assert.True(g.GetProperty("lost").GetInt64() > 0));
        var seqs = s.Select(x => x.GetProperty("seq").GetInt64()).ToArray();
        Assert.Equal(seqs.OrderBy(x => x), seqs);
        // The dropped lines' numbers are not reused: every gap snapshot comes after a jump.
        foreach (var gap in gaps)
        {
            var at = Array.IndexOf(s, gap);
            Assert.True(at == 0 || seqs[at] > seqs[at - 1] + 1, $"expected a jump before a gap snapshot: {string.Join(",", seqs)}");
        }
    }

    /// <summary>The screen a client rebuilds: the last snapshot, then every delta after it.</summary>
    private static string[] Rebuild(JsonElement[] events)
    {
        var last = Array.FindLastIndex(events, x => Type(x) == "snapshot");
        if (last < 0) return [];
        var lines = events[last].GetProperty("lines").EnumerateArray().Select(l => l.GetString()!).ToArray();
        foreach (var d in events.Skip(last + 1).Where(x => Type(x) == "delta"))
            foreach (var c in d.GetProperty("changes").EnumerateArray())
                lines[c.GetProperty("row").GetInt32()] = c.GetProperty("text").GetString()!;
        return lines;
    }

    [Fact]
    public async Task AStateChange_IsALine_AfterTheScreenThatShowedIt()
    {
        var rig = new Rig { State = "working" };
        var sink = rig.Watch();
        rig.Hub.Tick();
        rig.Draw(0, "$ done");
        rig.State = "idle";
        rig.Hub.Tick();
        rig.State = "needs-input";
        rig.Hub.Tick();

        var e = await sink.WaitForAsync(4);
        Assert.Equal(new[] { "snapshot", "delta", "state", "state" }, e.Select(Type));
        Assert.Equal("working", e[2].GetProperty("from").GetString());
        Assert.Equal("idle", e[2].GetProperty("state").GetString());
        Assert.Equal("idle", e[3].GetProperty("from").GetString());
        Assert.Equal("needs-input", e[3].GetProperty("state").GetString());
    }

    [Fact]
    public async Task AResize_IsASnapshot()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        rig.Cols = 40;
        rig.Lines = ["$ ", "", ""];
        rig.Rev++;
        rig.Hub.Tick();

        var e = await sink.WaitForAsync(2);
        Assert.Equal("snapshot", Type(e[1]));
        Assert.Equal("resize", e[1].GetProperty("reason").GetString());
        Assert.Equal(40, e[1].GetProperty("cols").GetInt32());
        Assert.Equal(3, e[1].GetProperty("rows").GetInt32());
    }

    [Fact]
    public async Task TheExit_FollowsTheFinalFrame_AndEndsTheStream()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        rig.Draw(1, "bye");
        rig.Hub.Exit(3);

        var e = await sink.WaitForAsync(3);
        Assert.Equal(new[] { "snapshot", "delta", "exit" }, e.Select(Type));
        Assert.Equal(3, e[2].GetProperty("exitCode").GetInt32());
        Assert.True(rig.Hub.Ended);
        Assert.Equal(0, rig.Hub.Count);

        rig.Draw(2, "too late");
        rig.Hub.Tick();
        Assert.False(rig.Hub.Add(new ScreenWatcher("late", "c1", false, sink.Write, rig.Hub.MarkDirty, rig.Clock)));
        Assert.Equal(3, sink.Events.Length);
    }

    [Fact]
    public void TheDiff_SeesTextAndStyleChangesSeparately()
    {
        PreviewRun[] Plain(string t) => [new PreviewRun(t, null, null, 0)];
        PreviewRun[] Bold(string t) => [new PreviewRun(t, null, null, 1)];
        var a = new WatchFrame(10, 3, ["a", "b", "c"], [Plain("a"), Plain("b"), Plain("c")], 0, 0, true, false);
        var b = new WatchFrame(10, 3, ["a", "B", "c"], [Plain("a"), Plain("B"), Bold("c")], 0, 0, true, false);

        var (text, style) = ScreenWatchDiff.ChangedRows(a, b);
        Assert.Equal(new[] { 1 }, text);
        Assert.Equal(new[] { 2 }, style);
    }

    [Fact]
    public async Task SoftWrappedRows_AreNamed_OnTheSnapshotAndOnEachChangedRow()
    {
        var rig = new Rig { Lines = ["$ echo aaaaaaaaaaaaaaaaaa", "aaaa", "", ""], Wrapped = [false, true, false, false] };
        var sink = rig.Watch();
        rig.Hub.Tick();
        // The row's text stays; it stops being a continuation (the program redrew it after a newline).
        rig.Wrapped = [false, false, false, false]; rig.Rev++;
        rig.Hub.Tick();
        // A new continuation appears below.
        rig.Lines[2] = "next"; rig.Lines[3] = "more"; rig.Wrapped = [false, false, false, true]; rig.Rev++;
        rig.Hub.Tick();

        var e = await sink.WaitForAsync(3);
        Assert.Equal(new[] { 1 }, e[0].GetProperty("wrapped").EnumerateArray().Select(x => x.GetInt32()).ToArray());

        Assert.Equal(new[] { 1 }, ChangedRows(e[1]));
        Assert.False(e[1].GetProperty("changes")[0].TryGetProperty("wrapped", out _), "a row that no longer continues says nothing");

        Assert.Equal(new[] { 2, 3 }, ChangedRows(e[2]));
        Assert.False(e[2].GetProperty("changes")[0].TryGetProperty("wrapped", out _));
        Assert.True(e[2].GetProperty("changes")[1].GetProperty("wrapped").GetBoolean());
    }

    [Fact]
    public async Task ASnapshotWithNoWrappedRow_OmitsTheField()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        var e = await sink.WaitForAsync(1);
        Assert.False(e[0].TryGetProperty("wrapped", out _));
    }

    [Fact]
    public void TheScreen_MarksTheRowsALongLineWrappedOnto()
    {
        var screen = new PtyScreen("wrap", 10, 4);
        screen.Feed(Encoding.UTF8.GetBytes("0123456789abcdefghijKLM\r\nshort"));
        var frame = screen.TryWatchFrame(styles: false)!;
        Assert.Equal("0123456789", frame.Lines[0]);
        Assert.Equal("abcdefghij", frame.Lines[1]);
        Assert.Equal("KLM", frame.Lines[2]);
        Assert.Equal(new[] { false, true, true, false }, Enumerable.Range(0, 4).Select(frame.IsWrapped).ToArray());
        Assert.Equal(new[] { 1, 2 }, frame.WrappedRows());
    }

    [Fact]
    public void TheScreen_ReportsTheInputModesAFullScreenClaudeCodeSets()
    {
        // Claude Code 2.1 with "tui": "fullscreen", as captured from its PTY: alt screen, mouse 1000/1002/1003, SGR.
        var screen = new PtyScreen("modes", 40, 6);
        Assert.Equal(WatchInput.Plain, screen.TryWatchFrame(styles: false)!.Input);

        screen.Feed(Encoding.ASCII.GetBytes("\x1b[?1049h\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1006h\x1b[?1h"));
        var frame = screen.TryWatchFrame(styles: false)!;
        Assert.True(frame.Alt);
        Assert.Equal(new WatchInput("any", "sgr", true), frame.Input);

        screen.Feed(Encoding.ASCII.GetBytes("\x1b[?1003l\x1b[?1002l\x1b[?1000l\x1b[?1006l\x1b[?1l"));
        Assert.Equal(new WatchInput("none", "default", false), screen.TryWatchFrame(styles: false)!.Input);
    }

    [Fact]
    public async Task InputModes_AreOnEverySnapshot_AndOnADeltaOnlyWhenTheyChanged()
    {
        var rig = new Rig();
        var sink = rig.Watch();
        rig.Hub.Tick();
        rig.Draw(1, "text");
        rig.Hub.Tick();
        rig.Input = new WatchInput("any", "sgr", false); rig.Rev++;
        rig.Hub.Tick();

        var e = await sink.WaitForAsync(3);
        var first = e[0].GetProperty("input");
        Assert.Equal("none", first.GetProperty("mouse").GetString());
        Assert.Equal("default", first.GetProperty("encoding").GetString());
        Assert.False(first.GetProperty("appCursor").GetBoolean());
        Assert.False(e[1].TryGetProperty("input", out _), "unchanged modes are not resent");
        Assert.Equal("delta", Type(e[2]));
        Assert.Empty(ChangedRows(e[2]));
        Assert.Equal("any", e[2].GetProperty("input").GetProperty("mouse").GetString());
        Assert.Equal("sgr", e[2].GetProperty("input").GetProperty("encoding").GetString());
    }

    [Fact]
    public void AnOsc8WebLink_TravelsOnItsRun_AndOtherSchemesDoNot()
    {
        var screen = new PtyScreen("links", 60, 3);
        screen.Feed(Encoding.UTF8.GetBytes(
            "go \u001b]8;;https://example.com/a?b=1\u001b\\sign in\u001b]8;;\u001b\\ now "
            + "\u001b]8;;file:///etc/passwd\u001b\\local\u001b]8;;\u001b\\ "
            + "\u001b]8;;javascript:alert(1)\u001b\\js\u001b]8;;\u001b\\"));
        var runs = screen.TryWatchFrame(styles: true)!.Runs![0];

        var link = Assert.Single(runs, r => r.Href is not null);
        Assert.Equal("sign in", link.Text);
        Assert.Equal("https://example.com/a?b=1", link.Href);
        Assert.Equal("go sign in now local js", string.Concat(runs.Select(r => r.Text)));

        var json = System.Text.Json.JsonSerializer.Serialize(runs);
        Assert.DoesNotContain("file:", json, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost:3000/x", true)]
    [InlineData("file:///etc/hosts", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,hi", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    public void OnlyWebAddresses_AreHandedOn(string uri, bool kept) =>
        Assert.Equal(kept ? uri : null, PtyScreen.WebHref(uri));

    // ---- the RPC, over a real process --------------------------------------------------------------------

    private sealed class Capture : Stream
    {
        private readonly StringBuilder _text = new();
        private readonly object _lock = new();

        public string[] Lines() { lock (_lock) return _text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries); }

        public override void Write(byte[] b, int o, int c) { lock (_lock) _text.Append(Encoding.UTF8.GetString(b, o, c)); }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) { Write(b, o, c); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default)
        {
            lock (_lock) _text.Append(Encoding.UTF8.GetString(m.Span));
            return ValueTask.CompletedTask;
        }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0; public override void SetLength(long v) { }
    }

    /// <summary>A transport that takes nothing until released: a client that has stopped reading.</summary>
    private sealed class Stalled : Stream
    {
        public readonly ManualResetEventSlim Released = new(false);
        public override void Write(byte[] b, int o, int c) => Released.Wait(TestTimeouts.Hang);
        public override async Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) =>
            await Task.Run(() => Released.Wait(TestTimeouts.Hang), CancellationToken.None);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default) =>
            await Task.Run(() => Released.Wait(TestTimeouts.Hang), CancellationToken.None);
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0; public override void SetLength(long v) { }
    }

    private sealed class ScriptedReader : Stream
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly SemaphoreSlim _available = new(0);

        public void Emit(string text)
        {
            _pending.Enqueue(Encoding.UTF8.GetBytes(text));
            _available.Release();
        }

        public bool Drained => _pending.IsEmpty;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                await _available.WaitAsync(ct);
                if (_pending.TryDequeue(out var chunk))
                {
                    var n = Math.Min(chunk.Length, buffer.Length);
                    chunk.AsMemory(0, n).CopyTo(buffer);
                    return n;
                }
            }
        }

        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
    }

    private sealed class ScriptedPty : IPtyConnection
    {
        private volatile bool _ended;
        public ScriptedReader Reader { get; } = new();
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => _ended;
        public void Dispose() => _ended = true;
    }

    private sealed class Daemon : IDisposable
    {
        public required ProcessRpcHandler Handler { get; init; }
        public required ConcurrentDictionary<string, ServerClient> Clients { get; init; }
        public required ScriptedPty Pty { get; init; }
        public required ManagedProcess Process { get; init; }

        public static Daemon Create(bool hasScreen = true)
        {
            var clients = new ConcurrentDictionary<string, ServerClient>();
            var handler = new ProcessRpcHandler(new(), clients) { WatchIntervalForTest = TimeSpan.FromMilliseconds(10) };
            var pty = new ScriptedPty();
            var model = new ProcessModel
            {
                Id = "p-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
                Command = "sh", Name = "sh", StartedAt = DateTime.UtcNow, Cols = 40, Rows = 6,
            };
            var proc = new ManagedProcess(model, pty, onExited: null, hasScreen: hasScreen);
            proc.AttachAndStartReading(null);
            handler.SeedProcessForTest(proc);
            return new Daemon { Handler = handler, Clients = clients, Pty = pty, Process = proc };
        }

        public (ServerClient Client, Func<string[]> Lines) Connect(Stream? transport = null)
        {
            var capture = new Capture();
            var client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(transport ?? capture, new UTF8Encoding(false)) { AutoFlush = true });
            Clients[client.Id] = client;
            return (client, capture.Lines);
        }

        public async Task CallAsync(ServerClient c, string method, object args)
        {
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
            await Handler.HandleAsync(method, c, request, CancellationToken.None);
        }

        public void Dispose() => Process.Dispose();
    }

    private static JsonElement[] WatchEvents(string[] lines) => lines
        .Select(l => JsonDocument.Parse(l).RootElement)
        .Where(r => r.TryGetProperty("method", out var m) && m.GetString() == "process.watchEvent")
        .Select(r => r.GetProperty("params").GetProperty("event").Clone())
        .ToArray();

    private static JsonElement Reply(string[] lines) =>
        JsonDocument.Parse(lines.First(l => !l.Contains("\"method\"", StringComparison.Ordinal))).RootElement.Clone();

    private static async Task<JsonElement[]> UntilAsync(Func<string[]> lines, Func<JsonElement[], bool> done)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            var e = WatchEvents(lines());
            if (done(e)) return e;
            await Task.Delay(10);
        }
        return WatchEvents(lines());
    }

    private static bool Shows(JsonElement e, string text) =>
        (Type(e) == "snapshot" && e.GetProperty("lines").EnumerateArray().Any(l => l.GetString()!.Contains(text, StringComparison.Ordinal)))
        || (Type(e) == "delta" && e.GetProperty("changes").EnumerateArray().Any(c => c.GetProperty("text").GetString()!.Contains(text, StringComparison.Ordinal)));

    [Fact]
    public async Task Watch_StreamsTheProcessesScreen_ThenItsExit()
    {
        using var d = Daemon.Create();
        var (client, lines) = d.Connect();
        await d.CallAsync(client, "process.watch", new { processId = d.Process.Id });

        var reply = Reply(lines());
        var watchId = reply.GetProperty("result").GetProperty("watchId").GetString();
        Assert.StartsWith("w-", watchId);

        d.Pty.Reader.Emit("hello from the program\r\n");
        var e = await UntilAsync(lines, ev => ev.Any(x => Shows(x, "hello from the program")));
        Assert.Equal("snapshot", Type(e[0]));
        Assert.Contains(e, x => Shows(x, "hello from the program"));

        d.Handler.OnProcessExited("sm", d.Process.Id, 7);
        e = await UntilAsync(lines, ev => ev.Any(x => Type(x) == "exit"));
        var exit = e[^1];
        Assert.Equal("exit", Type(exit));
        Assert.Equal(7, exit.GetProperty("exitCode").GetInt32());
        Assert.Null(d.Handler.WatchHubForTest(d.Process.Id));
    }

    [Fact]
    public async Task Watch_SaysWhenCtrlZStopsTheProgram_AndWhenItRunsAgain()
    {
        using var d = Daemon.Create();
        var stopped = false;
        d.Process.UnderJobParent = true;
        d.Process.StoppedProbe = _ => stopped;
        var (client, lines) = d.Connect();
        await d.CallAsync(client, "process.watch", new { processId = d.Process.Id });
        await UntilAsync(lines, ev => ev.Length > 0);

        stopped = true;
        Assert.True(d.Process.RefreshSuspended());
        var e = await UntilAsync(lines, ev => ev.Any(x => StateOf(x) == "suspended"));
        Assert.Contains(e, x => StateOf(x) == "suspended");

        stopped = false;
        Assert.True(d.Process.RefreshSuspended());
        e = await UntilAsync(lines, ev => ev.Length > 0 && Type(ev[^1]) == "state" && StateOf(ev[^1]) != "suspended");
        Assert.NotEqual("suspended", StateOf(e[^1]));

        static string? StateOf(JsonElement x) => x.TryGetProperty("state", out var s) ? s.GetString() : null;
    }

    [Fact]
    public async Task AStalledWatcher_NeitherStallsTheTerminal_NorKeepsItsBacklog()
    {
        using var d = Daemon.Create();
        var stalled = new Stalled();
        var (slow, _) = d.Connect(stalled);
        var (watcher, watcherLines) = d.Connect();
        // The slow watcher's reply itself is stuck in its transport: issue it without awaiting.
        var slowCall = d.CallAsync(slow, "process.watch", new { processId = d.Process.Id });
        await d.CallAsync(watcher, "process.watch", new { processId = d.Process.Id });

        for (var i = 0; i < 400; i++) d.Pty.Reader.Emit($"line {i:D3}\r\n");

        // The read loop consumed everything and the screen shows the end: nothing waited on the stalled client.
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while ((!d.Pty.Reader.Drained || d.Process.Preview()?.Contains("line 399", StringComparison.Ordinal) != true)
               && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.Contains("line 399", d.Process.Preview(), StringComparison.Ordinal);
        await UntilAsync(watcherLines, ev => ev.Any(x => Shows(x, "line 399")));

        stalled.Released.Set();
        await slowCall.WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(d.Handler.WatchHubForTest(d.Process.Id));
    }

    [Fact]
    public async Task Unwatch_AndADisconnect_EndTheWatch()
    {
        using var d = Daemon.Create();
        var (a, aLines) = d.Connect();
        var (b, _) = d.Connect();
        await d.CallAsync(a, "process.watch", new { processId = d.Process.Id });
        await d.CallAsync(b, "process.watch", new { processId = d.Process.Id });
        var watchId = Reply(aLines()).GetProperty("result").GetProperty("watchId").GetString();
        Assert.Equal(2, d.Handler.WatchHubForTest(d.Process.Id)!.Count);

        await d.CallAsync(b, "process.unwatch", new { watchId }); // not b's watch
        Assert.Equal(2, d.Handler.WatchHubForTest(d.Process.Id)!.Count);
        await d.CallAsync(a, "process.unwatch", new { watchId });
        Assert.Equal(1, d.Handler.WatchHubForTest(d.Process.Id)!.Count);

        d.Handler.CleanupClient(b.Id);
        Assert.Null(d.Handler.WatchHubForTest(d.Process.Id));
        Assert.Null(d.Process.WatchSignal);
    }

    [Fact]
    public async Task Watch_IsRefused_ForNoSuchTerminal_ForAPipe_AndForItself()
    {
        using var d = Daemon.Create();
        var (client, lines) = d.Connect();

        await d.CallAsync(client, "process.watch", new { processId = "ghost" });
        Assert.Equal("not-found", Reply(lines()).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var token = ProcessTokens.Issue(d.Process.Id);
        try
        {
            var (self, selfLines) = d.Connect();
            await d.CallAsync(self, "process.watch", new Dictionary<string, object>
            {
                ["processId"] = d.Process.Id, [ProcessTokens.Param] = token,
            });
            var error = Reply(selfLines()).GetProperty("error");
            Assert.Equal("self", error.GetProperty("data").GetProperty("reason").GetString());
            Assert.DoesNotContain(token, string.Join("\n", selfLines()), StringComparison.Ordinal);
            Assert.Null(d.Handler.WatchHubForTest(d.Process.Id));
        }
        finally
        {
            ProcessTokens.Revoke(d.Process.Id);
        }

        using var pipe = Daemon.Create(hasScreen: false);
        var (pc, pcLines) = pipe.Connect();
        await pipe.CallAsync(pc, "process.watch", new { processId = pipe.Process.Id });
        Assert.Equal("no-screen", Reply(pcLines()).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    /// <summary>
    /// A token a terminal prints never leaves the daemon through a watch or <c>process.preview</c>
    /// (<c>term read</c>, MCP <c>terminal_read</c>): not split across two reads (caught where the bytes
    /// enter), not split by a colour change (caught where the screen is read out).
    /// </summary>
    [Fact]
    public async Task AProcessToken_OnScreen_IsNeverSent_ByWatchOrPreview()
    {
        using var d = Daemon.Create();
        var token = ProcessTokens.Issue(d.Process.Id);
        try
        {
            var (client, lines) = d.Connect();
            await d.CallAsync(client, "process.watch", new { processId = d.Process.Id });

            d.Pty.Reader.Emit($"BEAGLE_PROCESS_TOKEN={token[..20]}");
            d.Pty.Reader.Emit($"{token[20..]}\r\n");
            d.Pty.Reader.Emit($"\u001b[1m{token[..10]}\u001b[0m{token[10..]} end\r\n");
            var e = await UntilAsync(lines, ev => ev.Any(x => Shows(x, " end")));
            // 40 columns: the line wraps inside the placeholder.
            Assert.Contains(e, x => Shows(x, "BEAGLE_PROCESS_TOKEN=[beagle-process"));
            Assert.DoesNotContain(token[..12], string.Join("\n", lines()), StringComparison.Ordinal);

            var (reader, readerLines) = d.Connect();
            await d.CallAsync(reader, "process.preview", new { processIds = new[] { d.Process.Id } });
            var preview = string.Join("\n", readerLines());
            Assert.Contains(ProcessTokens.Placeholder, preview, StringComparison.Ordinal);
            Assert.Contains(" end", preview, StringComparison.Ordinal);
            Assert.DoesNotContain(token[..12], preview, StringComparison.Ordinal);
            Assert.DoesNotContain(token[^12..], preview, StringComparison.Ordinal);
        }
        finally
        {
            ProcessTokens.Revoke(d.Process.Id);
        }
    }

    [Fact]
    public void ATick_WhoseScreenReadThrows_DoesNotEscapeTheTimer_AndTheNextOneRuns()
    {
        var clock = new FakeTimeProvider();
        var reads = 0;
        var hub = new ScreenWatchHub("p1", _ => { reads++; throw new InvalidOperationException("screen"); }, () => "idle", clock);
        Assert.True(hub.Add(new ScreenWatcher("w1", "c1", styles: false, _ => Task.CompletedTask, hub.MarkDirty, clock)));

        hub.MarkDirty();
        clock.Advance(ScreenWatchHub.DefaultInterval);
        var first = reads;
        hub.MarkDirty();
        clock.Advance(ScreenWatchHub.DefaultInterval);

        Assert.Equal(1, first);
        Assert.Equal(2, reads);
    }
}
