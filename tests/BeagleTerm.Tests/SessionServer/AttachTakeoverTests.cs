using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The attach refusal and its one exception, for both PTY id-spaces.
///
/// <para>
/// A live, un-faulted holder refuses a different client so one GUI cannot silently steal
/// another's terminal. But after an SSH VPN drop the host's sshd keeps the forwarded socket open,
/// so the daemon-side client of the LOST bridge is never faulted — and the GUI's own reconnect,
/// re-attaching its own session from the replacement bridge, was refused too. The transport then
/// called FinalizeDisconnect and painted a running terminal as exited. <c>takeover</c> is that
/// exception: the owner reconnecting displaces the stale holder, which stops receiving output;
/// the session itself is untouched. A fresh attach without it keeps the refusal.
/// </para>
/// <para>
/// It is a STRING naming the holder to displace, not a flag. As a flag it was set unconditionally
/// by every production caller, so the refusal was dead on the restore path: two windows on the
/// shared default instance stole every PTY from each other on every reload, and the displaced side
/// was never told. Naming the holder makes a takeover INFORMED — the daemon displaces that id or
/// nobody — and the displaced client is sent <c>session.displaced</c> / <c>process.displaced</c>
/// so it does not read as a stalled shell.
/// </para>
/// </summary>
public class AttachTakeoverTests
{
    // ---- ManagedSession (session.*) --------------------------------------------------------

    [Fact]
    public void Session_RefusesADifferentLiveClient_WithoutTakeover()
    {
        var pty = new FakePty();
        var session = new ManagedSession("s-refuse", "t", "bash", "/work", pty);
        var (first, _) = NewClient();
        var (second, _) = NewClient();

        Assert.True(session.Attach(first, expectPaint: false));
        Assert.False(session.Attach(second, expectPaint: false), "a live holder is not displaced by default");
        Assert.Equal(first.Id, session.OwnerClientId);
    }

    [Fact]
    public void Session_TakeoverNamingTheHolderDisplacesIt()
    {
        var pty = new FakePty();
        var session = new ManagedSession("s-takeover", "t", "bash", "/work", pty);
        var (first, firstSink) = NewClient();
        var (second, _) = NewClient();

        Assert.True(session.Attach(first, expectPaint: false));
        Assert.True(session.Attach(second, expectPaint: false, takeover: first.Id));
        Assert.Equal(second.Id, session.OwnerClientId);

        // The displaced side is TOLD. Without this it just stops receiving output, which is
        // indistinguishable from a stalled shell.
        var displaced = Notification(firstSink, "session.displaced");
        Assert.NotNull(displaced);
        Assert.Equal("s-takeover", displaced.Value.GetProperty("sessionId").GetString());
        Assert.Equal("takeover", displaced.Value.GetProperty("reason").GetString());
        Assert.Equal(second.Id, displaced.Value.GetProperty("byClientId").GetString());
    }

    /// <summary>
    /// The whole point of naming the holder: a caller that names someone else — a second window
    /// whose own bridge id has nothing to do with this session — is refused exactly like a caller
    /// that named nobody. A bare boolean could not express this, which is why it was honoured
    /// unconditionally and every reload stole every PTY.
    /// </summary>
    [Fact]
    public void Session_TakeoverNamingTheWrongHolderIsRefused()
    {
        var pty = new FakePty();
        var session = new ManagedSession("s-wrong-name", "t", "bash", "/work", pty);
        var (first, _) = NewClient();
        var (second, _) = NewClient();

        Assert.True(session.Attach(first, expectPaint: false));
        Assert.False(session.Attach(second, expectPaint: false, takeover: "some-other-client-id"));
        Assert.Equal(first.Id, session.OwnerClientId);
        Assert.Equal(first.Id, session.AttachedClientId);
    }

    /// <summary>
    /// An older client that still sends <c>takeover: true</c> degrades to the refusal rather than
    /// to an InvalidParams: the parse treats a non-string as absent. Anything else would turn a
    /// version skew into a hard failure on a path whose safe answer already exists.
    /// </summary>
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void Parse_IgnoresANonStringTakeover(string takeoverJson)
    {
        Assert.Null(AttachTakeover.Parse(AttachRequest($"\"takeover\": {takeoverJson}")));
    }

    [Fact]
    public void Parse_ReadsTheNamedHolder()
    {
        Assert.Equal("abc123", AttachTakeover.Parse(AttachRequest("\"takeover\": \"abc123\"")));
        Assert.Null(AttachTakeover.Parse(AttachRequest("\"sessionId\": \"s\"")));
    }

    private static JsonRpcRequest AttachRequest(string paramsBody)
    {
        using var doc = JsonDocument.Parse($"{{ {paramsBody} }}");
        return new JsonRpcRequest(1, "session.attach", doc.RootElement.Clone());
    }

    [Fact]
    public async Task Session_AfterTakeover_TheOldHolderReceivesNoMoreOutput()
    {
        var pty = new FakePty();
        var session = new ManagedSession("s-output", "t", "bash", "/work", pty);
        var (first, firstSink) = NewClient();
        var (second, secondSink) = NewClient();

        Assert.True(session.Attach(first, expectPaint: false));
        session.StartReading();

        pty.Feed("before-takeover\n");
        await PollAsync(() => Decode(firstSink, "output").Any(s => s.Contains("before-takeover")));

        Assert.True(session.Attach(second, takeover: first.Id));
        await session.ReplayBufferedOutputAsync(); // the paint the attach RPC always follows with

        pty.Feed("after-takeover\n");
        await PollAsync(() => Decode(secondSink, "output").Any(s => s.Contains("after-takeover")));
        await Task.Delay(100);

        Assert.DoesNotContain(Decode(firstSink, "output"), s => s.Contains("after-takeover"));
        Assert.False(first.IsFaulted, "the displaced client is detached, not killed");
        Assert.True(session.IsRunning, "takeover never closes the session");

        pty.Complete();
    }

    // ---- ManagedProcess (process.*) --------------------------------------------------------

    [Fact]
    public async Task Process_RefusesADifferentLiveClient_WithoutTakeover()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-refuse"), pty, onExited: null);
        var (first, _) = NewClient();
        var (second, _) = NewClient();
        process.AttachAndStartReading(first);

        Assert.False(await process.AttachAsync(second, null, null),
            "Running with a live holder: refused, as before");
        Assert.True(await process.AttachAsync(first, null, null), "the holder itself may always re-attach");

        pty.Complete();
    }

    /// <summary>Same rule on the process id-space: a name that is not the holder is refused.</summary>
    [Fact]
    public async Task Process_TakeoverNamingTheWrongHolderIsRefused()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-wrong-name"), pty, onExited: null);
        var (first, _) = NewClient();
        var (second, _) = NewClient();
        process.AttachAndStartReading(first);

        Assert.False(await process.AttachAsync(second, null, null, takeover: "some-other-client-id"));
        Assert.Equal(first.Id, process.AttachedClientId);

        pty.Complete();
    }

    [Fact]
    public async Task Process_TakeoverDisplacesALiveHolder_AndItReceivesNoMoreOutput()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-takeover"), pty, onExited: null);
        var (first, firstSink) = NewClient();
        var (second, secondSink) = NewClient();
        process.AttachAndStartReading(first);

        pty.Feed("before-takeover\n");
        await PollAsync(() => Decode(firstSink, "process.output").Any(s => s.Contains("before-takeover")));

        Assert.True(await process.AttachAsync(second, null, null, takeover: first.Id));

        pty.Feed("after-takeover\n");
        await PollAsync(() => Decode(secondSink, "process.output").Any(s => s.Contains("after-takeover")));
        await Task.Delay(100);

        Assert.DoesNotContain(Decode(firstSink, "process.output"), s => s.Contains("after-takeover"));

        var displaced = Notification(firstSink, "process.displaced");
        Assert.NotNull(displaced);
        Assert.Equal("p-takeover", displaced.Value.GetProperty("processId").GetString());
        Assert.Equal("takeover", displaced.Value.GetProperty("reason").GetString());
        Assert.Equal(second.Id, displaced.Value.GetProperty("byClientId").GetString());
        Assert.False(first.IsFaulted, "the displaced client is detached, not killed");
        Assert.Equal(ProcessModelState.Running, process.Model.State);

        pty.Complete();
    }

    /// <summary>
    /// <c>Background()</c> keeps the holder, so a backgrounded process is still held. The refusal
    /// used to be gated on <c>Running</c>, which let a second client claim it without a takeover.
    /// </summary>
    [Fact]
    public async Task Process_BackgroundedHolderIsNotDisplacedWithoutTakeover()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-backgrounded"), pty, onExited: null);
        var (first, _) = NewClient();
        var (second, _) = NewClient();
        process.AttachAndStartReading(first);
        Assert.True(process.Background());

        Assert.False(await process.AttachAsync(second, null, null));
        Assert.Equal(first.Id, process.AttachedClientId);
        Assert.Equal(ProcessModelState.Backgrounded, process.Model.State);

        Assert.True(await process.AttachAsync(second, null, null, takeover: first.Id),
            "an informed takeover still works on a backgrounded process");
        Assert.Equal(second.Id, process.AttachedClientId);

        pty.Complete();
    }

    /// <summary>
    /// Mutations other than attach and kill went unchecked: a second GUI could detach, type into,
    /// resize or background a terminal another window holds, by id alone.
    /// </summary>
    [Theory]
    [InlineData("process.detach", "")]
    [InlineData("process.input", ", \"data\": \"x\"")]
    [InlineData("process.resize", ", \"cols\": 100, \"rows\": 30")]
    [InlineData("process.background", "")]
    public async Task Process_ForeignClientMutationIsRefused(string method, string extra)
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-foreign-" + method), pty, onExited: null);
        var (owner, _) = NewClient();
        var (foreign, foreignSink) = NewClient();
        process.AttachAndStartReading(owner);
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);

        await handler.HandleAsync(method, foreign,
            Request(method, $"\"processId\": \"{process.Model.Id}\"{extra}"), CancellationToken.None);

        Assert.Equal(owner.Id, process.AttachedClientId);
        Assert.Equal(ProcessModelState.Running, process.Model.State);
        Assert.Equal(0, ((MemoryStream)pty.WriterStream).Length);
        var reply = Encoding.UTF8.GetString(foreignSink.Snapshot());
        Assert.Contains(OwnershipGuard.RefusedMessage, reply);
        Assert.Contains(owner.Id, reply);

        pty.Complete();
    }

    [Fact]
    public async Task Process_HolderMayDetachItsOwnProcess()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-own-detach"), pty, onExited: null);
        var (owner, _) = NewClient();
        process.AttachAndStartReading(owner);
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);

        await handler.HandleAsync("process.detach", owner,
            Request("process.detach", $"\"processId\": \"{process.Model.Id}\""), CancellationToken.None);

        Assert.Null(process.AttachedClientId);
        Assert.Equal(ProcessModelState.Detached, process.Model.State);

        pty.Complete();
    }

    /// <summary>
    /// The <c>session.*</c> twin of <see cref="Process_ForeignClientMutationIsRefused"/>: only
    /// detach and close were checked, so a second window could type into, resize or rename a
    /// terminal another window holds.
    /// </summary>
    [Theory]
    [InlineData("session.detach", "")]
    [InlineData("session.input", ", \"data\": \"eA==\"")]
    [InlineData("session.resize", ", \"cols\": 100, \"rows\": 30")]
    [InlineData("session.rename", ", \"name\": \"stolen\"")]
    public async Task Session_ForeignClientMutationIsRefused(string method, string extra)
    {
        var pty = new FakePty();
        var session = new ManagedSession("s-foreign", "mine", "bash", "/work", pty);
        var (owner, _) = NewClient();
        var (foreign, foreignSink) = NewClient();
        Assert.True(session.Attach(owner, expectPaint: false));
        var handler = SessionHandlerWith(session);

        await handler.HandleAsync(method, foreign,
            Request(method, $"\"sessionId\": \"s-foreign\"{extra}"), CancellationToken.None);

        Assert.Equal(owner.Id, session.AttachedClientId);
        Assert.Equal("mine", session.Name);
        Assert.Equal(0, ((MemoryStream)pty.WriterStream).Length);
        var reply = Encoding.UTF8.GetString(foreignSink.Snapshot());
        Assert.Contains(OwnershipGuard.RefusedMessage, reply);
        Assert.Contains(owner.Id, reply);
    }

    /// <summary>The holder, and anyone when nobody holds it (the reattach contract), may act.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Session_HolderOrUnheldSessionAcceptsMutation(bool attached)
    {
        var session = new ManagedSession("s-own", "mine", "bash", "/work", new FakePty());
        var (caller, sink) = NewClient();
        if (attached) Assert.True(session.Attach(caller, expectPaint: false));
        var handler = SessionHandlerWith(session);

        await handler.HandleAsync("session.rename", caller,
            Request("session.rename", "\"sessionId\": \"s-own\", \"name\": \"renamed\""), CancellationToken.None);

        Assert.Equal("renamed", session.Name);
        Assert.DoesNotContain(OwnershipGuard.RefusedMessage, Encoding.UTF8.GetString(sink.Snapshot()));
    }

    [Fact]
    public async Task Session_HolderMayDetachItsOwnSession()
    {
        var session = new ManagedSession("s-own-detach", "t", "bash", "/work", new FakePty());
        var (owner, _) = NewClient();
        Assert.True(session.Attach(owner, expectPaint: false));
        var handler = SessionHandlerWith(session);

        await handler.HandleAsync("session.detach", owner,
            Request("session.detach", "\"sessionId\": \"s-own-detach\""), CancellationToken.None);

        Assert.Null(session.AttachedClientId);
    }

    /// <summary>
    /// A spawn that fails for any reason but "not found" (a refused cwd, an exhausted pty pool, a
    /// ConPTY fault) used to escape the handler to the dispatcher's catch-all. Answered there, but
    /// not as a session.create failure: no reason, nothing the client could act on. It is now
    /// answered here, with fixed text (security rule 3 — the exception names host paths) and the
    /// request's id.
    /// </summary>
    [Fact]
    public async Task SessionCreate_SpawnFault_IsAnsweredWithAnAllowlistedErrorEchoingTheId()
    {
        const string secret = "/home/__SPAWN_SENTINEL__/.cache";
        // One that exists: a folder that is gone is refused before the spawn, with its own reason.
        var folder = JsonSerializer.Serialize(AppContext.BaseDirectory);
        var handler = SessionHandlerWith(new ManagedSession("s-x", "t", "bash", "/work", new FakePty()));
        handler.SpawnPtyAsync = (_, _) => throw new IOException($"pty pool exhausted at {secret}");
        var (client, sink) = NewClient();

        await handler.HandleAsync("session.create", client,
            Request("session.create", $"\"command\": \"bash\", \"cwd\": {folder}, \"cols\": 80, \"rows\": 24"), CancellationToken.None);

        var text = Encoding.UTF8.GetString(sink.Snapshot());
        Assert.DoesNotContain("__SPAWN_SENTINEL__", text);
        using var reply = JsonDocument.Parse(text.Trim().Split('\n').Last());
        Assert.Equal(1, reply.RootElement.GetProperty("id").GetInt32());
        var error = reply.RootElement.GetProperty("error");
        Assert.Equal(SessionRpcHandler.SpawnFailedMessage, error.GetProperty("message").GetString());
        Assert.Equal("spawn-failed", error.GetProperty("data").GetProperty("reason").GetString());
    }

    private static SessionRpcHandler SessionHandlerWith(ManagedSession session)
    {
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        sessions[session.Id] = session;
        var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
        return new SessionRpcHandler(sessions, new ConcurrentDictionary<string, ServerClient>(), managers,
            new PsRpcHandler(new SessionManagerRegistry(managers)));
    }

    private static JsonRpcRequest Request(string method, string paramsBody)
    {
        using var doc = JsonDocument.Parse($"{{ {paramsBody} }}");
        return new JsonRpcRequest(1, method, doc.RootElement.Clone());
    }

    /// <summary>
    /// <c>process.spawn</c> whose reply could not be delivered: the process must still be read
    /// (a process with no reader is a silent leak) but must NOT be bound to the client that never
    /// learned its id. Output buffers for whoever attaches next.
    /// </summary>
    [Fact]
    public async Task Process_StartReadingWithNoClient_BuffersForTheNextAttach()
    {
        var pty = new FakePty();
        var process = new ManagedProcess(Model("p-unattached"), pty, onExited: null);
        process.AttachAndStartReading(null);

        pty.Feed("while-unattached\n");
        await Task.Delay(150); // the read loop runs; nothing is attached to receive it

        var (client, sink) = NewClient();
        Assert.True(await process.AttachAsync(client, null, null), "a null holder is stale: attach succeeds");
        await PollAsync(() => Decode(sink, "process.output").Any(s => s.Contains("while-unattached")));

        pty.Complete();
    }

    // ---- fakes -------------------------------------------------------------------------------

    private static ProcessModel Model(string id) => new()
    {
        Id = id,
        SessionManagerId = "sm",
        Kind = ProcessKind.Pty,
        Command = "x",
        Name = "x",
        StartedAt = DateTime.UtcNow
    };

    private static (ServerClient Client, CaptureStream Sink) NewClient()
    {
        var sink = new CaptureStream();
        var client = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        return (client, sink);
    }

    /// <summary>
    /// The params of the first notification named <paramref name="method"/> written so far, or
    /// null. Unlike <see cref="Decode"/> this does not assume a base64 <c>data</c> member.
    /// </summary>
    private static JsonElement? Notification(CaptureStream sink, string method)
    {
        var text = Encoding.UTF8.GetString(sink.Snapshot());
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("method", out var m) || m.GetString() != method) continue;
            return doc.RootElement.GetProperty("params").Clone();
        }
        return null;
    }

    /// <summary>Decoded payloads of the notifications named <paramref name="method"/> written so far.</summary>
    private static List<string> Decode(CaptureStream sink, string method)
    {
        var text = Encoding.UTF8.GetString(sink.Snapshot());
        var result = new List<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("method", out var m) || m.GetString() != method) continue;
            var b64 = doc.RootElement.GetProperty("params").GetProperty("data").GetString()!;
            result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        }
        return result;
    }

    private static async Task PollAsync(Func<bool> cond)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed > TestTimeouts.Hang)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }

    /// <summary>A PTY whose output the test feeds by hand.</summary>
    private sealed class FakePty : IPtyConnection
    {
        private readonly QueueStream _reader = new();
        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067 // Never raised: these tests never exit the process.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Feed(string text) => _reader.Feed(Encoding.UTF8.GetBytes(text));
        public void Complete() => _reader.Complete();
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => _reader.Complete();
    }

    private sealed class QueueStream : Stream
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly SemaphoreSlim _available = new(0);
        private volatile bool _eof;

        public void Feed(byte[] data) { _pending.Enqueue(data); _available.Release(); }
        public void Complete() { _eof = true; _available.Release(); }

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
                if (_eof) { _available.Release(); return 0; }
            }
        }

        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    /// <summary>Thread-safe capture: the read loop writes on its own thread while the test polls.</summary>
    private sealed class CaptureStream : Stream
    {
        private readonly List<byte> _bytes = new();
        private readonly object _gate = new();
        public byte[] Snapshot() { lock (_gate) return _bytes.ToArray(); }
        private void Append(ReadOnlySpan<byte> data) { lock (_gate) _bytes.AddRange(data.ToArray()); }
        public override void Write(byte[] b, int o, int c) => Append(b.AsSpan(o, c));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { Append(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct)
        { Append(b.AsSpan(o, c)); return Task.CompletedTask; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }
}
