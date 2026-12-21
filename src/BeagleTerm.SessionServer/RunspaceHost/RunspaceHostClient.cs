using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeagleTerm.PtyHost.Protocol;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>A host answered with a protocol this build cannot drive (docs/design/live-upgrade.md §11.3).</summary>
internal sealed class RunspaceHostIncompatibleException(string message) : Exception(message);

/// <summary>The runspace host is gone (its pipe closed, or it stopped answering): the session's runspace with it.</summary>
internal sealed class RunspaceHostLostException(string message) : Exception(message);

/// <summary>A call the host answered with an error; <see cref="Code"/> is one of <see cref="RunspaceHostProtocol.Errors"/>.</summary>
internal sealed class RunspaceHostCallException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One event of the execution stream, as read.</summary>
internal readonly record struct RunspaceHostEvent(long Seq, string? ExecutionId, string Kind, JsonElement Data);

/// <summary>
/// One connection from a daemon to a runspace host. Calls are matched to replies by id; the execution
/// stream is handed, in order, to <see cref="OnEvent"/> on the reader's thread. All writes go through
/// one queue drained by one task. The PTY host client's shape (<see cref="PtyHost.PtyHostClient"/>).
///
/// <para><see cref="NextSeq"/> is the first event this connection has NOT handed on: what the next
/// connection resumes from. <see cref="Freeze"/> stops handing events on without advancing it, which is
/// a live upgrade's freeze (§11.6): whatever arrives afterwards is replayed to whoever resumes.</para>
/// </summary>
internal sealed class RunspaceHostClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly ConcurrentDictionary<long, MemoryStream> _parts = new(); // replies arriving in parts, by call id
    private readonly CancellationTokenSource _stop = new();
    private TaskCompletionSource<JsonObject>? _welcome;
    private Task? _reader;
    private Task? _writer;
    private long _nextId;
    private long _nextSeq;
    private int _closed;
    private volatile bool _frozen;

    private RunspaceHostClient(NamedPipeClientStream pipe, string pipeName)
    {
        _pipe = pipe;
        PipeName = pipeName;
    }

    public string PipeName { get; }
    public int Protocol { get; private set; }
    public IReadOnlySet<string> Features { get; private set; } = new HashSet<string>();
    public int HostPid { get; private set; }
    public string SessionId { get; private set; } = "";
    public RunspaceHostInfo Info { get; private set; } = new();
    public RunningExecution? RunningAtWelcome { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    /// <summary>True once the host said another client took the session.</summary>
    public bool WasTaken { get; private set; }

    /// <summary>The first event not yet handed on: where a successor resumes.</summary>
    public long NextSeq => Interlocked.Read(ref _nextSeq);

    /// <summary>Events, in order, on the reader's thread. Must not block.</summary>
    /// <remarks>
    /// Events that arrive before it is set — a resume's replay follows <c>welcome</c> at once, before
    /// <see cref="ConnectAsync"/> has even returned — are held and handed to it, in order, when it is.
    /// Handed on under a lock, so a handler must not block.
    /// </remarks>
    public Action<RunspaceHostEvent>? OnEvent
    {
        get { lock (_eventLock) return _onEvent; }
        set
        {
            lock (_eventLock)
            {
                _onEvent = value;
                if (value is null) return;
                foreach (var e in _unhanded) Hand(value, e);
                _unhanded.Clear();
            }
        }
    }

    /// <summary>Events held for want of a handler: at most this many (the host's ring bounds a replay well below it).</summary>
    internal const int MaxUnhandedEvents = 200_000;

    private readonly object _eventLock = new();
    private readonly List<RunspaceHostEvent> _unhanded = [];
    private Action<RunspaceHostEvent>? _onEvent;
    private long _helloFrom;

    private static void Hand(Action<RunspaceHostEvent> handler, RunspaceHostEvent e)
    {
        try { handler(e); }
        catch (Exception ex) { ServerLog.Log($"ps-host client: an event handler threw: {ex.GetType().Name}: {ex.Message}", "ps-host"); }
    }

    /// <summary>Events [from, to) aged out of the host's ring before this connection read them.</summary>
    public Action<long, long>? OnGap { get; set; }

    /// <summary>
    /// Called once when the connection ends (<see cref="WasTaken"/> says whether another client took
    /// the host). One owner, so a property, as <see cref="OnEvent"/> is: set to null to stop hearing it.
    /// </summary>
    public Action<RunspaceHostClient>? OnClosed { get; set; }

    public bool Has(string feature) => Features.Contains(feature);

    /// <summary>Stops handing events on; <see cref="NextSeq"/> no longer moves (an upgrade's freeze).</summary>
    public void Freeze() => _frozen = true;

    /// <summary>
    /// Connects and says hello, resuming the stream at <paramref name="from"/> (0: from now). Null when
    /// nothing answers within <paramref name="connectTimeout"/>. The welcome can take as long as the
    /// host's runspace takes to build, so it has its own, longer, bound. <paramref name="accepts"/> is what
    /// this daemon says it can take (<see cref="RunspaceHostProtocol.Accepts"/>, all of it by default; a test
    /// passes less to be an older daemon).
    /// </summary>
    public static async Task<RunspaceHostClient?> ConnectAsync(string pipeName, long from, TimeSpan connectTimeout,
        TimeSpan welcomeTimeout, CancellationToken ct, IReadOnlyList<string>? accepts = null)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(connectTimeout);
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) throw;
            return null;
        }

        var client = new RunspaceHostClient(pipe, pipeName);
        try
        {
            client._welcome = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            client._helloFrom = from;
            client._writer = client.WriteLoopAsync();
            client._reader = client.ReadLoopAsync();
            client.Send(new JsonObject
            {
                ["op"] = RunspaceHostProtocol.Ops.Hello,
                ["client"] = "beagle-term-daemon",
                ["pid"] = Environment.ProcessId,
                ["minProtocol"] = RunspaceHostProtocol.MinVersion,
                ["maxProtocol"] = RunspaceHostProtocol.Version,
                ["from"] = from > 0 ? from : null,
                ["accepts"] = new JsonArray((accepts ?? RunspaceHostProtocol.Accepts.All).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
            });
            JsonObject welcome;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(welcomeTimeout);
                try { welcome = await client._welcome.Task.WaitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("the runspace host did not say welcome");
                }
            }
            if (welcome["error"]?.GetValue<string>() is { } error) throw new IOException($"the runspace host failed: {error}");
            client.Protocol = welcome["protocol"]?.GetValue<int>() ?? 0;
            if (client.Protocol < RunspaceHostProtocol.MinVersion || client.Protocol > RunspaceHostProtocol.Version)
                throw new RunspaceHostIncompatibleException(
                    $"the runspace host speaks protocol {client.Protocol}; this build drives {RunspaceHostProtocol.MinVersion}-{RunspaceHostProtocol.Version}");
            client.Features = welcome["features"]?.AsArray().Select(f => f?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal) ?? [];
            client.HostPid = welcome["pid"]?.GetValue<int>() ?? 0;
            client.SessionId = welcome["sessionId"]?.GetValue<string>() ?? "";
            client.Info = RunspaceHostProtocol.FromNode<RunspaceHostInfo>(welcome["info"]) ?? new RunspaceHostInfo();
            client.RunningAtWelcome = RunspaceHostProtocol.FromNode<RunningExecution>(welcome["running"]);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// One call. Throws <see cref="RunspaceHostCallException"/> for an error reply,
    /// <see cref="RunspaceHostLostException"/> when the host goes or misses <paramref name="timeout"/>,
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> fires (and tells the host to
    /// cancel the call's token, which only the reads that take one honour).
    /// </summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? args, TimeSpan timeout, CancellationToken ct)
    {
        if (IsClosed) throw new RunspaceHostLostException("the runspace host is gone");
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            Send(new JsonObject { ["op"] = RunspaceHostProtocol.Ops.Call, ["id"] = id, ["method"] = method, ["args"] = args ?? new JsonObject() });
            JsonObject reply;
            using var cancel = ct.Register(() => Send(new JsonObject { ["op"] = RunspaceHostProtocol.Ops.Cancel, ["id"] = id }));
            try
            {
                reply = timeout == Timeout.InfiniteTimeSpan
                    ? await tcs.Task.WaitAsync(ct).ConfigureAwait(false)
                    : await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new RunspaceHostLostException($"the runspace host did not answer {method} within {timeout.TotalSeconds:0.#}s");
            }
            if (reply["error"] is JsonObject error)
                throw new RunspaceHostCallException(error["code"]?.GetValue<string>() ?? RunspaceHostProtocol.Errors.Internal,
                    error["message"]?.GetValue<string>() ?? "the runspace host failed");
            return reply["result"];
        }
        finally
        {
            _pending.TryRemove(id, out _);
            if (_parts.TryRemove(id, out var parts)) parts.Dispose();
        }
    }

    private void Send(JsonObject message)
    {
        if (IsClosed) return;
        _outbound.Writer.TryWrite(RunspaceFrames.Control(message));
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (await _outbound.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                while (_outbound.Reader.TryRead(out var frame))
                    await _pipe.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
                await _pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { Close(); }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var frame = await PtyHostFrames.ReadAsync(_pipe, _stop.Token).ConfigureAwait(false);
                if (frame is null) break;
                if (frame.Value.Kind != PtyHostProtocol.KindControl) continue;
                try { Dispatch(frame.Value.Payload); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException) { }
        finally { Close(); }
    }

    private void Dispatch(byte[] payload)
    {
        // Events are most of the traffic (a row each): read them off one parse, without a node tree.
        using (var doc = JsonDocument.Parse(payload))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("op", out var op) && op.ValueEquals(RunspaceHostProtocol.Ops.Event))
            {
                if (_frozen) return;
                var seq = root.TryGetProperty("seq", out var s) ? s.GetInt64() : 0;
                if (seq < Interlocked.Read(ref _nextSeq)) return; // already handed on: never applied twice
                var data = root.TryGetProperty("data", out var d) ? d.Clone() : default;
                var executionId = root.TryGetProperty("executionId", out var e) ? e.GetString() : null;
                var kind = root.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
                var ev = new RunspaceHostEvent(seq, executionId, kind, data);
                lock (_eventLock)
                {
                    Interlocked.Exchange(ref _nextSeq, seq + 1);
                    if (_onEvent is { } handler) Hand(handler, ev);
                    else if (_unhanded.Count < MaxUnhandedEvents) _unhanded.Add(ev);
                    else ServerLog.Log("ps-host client: an event was dropped with no handler attached", "ps-host");
                }
                return;
            }
        }
        var message = JsonNode.Parse(payload)?.AsObject();
        if (message is null) return;
        switch (message["op"]?.GetValue<string>())
        {
            case RunspaceHostProtocol.Ops.Welcome:
                // Where this connection's stream starts, set here on the reader's thread so it is in
                // place before the first event after welcome is read.
                var helloFrom = Interlocked.Read(ref _helloFrom);
                Interlocked.Exchange(ref _nextSeq, helloFrom > 0 ? helloFrom : message["nextSeq"]?.GetValue<long>() ?? 1);
                _welcome?.TrySetResult(message);
                break;
            case RunspaceHostProtocol.Ops.Reply:
                if (message["id"]?.GetValue<long>() is { } id && _pending.TryRemove(id, out var tcs)) tcs.TrySetResult(message);
                break;
            case RunspaceHostProtocol.Ops.ReplyPart:
                if (message["id"]?.GetValue<long>() is { } partId) OnReplyPart(partId, message);
                break;
            case RunspaceHostProtocol.Ops.Gap:
                if (_frozen) break;
                var from = message["from"]?.GetValue<long>() ?? 0;
                var to = message["to"]?.GetValue<long>() ?? 0;
                if (to > Interlocked.Read(ref _nextSeq)) Interlocked.Exchange(ref _nextSeq, to);
                try { OnGap?.Invoke(from, to); } catch { }
                break;
            case RunspaceHostProtocol.Ops.Taken:
                WasTaken = true;
                Close();
                break;
        }
    }

    /// <summary>
    /// One slice of a reply over a frame (<see cref="RunspaceHostProtocol.Ops.ReplyPart"/>), in order; the last
    /// one completes the call as a whole reply would. Bounded by <see cref="RunspaceHostProtocol.MaxReplyBytes"/>,
    /// past which the call fails as <see cref="RunspaceHostProtocol.Errors.TooLarge"/>. Parts for a call nobody
    /// waits for any more (timed out, cancelled) are dropped.
    /// </summary>
    private void OnReplyPart(long id, JsonObject message)
    {
        if (!_pending.ContainsKey(id)) return;
        var bytes = Convert.FromBase64String(message["data"]?.GetValue<string>() ?? "");
        var buffer = _parts.GetOrAdd(id, _ => new MemoryStream());
        if (!_pending.ContainsKey(id))
        {
            // The call ended between the two looks; its finally may already have swept the parts.
            if (_parts.TryRemove(id, out var late)) late.Dispose();
            return;
        }
        if (buffer.Length + bytes.Length > RunspaceHostProtocol.MaxReplyBytes)
        {
            if (_parts.TryRemove(id, out var dropped)) dropped.Dispose();
            if (_pending.TryRemove(id, out var refused))
                refused.TrySetException(new RunspaceHostCallException(RunspaceHostProtocol.Errors.TooLarge, "the answer is too large to send"));
            return;
        }
        buffer.Write(bytes);
        if (message["last"]?.GetValue<bool>() != true) return;
        if (!_parts.TryRemove(id, out var whole)) return;
        using (whole)
        {
            var reply = JsonNode.Parse(new ReadOnlySpan<byte>(whole.GetBuffer(), 0, (int)whole.Length))?.AsObject();
            if (reply is not null && _pending.TryRemove(id, out var tcs)) tcs.TrySetResult(reply);
        }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _stop.Cancel();
        _welcome?.TrySetException(new RunspaceHostLostException("the runspace host closed the pipe"));
        foreach (var (_, tcs) in _pending) tcs.TrySetException(new RunspaceHostLostException("the runspace host is gone"));
        _pending.Clear();
        foreach (var (_, parts) in _parts) parts.Dispose();
        _parts.Clear();
        try { _pipe.Dispose(); } catch { }
        try { OnClosed?.Invoke(this); }
        catch (Exception ex) { ServerLog.Log($"ps-host client: a Closed handler threw: {ex.GetType().Name}", "ps-host"); }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        foreach (var task in new[] { _reader, _writer })
        {
            if (task is null) continue;
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _stop.Dispose();
    }
}
