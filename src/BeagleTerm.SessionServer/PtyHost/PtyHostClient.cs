using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// A session server's connection to the PTY host (docs/design/live-upgrade.md §10). One pipe carries
/// every terminal: control requests are matched by <c>req</c>, output frames are routed to the
/// <see cref="HostPtyConnection"/> that currently holds their session. All writes go through one
/// queue drained by one task, so no caller ever blocks on the pipe and input keeps its order.
/// </summary>
internal sealed class PtyHostClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<uint, HostPtyConnection> _holders = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _reader;
    private Task? _writer;
    private long _nextReq;
    private int _closed;

    private PtyHostClient(NamedPipeClientStream pipe, string pipeName)
    {
        _pipe = pipe;
        PipeName = pipeName;
    }

    public string PipeName { get; }
    public int Protocol { get; private set; }
    public IReadOnlySet<string> Features { get; private set; } = new HashSet<string>();
    public int HostPid { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    /// <summary>Raised once when the pipe to the host is gone.</summary>
    public event Action<PtyHostClient>? Closed;

    public bool Has(string feature) => Features.Contains(feature);

    /// <summary>
    /// The connection is closed once its last terminal has been let go of or ended. For a program that ends when it has neither
    /// a terminal nor a session server (a holder of remote terminals): a connection nobody uses would keep it for ever.
    /// </summary>
    internal bool LeavesWithLast { get; set; }

    /// <summary>Terminals handed out and not let go of yet. One another client has taken still counts: a failed handover takes it back.</summary>
    private int _inUse;

    private HostPtyConnection HandOut(HostPtyConnection connection)
    {
        Interlocked.Increment(ref _inUse);
        return connection;
    }

    /// <summary>Called once for each terminal handed out, after the last thing that was sent for it.</summary>
    internal void GivenBack()
    {
        if (Interlocked.Decrement(ref _inUse) == 0 && LeavesWithLast && !IsClosed) _ = LeaveAsync();
    }

    /// <summary>
    /// From now on as <see cref="LeavesWithLast"/>, and at once when nothing is held. Also from a program that does not answer:
    /// it is asked again on a new connection, and this one would be left over.
    /// </summary>
    internal async Task LeaveWhenUnusedAsync()
    {
        LeavesWithLast = true;
        if (Volatile.Read(ref _inUse) != 0 || IsClosed) return;
        await TryLeaveAsync().ConfigureAwait(false);
        if (IsUnused) await DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// From now on as <see cref="LeavesWithLast"/>. When nothing is held it goes as soon as everything asked is answered: a program
    /// whose start was given up is ended when its number comes.
    /// </summary>
    internal void LeaveWhenAnswered()
    {
        LeavesWithLast = true;
        if (IsUnused) _ = LeaveAsync();
    }

    private bool IsUnused => Volatile.Read(ref _inUse) == 0 && !IsClosed;

    /// <summary>How long after a try to leave that came to nothing the next one is made, at first; doubled each time.</summary>
    private static readonly TimeSpan LeaveAgainAfter = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LeaveAgainAtMost = TimeSpan.FromMinutes(1);
    private int _leaving;

    /// <summary>
    /// Tries until the connection is closed or a terminal is in use again: given up, it would keep the holder, and the sign-in
    /// in its memory, for ever. Nor is it closed without an answer, which could lose the end of a terminal.
    /// tests/Statewalk/models/checked/remote-holder-connection.kdl
    /// </summary>
    private async Task LeaveAsync()
    {
        if (Interlocked.Exchange(ref _leaving, 1) == 1) return;
        for (var wait = LeaveAgainAfter; ; wait = wait * 2 < LeaveAgainAtMost ? wait * 2 : LeaveAgainAtMost)
        {
            await TryLeaveAsync().ConfigureAwait(false);
            if (!IsUnused) break;
            try { await Task.Delay(wait, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        Interlocked.Exchange(ref _leaving, 0);
        if (IsUnused) _ = LeaveAsync(); // the last one was given back between the look and the mark
    }

    /// <summary>One try: closes the connection when the holder has answered, and nothing is held or still being asked.</summary>
    private async Task TryLeaveAsync()
    {
        try
        {
            // Answered after everything sent before it: what is still queued when the pipe closes is lost, the end of a terminal too.
            await ListAsync(CancellationToken.None).ConfigureAwait(false);
            if (!NothingAsked()) return;
            // Once more: a program that started after its request was given up may have been read, and its end queued, behind the first.
            await ListAsync(CancellationToken.None).ConfigureAwait(false);
            if (NothingAsked()) await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!IsClosed) ServerLog.Log($"ptyhost: leaving {PipeName} failed: {ex.GetType().Name}");
        }

        bool NothingAsked() => IsUnused && _holders.IsEmpty && _pending.IsEmpty;
    }

    /// <summary>Whether this client holds <paramref name="session"/>, as far as it knows.</summary>
    public bool Holds(uint session) => _holders.ContainsKey(session);

    /// <summary>
    /// Connects and says hello. Null when no host answers within <paramref name="timeout"/>. Throws
    /// <see cref="PtyHostIncompatibleException"/> when one answers that speaks a protocol this build
    /// cannot drive — the caller then spawns terminals itself, as before the host existed.
    /// </summary>
    public static async Task<PtyHostClient?> ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(timeout);
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) throw;
            return null;
        }

        var client = new PtyHostClient(pipe, pipeName);
        try
        {
            client._writer = client.WriteLoopAsync();
            client._reader = client.ReadLoopAsync();
            var welcome = await client.RequestAsync(new JsonObject
            {
                ["op"] = "hello",
                ["client"] = "beagle-term-daemon",
                ["pid"] = Environment.ProcessId,
                ["minProtocol"] = PtyHostProtocol.MinVersion,
                ["maxProtocol"] = PtyHostProtocol.Version,
            }, TimeSpan.FromSeconds(10), ct, expectOp: "welcome").ConfigureAwait(false);
            client.Protocol = welcome["protocol"]?.GetValue<int>() ?? 0;
            client.Features = welcome["features"]?.AsArray().Select(f => f?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal) ?? [];
            client.HostPid = welcome["hostPid"]?.GetValue<int>() ?? 0;
            if (client.Protocol < PtyHostProtocol.MinVersion || client.Protocol > PtyHostProtocol.Version)
                throw new PtyHostIncompatibleException(client.Protocol);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Spawns a terminal in the host; it is attached to this client from its first byte.</summary>
    /// <param name="ownEnvironment">False for a terminal on another computer: this one's environment is not sent there.</param>
    public Task<HostPtyConnection> SpawnAsync(PtyOptions options, CancellationToken ct, bool ownEnvironment = true)
    {
        var request = new JsonObject
        {
            ["op"] = "spawn",
            ["name"] = options.Name,
            ["app"] = options.App,
            ["args"] = new JsonArray(options.CommandLine.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["verbatim"] = options.VerbatimCommandLine,
            ["cwd"] = options.Cwd,
            ["cols"] = options.Cols,
            ["rows"] = options.Rows,
            ["inheritEnv"] = false,
            ["env"] = EnvironmentFor(ownEnvironment && options.InheritEnvironment, options.Environment),
        };
        if (options is SizedPtyOptions sized) AddPixels(request, sized.XPixels, sized.YPixels);
        return SpawnCoreAsync(request, ct);
    }

    /// <summary>The terminal's size in pixels, for a host that sets it (<see cref="PtyHostProtocol.Features.PixelSize"/>).</summary>
    internal void AddPixels(JsonObject request, ushort xPixels, ushort yPixels)
    {
        if (!Has(PtyHostProtocol.Features.PixelSize)) return;
        request["xPixels"] = xPixels;
        request["yPixels"] = yPixels;
    }

    /// <summary>Asks a holder of remote terminals something the PTY host has no answer to (RemoteTerminalSource).</summary>
    internal Task<JsonObject> AskAsync(JsonObject request, TimeSpan within, CancellationToken ct) =>
        RequestAsync(request, within, ct, expectOp: request["op"]!.GetValue<string>());

    /// <summary>
    /// Spawns a child over stdio pipes in the host (<see cref="PtyHostProtocol.Features.Stdio"/>): a pipes process
    /// (<c>process.spawn {usePty: false}</c>, <c>/claude</c>) that then outlives this daemon as a terminal does. Only
    /// to a host that lists the feature — an older one would start a pseudoconsole for the same request.
    /// </summary>
    public Task<HostPtyConnection> SpawnStdioAsync(string app, IReadOnlyList<string> args, string? cwd,
        IDictionary<string, string>? environment, CancellationToken ct)
    {
        if (!Has(PtyHostProtocol.Features.Stdio)) throw new PtyHostRequestException("the PTY host does not run pipes processes");
        var request = new JsonObject
        {
            ["op"] = "spawn",
            ["stdio"] = true,
            ["app"] = app,
            ["args"] = new JsonArray(args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            ["cwd"] = string.IsNullOrEmpty(cwd) ? BeagleTerm.Utilities.LaunchDirectory.ForChildren() : cwd, // home: never the daemon's own (/)
            ["inheritEnv"] = false,
            ["env"] = EnvironmentFor(inherit: true, environment ?? new Dictionary<string, string>()),
        };
        return SpawnCoreAsync(request, ct);
    }

    /// <summary>
    /// The child gets THIS daemon's environment, as a direct spawn's does — never the host's, which is whatever
    /// environment the daemon that started the host had, possibly builds and days ago.
    /// </summary>
    private static JsonObject EnvironmentFor(bool inherit, IEnumerable<KeyValuePair<string, string>> overlay)
    {
        var merged = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (inherit)
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (e.Key is string k && e.Value is string v) merged[k] = v;
        foreach (var (k, v) in overlay) merged[k] = v;
        var env = new JsonObject();
        foreach (var (k, v) in merged) env[k] = v;
        return env;
    }

    /// <summary>How long a spawn is waited for. The host can still answer after it (<see cref="SpawnCoreAsync"/>).</summary>
    internal TimeSpan SpawnAnswerWithin { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// One request starts one program, or none. <see cref="PtyHostRequestException"/> (the host refused) and
    /// <see cref="PtyHostNotAskedException"/> (it was never asked: the connection was closed already, or the request does not
    /// fit in one message) say that nothing was started, and the caller may start it another way. Once asked, a host that does
    /// not answer in time or goes away may have started it, or be about to: that is <see cref="PtyHostSpawnUnsureException"/>, and never a reason to start it again. A session the host
    /// names after this client stopped waiting is ended, since nobody holds it.
    /// </summary>
    private async Task<HostPtyConnection> SpawnCoreAsync(JsonObject request, CancellationToken ct)
    {
        var req = Interlocked.Increment(ref _nextReq);
        const int waiting = 0, answered = 1, givenUp = 2;
        var state = waiting;
        HostPtyConnection? started = null;
        try
        {
            await RequestAsync(Acking(request), SpawnAnswerWithin, ct, expectOp: "spawned", req: req,
                onReply: r =>
                {
                    var session = r["session"]!.GetValue<uint>();
                    // The connection must be holding the session before the first output frame can arrive: the
                    // host attaches the spawner at offset 0 and may send output right behind its reply.
                    var connection = new HostPtyConnection(this, session, r["pid"]?.GetValue<int>() ?? 0, wanted: 0, start: 0);
                    _holders[session] = connection;
                    started = connection;
                    if (Interlocked.CompareExchange(ref state, answered, waiting) == waiting) return;
                    _holders.TryRemove(session, out _);
                    ServerLog.Log($"ptyhost: session {session} started after its request was given up; ending it");
                    EndSession(session);
                },
                giveUp: () => Interlocked.CompareExchange(ref state, givenUp, waiting) == waiting).ConfigureAwait(false);
            return HandOut(started!);
        }
        catch (Exception ex) when (ex is not PtyHostRequestException and not PtyHostNotAskedException)
        {
            // Answered as the wait ended: the session is this client's.
            if (Volatile.Read(ref state) == answered && started is { } held && !IsClosed)
            {
                if (!ct.IsCancellationRequested) return HandOut(held);
                _holders.TryRemove(held.Session, out _);
                EndSession(held.Session);
            }
            if (ex is OperationCanceledException) throw;
            throw new PtyHostSpawnUnsureException(ex);
        }
    }

    /// <summary>
    /// Has the host end a session nobody holds. A connection that is gone cannot say it: the session then stays in the host
    /// until a session server starts cold and its recovery ends it.
    /// </summary>
    private void EndSession(uint session)
    {
        try { SendControl(new JsonObject { ["op"] = "close", ["session"] = session }); }
        catch (IOException) { ServerLog.Log($"ptyhost: session {session} could not be ended: the connection is gone"); }
    }

    /// <summary>Says to a host that knows it that this client acknowledges the session's output (<see cref="HostPtyConnection.Stored"/>).</summary>
    private JsonObject Acking(JsonObject request)
    {
        if (Has(PtyHostProtocol.Features.Ack)) request["acks"] = true;
        return request;
    }

    /// <summary>
    /// Takes over a session that another client (or an earlier connection of this one) holds, resuming
    /// from <paramref name="from"/>: the next output byte the taker has not consumed.
    /// </summary>
    public async Task<HostPtyConnection> AttachAsync(uint session, long from, int pid, CancellationToken ct)
    {
        HostPtyConnection? created = null;
        await RequestAsync(Acking(new JsonObject { ["op"] = "attach", ["session"] = session, ["from"] = from }),
            TimeSpan.FromSeconds(30), ct, expectOp: "attached",
            onReply: r =>
            {
                var offset = r["offset"]?.GetValue<long>() ?? from;
                created = new HostPtyConnection(this, session, r["pid"]?.GetValue<int>() ?? pid, wanted: from, start: offset);
                if (_holders.TryGetValue(session, out var previous) && previous != created) previous.OnTaken();
                _holders[session] = created;
            }).ConfigureAwait(false);
        return HandOut(created!);
    }

    /// <summary>Re-attaches <paramref name="connection"/> itself from its consumed offset (a thaw after a failed handover).</summary>
    internal async Task ReattachAsync(HostPtyConnection connection, CancellationToken ct)
    {
        var reply = await RequestAsync(Acking(new JsonObject { ["op"] = "attach", ["session"] = connection.Session, ["from"] = connection.Consumed }),
            TimeSpan.FromSeconds(30), ct, expectOp: "attached",
            onReply: r =>
            {
                if (_holders.TryGetValue(connection.Session, out var previous) && previous != connection) previous.OnTaken();
                _holders[connection.Session] = connection;
                connection.OnReattached(r["offset"]?.GetValue<long>() ?? connection.Consumed);
            }).ConfigureAwait(false);
        _ = reply;
    }

    public async Task<IReadOnlyList<HostSessionInfo>> ListAsync(CancellationToken ct)
    {
        if (!Has(PtyHostProtocol.Features.List)) return [];
        var reply = await RequestAsync(new JsonObject { ["op"] = "list" }, TimeSpan.FromSeconds(10), ct, expectOp: "listed").ConfigureAwait(false);
        return reply["sessions"]?.AsArray().Select(s => new HostSessionInfo(
            s!["session"]!.GetValue<uint>(),
            s["pid"]?.GetValue<int>() ?? 0,
            s["attached"]?.GetValue<bool>() ?? false,
            s["exited"]?.GetValue<bool>() ?? false,
            s["noted"]?.GetValue<bool>() ?? false,
            s["waiting"]?.GetValue<bool>() ?? false)).ToList() ?? [];
    }

    /// <summary>
    /// What the last holder wrote beside <paramref name="session"/> (<see cref="NoteAsync"/>), and how far its output
    /// went. Null when the session is gone, carries none, or the host does not keep notes.
    /// </summary>
    public async Task<HostSessionNote?> ReadNoteAsync(uint session, CancellationToken ct)
    {
        if (!Has(PtyHostProtocol.Features.Note)) return null;
        var reply = await RequestAsync(new JsonObject { ["op"] = "list", ["notes"] = true, ["session"] = session },
            TimeSpan.FromSeconds(10), ct, expectOp: "listed").ConfigureAwait(false);
        if (reply["sessions"]?.AsArray().FirstOrDefault() is not { } s || s["note"]?.GetValue<string>() is not { Length: > 0 } note) return null;
        var sent = s["sent"]?.GetValue<long>() ?? 0;
        return new HostSessionNote(note, sent, s["acked"]?.GetValue<long>() ?? sent);
    }

    /// <summary>Leaves <paramref name="note"/> beside a session this client holds. False when the host did not keep it.</summary>
    public async Task<bool> NoteAsync(uint session, string note, CancellationToken ct)
    {
        if (!Has(PtyHostProtocol.Features.Note) || note.Length > PtyHostProtocol.MaxNoteChars) return false;
        var reply = await RequestAsync(new JsonObject { ["op"] = "note", ["session"] = session, ["note"] = note },
            TimeSpan.FromSeconds(10), ct, expectOp: "noted").ConfigureAwait(false);
        return reply["kept"]?.GetValue<bool>() == true;
    }

    internal void SendInput(uint session, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        // An input that ends with a full frame would be taken as unfinished: an empty one ends it, for a host that asks
        // (PtyHostProtocol.InputContinues).
        var ends = data.Length % PtyHostProtocol.MaxOutputChunk == 0 && Has(PtyHostProtocol.Features.Ack);
        while (data.Length > 0)
        {
            var n = Math.Min(PtyHostProtocol.MaxOutputChunk, data.Length);
            Enqueue(PtyHostFrames.Input(session, data[..n]));
            data = data[n..];
        }
        if (ends) Enqueue(PtyHostFrames.Input(session, []));
    }

    internal void SendControl(JsonObject message) => Enqueue(PtyHostFrames.Control(message));

    internal Task KillAsync(uint session, bool tree, TimeSpan? grace, CancellationToken ct)
    {
        var msg = new JsonObject { ["op"] = "kill", ["session"] = session, ["tree"] = tree && Has(PtyHostProtocol.Features.KillTree) };
        if (grace is { } g) msg["graceMs"] = (int)g.TotalMilliseconds;
        return RequestAsync(msg, TimeSpan.FromSeconds(30), ct, expectOp: "killed");
    }

    /// <summary>Stops routing <paramref name="session"/> to <paramref name="connection"/> (and tells the host, if it can be told).</summary>
    internal void Forget(uint session, HostPtyConnection connection, bool detach)
    {
        if (!_holders.TryRemove(new KeyValuePair<uint, HostPtyConnection>(session, connection))) return;
        if (detach && Has(PtyHostProtocol.Features.Detach)) SendControl(new JsonObject { ["op"] = "detach", ["session"] = session });
    }

    /// <summary>Undoes an attach this client stopped waiting for. The host ignores it when another client holds the session.</summary>
    internal void LetGo(uint session)
    {
        if (!Has(PtyHostProtocol.Features.Detach)) return;
        try { SendControl(new JsonObject { ["op"] = "detach", ["session"] = session }); }
        catch (IOException) { /* the connection is gone, and what it held with it */ }
    }

    internal void Enqueue(byte[] frame)
    {
        if (!_outbound.Writer.TryWrite(frame)) throw new PtyHostNotAskedException();
    }

    /// <param name="giveUp">
    /// Asked when the wait ends without an answer. True: a later answer still goes to <paramref name="onReply"/>.
    /// </param>
    private async Task<JsonObject> RequestAsync(JsonObject request, TimeSpan timeout, CancellationToken ct,
        string expectOp, long? req = null, Action<JsonObject>? onReply = null, Func<bool>? giveUp = null)
    {
        var id = req ?? Interlocked.Increment(ref _nextReq);
        request["req"] = id;
        ct.ThrowIfCancellationRequested();
        // Made before anything is registered: a request that cannot be sent was never made, and says so.
        byte[] frame;
        try { frame = PtyHostFrames.Control(request); }
        catch (ArgumentException ex) { throw new PtyHostNotAskedException($"the request to the PTY host cannot be sent: {ex.Message}"); }
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        // onReply runs on the reader, before the next frame is read: what it registers is in place for
        // the output that follows the reply on the wire.
        _pending[id] = onReply is null ? tcs : new ReplyWithHook(tcs, onReply);
        var awaitLate = false;
        try
        {
            Enqueue(frame);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            bounded.CancelAfter(timeout);
            var reply = await tcs.Task.WaitAsync(bounded.Token).ConfigureAwait(false);
            var op = reply["op"]?.GetValue<string>();
            if (op == "error") throw new PtyHostRequestException(reply["message"]?.GetValue<string>() ?? "the PTY host refused") { Reason = reply["reason"]?.GetValue<string>() };
            if (op != expectOp) throw new InvalidDataException($"the PTY host answered '{op}' to '{request["op"]}'");
            return reply;
        }
        catch (OperationCanceledException)
        {
            awaitLate = giveUp?.Invoke() == true && !IsClosed;
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException(IsClosed ? "the PTY host connection closed" : $"the PTY host did not answer '{request["op"]}'");
        }
        finally
        {
            if (!awaitLate) _pending.TryRemove(id, out _);
        }
    }

    /// <summary>A pending request whose reply also runs a hook on the reader thread.</summary>
    private sealed class ReplyWithHook(TaskCompletionSource<JsonObject> inner, Action<JsonObject> hook) : TaskCompletionSource<JsonObject>
    {
        public void Complete(JsonObject reply)
        {
            try { if (reply["op"]?.GetValue<string>() != "error") hook(reply); }
            catch (Exception ex) { ServerLog.Log($"ptyhost: reply hook failed: {ex.GetType().Name}"); }
            inner.TrySetResult(reply);
        }

        public void Fail(Exception ex) => inner.TrySetException(ex);
    }

    /// <summary>Test seam: nothing the host says is taken in while this is not completed, as when this server is busy.</summary>
    internal Task? ReadsHeldForTests { get; set; }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var frame = await PtyHostFrames.ReadAsync(_pipe, _stop.Token).ConfigureAwait(false);
                if (ReadsHeldForTests is { } held) await held.WaitAsync(_stop.Token).ConfigureAwait(false);
                if (frame is not { } f) break;
                if (f.Kind == PtyHostProtocol.KindOutput)
                {
                    var (session, offset, data) = f.Output();
                    if (_holders.TryGetValue(session, out var holder)) holder.Deliver(offset, data);
                    continue;
                }
                if (f.Kind != PtyHostProtocol.KindControl) continue;
                var msg = f.Control();
                if (msg["req"]?.GetValue<long>() is { } req && _pending.TryRemove(req, out var pending))
                {
                    if (pending is ReplyWithHook hooked) hooked.Complete(msg);
                    else pending.TrySetResult(msg);
                    continue;
                }
                var sessionId = msg["session"]?.GetValue<uint>();
                HostPtyConnection? target = sessionId is { } sid && _holders.TryGetValue(sid, out var h) ? h : null;
                switch (msg["op"]?.GetValue<string>())
                {
                    case "exited":
                        target?.OnExited(msg["exitCode"]?.GetValue<int>() ?? -1, msg["exitSignal"]?.GetValue<int>() ?? 0, known: true);
                        break;
                    case "taken":
                        if (target is not null && sessionId is { } taken)
                        {
                            _holders.TryRemove(new KeyValuePair<uint, HostPtyConnection>(taken, target));
                            target.OnTaken();
                        }
                        break;
                    case "stderr":
                        ServerLog.Log($"pipe-process pid={target?.Pid} stderr: {msg["line"]?.GetValue<string>()}");
                        break;
                    case "state":
                        if (msg["state"] is JsonObject state) target?.OnState(state);
                        break;
                    // "gap" says nothing the offset of the output after it does not (HostPtyConnection.Deliver).
                }
            }
        }
        catch (Exception ex)
        {
            // Whatever ended the read, the connection is over: Close() fails what is pending and tells every holder.
            if (!_stop.IsCancellationRequested) ServerLog.Log($"ptyhost: connection to {PipeName} ended: {ex.GetType().Name}: {ex.Message}");
        }
        Close();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var frame in _outbound.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await _pipe.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
                // Flushed when nothing else is queued. TryPeek, never Reader.Count: a single-reader channel
                // cannot count, and the NotSupportedException ended this loop after the first frame.
                if (!_outbound.Reader.TryPeek(out _)) await _pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Any failure ends the connection, never just this loop: a writer that died quietly left every
            // later request unanswered until its timeout.
            if (!_stop.IsCancellationRequested) ServerLog.Log($"ptyhost: write to {PipeName} failed: {ex.GetType().Name}");
        }
        Close();
    }

    /// <summary>
    /// The host is gone (or this client is closing): every terminal routed here ends with an unknown
    /// exit code, as a terminal whose PTY vanished would.
    /// </summary>
    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _outbound.Writer.TryComplete();
        foreach (var p in _pending.Values)
        {
            var lost = new IOException("the PTY host connection closed");
            if (p is ReplyWithHook hooked) hooked.Fail(lost);
            else p.TrySetException(lost);
        }
        foreach (var holder in _holders.Values) holder.OnHostLost();
        _holders.Clear();
        try { Closed?.Invoke(this); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        // Leaving detaches every session on the host's side, never ends one (the host's rule).
        _stop.Cancel();
        Close();
        try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
        if (_reader is { } r) try { await r.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        if (_writer is { } w) try { await w.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
    }
}

/// <param name="Waiting">Its program is held up: the host keeps all the output it can, and none of it was taken yet. An older host never says so.</param>
internal sealed record HostSessionInfo(uint Session, int Pid, bool Attached, bool Exited, bool Noted = false, bool Waiting = false);

/// <summary>A session's note, and the offset its output was sent up to to the client that wrote it.</summary>
/// <param name="SentTo">Up to where output was sent to the last holder.</param>
/// <param name="StoredTo">Up to where a holder has had it in its screen; <paramref name="SentTo"/> when it did not say.</param>
internal sealed record HostSessionNote(string Note, long SentTo, long StoredTo);

/// <summary>The host answered with a protocol this build cannot drive.</summary>
internal sealed class PtyHostIncompatibleException(int protocol)
    : Exception($"the PTY host speaks protocol {protocol}; this session server drives {PtyHostProtocol.MinVersion}..{PtyHostProtocol.Version}")
{
    public int Protocol { get; } = protocol;
}

/// <summary>The host refused a request. Its message is the host's own and is logged, never sent to a client, unless it came with a reason.</summary>
internal sealed class PtyHostRequestException(string message) : Exception(message)
{
    /// <summary>Set when the message is composed for the user (<see cref="BeagleTerm.PtyHost.IRefusalForUser"/>).</summary>
    public string? Reason { get; init; }
}

/// <summary>The request was never sent (the connection was closed already, or it is too large to send): the host never heard of it.</summary>
internal sealed class PtyHostNotAskedException(string message = "the PTY host connection is closed") : IOException(message);

/// <summary>
/// The host was asked to start a program and did not say whether it did. The program may run, so it is never started a second
/// time for the same request. The message is fixed text and may be shown.
/// </summary>
internal sealed class PtyHostSpawnUnsureException(Exception inner) : Exception(
    "BeagleTerm can't tell whether this program was started: the process that runs terminals did not answer. Check that it isn't running already before you start it again.",
    inner)
{
    public const string Reason = "start-unsure";
}
