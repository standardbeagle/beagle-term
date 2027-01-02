using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Wraps a client connection to the session server socket.
/// Requires authentication before accepting commands (matching TerminalSocketClient pattern).
/// </summary>
internal sealed class ServerClient : IAsyncDisposable
{
    private readonly Socket? _socket;
    private readonly NetworkStream? _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    // Where UTF-8 frames (WriteUtf8Async) go: the socket's stream, or the test writer's own.
    private readonly Stream _rawOut;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>
    /// Safety cap on writes queued behind the one in progress. NOT the dead-peer detector — that
    /// is <see cref="SendTimeout"/> on the write itself, plus the byte budget below. Notifications
    /// are fire-and-forget single writes (one <c>sm.output</c> per line, a filetree flush of up to
    /// 256 events, a burst of agent deltas), so a legitimate burst behind one slow write runs to
    /// hundreds or thousands; at 64 this cap dropped healthy clients mid-burst. It exists only to
    /// bound the queued closures of responses, whose text is not counted until serialized.
    /// </summary>
    internal const int MaxPendingWrites = 32_768;

    /// <summary>
    /// Bytes of queued frames a client may hold before it is dropped, counted as what they
    /// retain: a queued string line is two bytes a char, a UTF-8 frame one a byte. It was 128M
    /// CHARS (~256 MB of strings per client) when every frame was a string; PTY output now waits
    /// as UTF-8 and each pump keeps at most one frame in flight, so 32 MB still clears any real
    /// burst while bounding what one stalled client can pin.
    /// </summary>
    internal const long MaxPendingWriteBytes = 32L * 1024 * 1024;

    /// <summary>Per-instance byte budget; <see cref="MaxPendingWriteBytes"/> unless a test narrows it.</summary>
    internal long PendingWriteByteBudget { get; init; } = MaxPendingWriteBytes;
    private int _pendingWrites;
    private long _pendingWriteBytes;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    // One send-timeout source per client, re-armed per write under _writeLock, instead of a new
    // CancellationTokenSource and timer for every frame. Replaced only once it has fired.
    private CancellationTokenSource? _sendTimeout;

    /// <summary>The clock the send timeout runs on. A test replaces it to stall a write past the timeout without waiting it out.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Ceiling on a single newline-delimited frame. Sized to clear the largest legitimate inbound
    /// request — a <c>file.write</c> at <c>FileRpcHandler.MaxFileBytes</c> (50 MB of UTF-8), whose
    /// JSON-escaped form is a little larger for ordinary text — while still bounding what an
    /// authenticated client can make the daemon accumulate. Content that escapes pathologically
    /// (a max-size file of control characters) is refused at this layer; that is the trade.
    /// </summary>
    internal const int MaxFrameChars = JsonRpcProtocol.MaxFrameChars;

    /// <summary>
    /// The longest frame this client is SENT: the reader on the other end stops at <see cref="MaxFrameChars"/> and drops
    /// the whole connection, so a longer reply is answered <see cref="JsonRpcProtocol.FrameTooLarge"/> for its request
    /// instead, and a longer notification is left out and logged. A test narrows it.
    /// </summary>
    internal int MaxSendChars { get; init; } = MaxFrameChars;

    // Manual line framing state for ReadLineAsync. Single-consumer: the per-client read loop is
    // the only caller, so no synchronization is needed.
    private readonly Memory<char> _readBuffer = new char[8192];
    // Bytes are read from the stream and decoded here, never through StreamReader.ReadAsync: that treats a read
    // that filled its byte buffer as "more is coming" and reads again, so a frame of exactly its buffer's size on
    // an open connection sat unread until the client gave up waiting for the answer. The char buffer holds every
    // char one byte read can decode to, plus what the decoder carried over from the read before.
    private readonly byte[] _readBytes = new byte[4096];
    private Decoder? _decoder;
    private int _readPos;
    private int _readLen;

    private int _authenticated; // 0 = no, 1 = yes (lock-free via Volatile)
    private int _disposed;
    private int _faulted; // 1 = transport is dead; stop writing and let the read loop unwind

    public string Id { get; }

    /// <summary>The place it holds (<see cref="ClientPlaces"/>). Null for one that came by no socket.</summary>
    internal ClientPlaces.Place? Place { get; set; }

    /// <summary>
    /// Whether the client has successfully authenticated.
    /// </summary>
    public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

    /// <summary>
    /// Whether the transport is dead (faulted or disposed). <see cref="WriteLineAsync"/> swallows
    /// send failures (it marks the client faulted and returns without throwing), so callers that
    /// need to know whether a write actually landed — e.g. detached-output replay, which must not
    /// consume a buffered chunk it failed to deliver — check this after the write.
    /// </summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) == 1 || Volatile.Read(ref _disposed) == 1;

    private int _disconnectCleanupStarted; // 1 = the server has begun releasing what this client held

    /// <summary>
    /// Whether the server has begun its disconnect cleanup for this client. Distinct from
    /// <see cref="IsFaulted"/>: a client whose socket simply reached EOF is not faulted until it
    /// is disposed at the END of cleanup, and a faulted client whose cleanup has not started will
    /// still have everything it holds released by it. This answers the one question a handler
    /// that outlived its connection has — "will cleanup still see what I register now?" — and
    /// the answer is no from the moment it is set.
    /// </summary>
    public bool DisconnectCleanupStarted => Volatile.Read(ref _disconnectCleanupStarted) == 1;

    // Interlocked, not Volatile.Write: the handler side writes its registration and then reads
    // this, cleanup writes this and then reads the registrations. That only excludes "each missed
    // the other" if the write is visible before the read that follows it — a full fence.
    internal void MarkDisconnectCleanupStarted() => Interlocked.Exchange(ref _disconnectCleanupStarted, 1);

    private int _readLoopEnded; // 1 = the server will read nothing more from this client

    /// <summary>
    /// Whether this client can still be the HOLDER of something — the one question every takeover
    /// check asks (agent attach, a PTY's claim, an <c>sm.exec</c> takeover). False from the moment
    /// its read loop ends, which is BEFORE the bounded handler drain and the disconnect cleanup
    /// that follow it, and long before the client leaves the registry at the end of that cleanup.
    ///
    /// <para>
    /// The checks used to read three different things, each wrong in its own window:
    /// <c>clients.ContainsKey</c> (agents) stayed true for the drain (up to 5s) plus an awaited
    /// Copilot cleanup (up to 10s), so a restore's attach was refused "another window holds this
    /// chat" and offered a takeover against a client that no longer existed; <c>!IsFaulted</c>
    /// (PTYs) misses a plain EOF, which does not fault anything until the final dispose; and
    /// <see cref="DisconnectCleanupStarted"/> comes after the drain. A client that will never send
    /// another request holds nothing a live one should be refused for.
    /// </para>
    /// </summary>
    public bool IsLiveHolder => Volatile.Read(ref _readLoopEnded) == 0 && !DisconnectCleanupStarted && !IsFaulted;

    /// <summary>The read loop has ended (EOF, fault, cancellation). See <see cref="IsLiveHolder"/>.</summary>
    internal void MarkReadLoopEnded()
    {
        Interlocked.Exchange(ref _readLoopEnded, 1);
        _turns?.End(); // it will not say any more what it received, and its terminals must be free for the next window
        _readLoopOver.TrySetResult();
    }

    private readonly TaskCompletionSource _readLoopOver = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done once the read loop has ended.</summary>
    internal Task ReadLoopOver => _readLoopOver.Task;

    /// <summary>How long a request waits for a holder's read loop to catch up; then the holder is judged as it stands.</summary>
    internal TimeSpan ClosedNoticeBound { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Before a request is refused for what <paramref name="holderId"/> holds: when that connection has something its read loop
    /// has not taken yet, its end or a last message before it, waits until it has. A window that is started again connects within
    /// milliseconds of the end of the last one, and was refused its own shell for a holder that had gone. Returns at once for a
    /// connection that is open and silent, for <paramref name="caller"/>'s own, for one that has left, and when
    /// <paramref name="request"/> names the holder to take over from: that is answered yes whether it is there or not.
    /// </summary>
    /// <exception cref="OperationCanceledException">The caller left while it waited: it must not come to hold anything.</exception>
    internal static Task SettleIfClosedAsync(
        System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>? clients, string? holderId,
        ServerClient caller, JsonRpcRequest request, CancellationToken ct)
    {
        CallerIdentity.Of(caller, request); // a terminal's program cannot take over from the user's window by naming it
        return holderId is not null && holderId != caller.Id && clients is not null && clients.TryGetValue(holderId, out var holder)
               && !(Names(request, holderId) && !OwnershipGuard.IsUserHeld(holderId, caller))
            ? holder.SettleIfClosedAsync(caller, ct)
            : Task.CompletedTask;
    }

    private static bool Names(JsonRpcRequest request, string holderId) =>
        AttachTakeover.Parse(request) == holderId || OwnershipGuard.ParseForce(request) == holderId;

    private async Task SettleIfClosedAsync(ServerClient caller, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // The socket only decides whether to wait: a message from a window that is there looks the same as the end of one that
        // is not. That the client is gone is said by the read loop alone (IsLiveHolder).
        while (IsLiveHolder && HasUnread() && waited.Elapsed < ClosedNoticeBound)
        {
            WaitsForItsEndForTest?.Invoke();
            await Task.WhenAny(_readLoopOver.Task, Task.Delay(50, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (caller.DisconnectCleanupStarted) throw new OperationCanceledException("the client left while it waited");
        }
    }

    /// <summary>The socket holds bytes, or its end, that the read loop has not taken.</summary>
    private bool HasUnread()
    {
        if (_socket is null) return false; // a test's streams
        try { return _socket.Poll(0, SelectMode.SelectRead); }
        catch (SocketException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>Test seam: runs after the last read and before <see cref="IsLiveHolder"/> says so.</summary>
    internal Func<Task>? BeforeReadLoopEndedForTest { get; set; }

    /// <summary>Test seam: a request waits for this client's end.</summary>
    internal Action? WaitsForItsEndForTest { get; set; }

    /// <summary>
    /// Whether <paramref name="clientId"/> names a registered client that is still a live holder.
    /// An id that is not registered at all is no holder either.
    /// </summary>
    internal static bool IsLiveHolderId(
        System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient> clients, string clientId)
        => clients.TryGetValue(clientId, out var c) && c.IsLiveHolder;

    /// <summary>
    /// Marks the client as authenticated.
    /// </summary>
    public void SetAuthenticated()
    {
        Volatile.Write(ref _authenticated, 1);
    }

    private int _window;        // 1 = declared itself a window (desktop.subscribe / surface.list {window:true})
    private int _remoteWindow;  // 1 = declared itself a REMOTE window ({window:true, remote:true}), sticky
    private int _processCaller; // 1 = has presented a terminal's process token (ProcessTokens)

    /// <summary>
    /// Whether this connection is a window — the user — and may act as one (<c>by:"user"</c>, a
    /// surface action, an answer to a consent request). A connection that has ever presented a
    /// terminal's token is a terminal's, never a window, whatever it declared. See AGENTS.md
    /// "Caller identity" for what this claim does and does not prove.
    /// </summary>
    public bool IsWindow => Volatile.Read(ref _window) == 1 && Volatile.Read(ref _processCaller) == 0;

    /// <summary>
    /// Where the window this connection declared is: <c>Local</c> for the
    /// desktop window on this computer, <c>Remote</c> for a window the user
    /// opened from another device through the web host (<c>BeagleTerm --serve</c>). Remote is sticky: a
    /// connection that said remote once is never a local window again, whatever it declares later.
    /// </summary>
    public WindowOrigin WindowOrigin => Volatile.Read(ref _remoteWindow) == 1 ? WindowOrigin.Remote : WindowOrigin.Local;

    /// <summary>
    /// Whether this connection is the user's LOCAL window: a window (<see cref="IsWindow"/>) that did not
    /// declare itself remote. A remote window is still the user — it hears activity, surfaces and notices,
    /// and may answer for the user where a phone may — but the acts that must happen in front of the
    /// computer ask this instead: approving a secret store, releasing another's lease as the user, being
    /// handed a <c>window.call</c> or a forwarded desktop edit, acting as another terminal.
    /// <c>WindowAuthorityInvariantTests</c> lists every site and fails on one it has not been told about.
    /// </summary>
    public bool IsLocalWindow => IsWindow && Volatile.Read(ref _remoteWindow) == 0;

    /// <summary>Declares this connection a window. False (and nothing changes) for a terminal's connection.</summary>
    internal bool TryDeclareWindow(WindowOrigin origin = WindowOrigin.Local)
    {
        if (Volatile.Read(ref _processCaller) == 1) return false;
        // Remote first, so there is no moment at which a remote declaration reads as a local window.
        if (origin == WindowOrigin.Remote) Interlocked.Exchange(ref _remoteWindow, 1);
        Interlocked.Exchange(ref _window, 1);
        return Volatile.Read(ref _processCaller) == 0;
    }

    /// <summary>
    /// The one reading of a request's window declaration: <c>window: true</c> declares a window, and
    /// <c>remote: true</c> beside it says the window is remote (<see cref="WindowOrigin"/>). <c>remote</c>
    /// alone declares nothing. A connection that has presented a terminal's token is never a window: true
    /// only when this request declared a window and the connection now is one.
    /// </summary>
    internal bool TryDeclareWindow(JsonRpcRequest request)
    {
        if (request.GetParam("window") is not { ValueKind: System.Text.Json.JsonValueKind.True }) return false;
        // A terminal's token in this very request counts: its program cannot say it is the window in its first call.
        if (ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param)) is not null) MarkProcessCaller();
        var remote = request.GetParam("remote") is { ValueKind: System.Text.Json.JsonValueKind.True };
        return TryDeclareWindow(remote ? WindowOrigin.Remote : WindowOrigin.Local);
    }

    private int _firstTaskTold;

    /// <summary>True the first time only: a connection whose person's task is done is told of once (<c>firstTask.happened</c>).</summary>
    internal bool MarkFirstTaskTold() => Interlocked.Exchange(ref _firstTaskTold, 1) == 0;

    /// <summary>It did not listen: the next task of its person's tells it.</summary>
    internal void FirstTaskNotTold() => Volatile.Write(ref _firstTaskTold, 0);

    private int _telemetryCounted;

    /// <summary>True the first time only: a connection is counted once for usage statistics (<see cref="TelemetryRpcHandler.NoteClient"/>).</summary>
    internal bool MarkTelemetryCounted() => Interlocked.Exchange(ref _telemetryCounted, 1) == 0;

    /// <summary>This connection presented a terminal's token: it is that terminal's, sticky.</summary>
    internal void MarkProcessCaller() => Interlocked.Exchange(ref _processCaller, 1);

    private (long Since, TimeProvider Clock)? _returning;
    private readonly Lock _returningLock = new();

    /// <summary>
    /// It took something kept for the user's window after a live upgrade and showed no terminal's token: it is taken for that window.
    /// A window claims its sessions and terminals before it has said what it is, and they are not anyone's in between.
    /// </summary>
    internal void TakeForReturningWindow(TimeProvider clock) { lock (_returningLock) _returning ??= (clock.GetTimestamp(), clock); }

    /// <summary>
    /// Taken for the user's window (<see cref="TakeForReturningWindow"/>), for <see cref="PtyOutputPump.WindowReturnLimit"/> at most. It
    /// guards what it holds as a window's and lets it act on what is kept for the window; it is no window in any other respect.
    /// </summary>
    internal bool IsReturningWindow
    {
        get
        {
            if (IsProcessCaller || Volatile.Read(ref _window) == 1) return false; // it has said what it is
            lock (_returningLock) return _returning is { } r && r.Clock.GetElapsedTime(r.Since) < PtyOutputPump.WindowReturnLimit;
        }
    }

    /// <summary>Whether this connection has ever presented a terminal's token.</summary>
    internal bool IsProcessCaller => Volatile.Read(ref _processCaller) == 1;

    /// <summary>
    /// The daemon itself (<see cref="Shutdown.DaemonSelfClient"/>): an in-process client no socket can be. The only caller
    /// that may set a tag the daemon reserves for its own decisions (an add-on's, <see cref="ProcessRpcHandler.IsReservedTag"/>).
    /// </summary>
    internal bool IsDaemonSelf { get; init; }

    /// <summary>The daemon's directory of its clients; null for a bare test client.</summary>
    internal CallerDirectory? Callers { get; set; }

    public ServerClient(Socket socket)
    {
        _socket = socket;
        Id = Guid.NewGuid().ToString("N");
        _stream = BeagleTerm.Utilities.LocalSocketStream.Over(socket, ownsSocket: false);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
        _rawOut = _stream;
    }

    /// <summary>
    /// Creates a stream-backed client for in-process testing (no socket needed).
    /// </summary>
    internal ServerClient(StreamReader reader, StreamWriter writer)
    {
        Id = Guid.NewGuid().ToString("N");
        _reader = reader;
        _writer = writer;
        _rawOut = writer.BaseStream;
    }

    /// <summary>
    /// Reads a single raw JSON-RPC line. Returns null on EOF, cancellation, or transport error
    /// (including a fault-aborted socket) — all of which mean "stop serving this client". Parsing
    /// is done by the caller so a malformed line can be answered with a parse error rather than
    /// being mistaken for EOF and tearing down the connection.
    ///
    /// The accumulated frame is bounded by <see cref="MaxFrameChars"/>. <c>StreamReader.ReadLineAsync</c>
    /// is not: a client that writes bytes and never a newline grows its buffer until the daemon
    /// OOMs, taking every live PTY session with it. Overrunning the bound faults the client rather
    /// than truncating, because a frame that long is not a request this server can answer.
    ///
    /// Only '\n' terminates, with a trailing '\r' stripped — exactly the framing
    /// <see cref="WriteLineAsync"/> emits on both platforms. A lone CR is not a terminator here.
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            StringBuilder? pending = null;

            while (true)
            {
                if (_readPos >= _readLen)
                {
                    _readLen = await ReadCharsAsync(cancellationToken);
                    _readPos = 0;
                    if (_readLen == 0)
                    {
                        // EOF. A trailing unterminated fragment is still a frame worth parsing,
                        // matching StreamReader.ReadLine's behavior at end of stream.
                        return pending is { Length: > 0 } ? TrimCr(pending.ToString()) : null;
                    }
                }

                var available = _readBuffer.Span[_readPos.._readLen];
                var newline = available.IndexOf('\n');

                if (newline >= 0)
                {
                    var line = available[..newline];
                    _readPos += newline + 1;
                    if (pending is null) return TrimCr(new string(line));
                    pending.Append(line);
                    return TrimCr(pending.ToString());
                }

                pending ??= new StringBuilder();
                if (pending.Length + available.Length > MaxFrameChars)
                {
                    MarkFaulted($"a frame exceeded {MaxFrameChars} chars without a newline");
                    return null;
                }

                pending.Append(available);
                _readPos = _readLen;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }
        catch (ObjectDisposedException) { return null; } // socket aborted by MarkFaulted()
    }

    /// <summary>
    /// Whatever the stream has now, decoded: 0 only at end of stream. A read that decodes to no char (the first byte of
    /// a character split across two reads) reads again.
    /// </summary>
    private async Task<int> ReadCharsAsync(CancellationToken cancellationToken)
    {
        _decoder ??= _reader.CurrentEncoding.GetDecoder();
        while (true)
        {
            var n = await _reader.BaseStream.ReadAsync(_readBytes, cancellationToken);
            var chars = _decoder.GetChars(_readBytes.AsSpan(0, n), _readBuffer.Span, flush: n == 0);
            if (chars > 0 || n == 0) return chars;
        }
    }

    private static string TrimCr(string line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    public async Task WriteResponseAsync(object? id, object? result,
        CancellationToken cancellationToken = default)
    {
        await WriteCoreAsync(() => FitReply(id, JsonRpcProtocol.SerializeResponse(id, result)), null, default, null, 0, cancellationToken);
    }

    /// <summary>
    /// <paramref name="frame"/>, or a <see cref="JsonRpcProtocol.FrameTooLarge"/> error for <paramref name="id"/> when the
    /// frame is longer than the other side reads. The caller learns at once, in words, and the connection carries on: the
    /// reply used to be written whole, the reader threw on it, and the bridge went down with every request in flight.
    /// </summary>
    private string FitReply(object? id, string frame)
    {
        if (frame.Length <= MaxSendChars) return frame;
        ServerLog.Log($"Client {Id}: reply to request {id} is {frame.Length} chars, over the {MaxSendChars}-char frame limit; answered too-large");
        return JsonRpcProtocol.SerializeFrameTooLarge(id, "reply", frame.Length, MaxSendChars);
    }

    public async Task WriteErrorAsync(object? id, int code, string message,
        CancellationToken cancellationToken = default)
    {
        await WriteCoreAsync(() => JsonRpcProtocol.SerializeErrorResponse(id, code, message), null, default, null, 0, cancellationToken);
    }

    /// <summary>
    /// Error with a structured <c>data</c> member. <paramref name="data"/> is for facts the caller
    /// can act on (an id, a state), never for exception text — the message stays allowlisted.
    /// </summary>
    public async Task WriteErrorAsync(object? id, int code, string message, object? data,
        CancellationToken cancellationToken)
    {
        await WriteCoreAsync(() => FitReply(id, JsonRpcProtocol.SerializeErrorResponse(id, code, message, data)), null, default, null, 0, cancellationToken);
    }

    // The reply forms: a JSON-RPC notification carries no id and must get no answer, so these
    // answer the request itself and say nothing to a notification.

    public Task ReplyAsync(JsonRpcRequest request, object? result, CancellationToken cancellationToken = default)
        => request.IsNotification ? Task.CompletedTask : WriteResponseAsync(request.Id, result, cancellationToken);

    public Task ReplyErrorAsync(JsonRpcRequest request, int code, string message,
        CancellationToken cancellationToken = default)
        => request.IsNotification ? Task.CompletedTask : WriteErrorAsync(request.Id, code, message, cancellationToken);

    /// <inheritdoc cref="WriteErrorAsync(object?, int, string, object?, CancellationToken)"/>
    public Task ReplyErrorAsync(JsonRpcRequest request, int code, string message, object? data,
        CancellationToken cancellationToken)
        => request.IsNotification ? Task.CompletedTask : WriteErrorAsync(request.Id, code, message, data, cancellationToken);

    public Task WriteLineAsync(string line, CancellationToken cancellationToken)
        => WriteCoreAsync(null, line, default, null, 2L * line.Length, cancellationToken);

    /// <summary>
    /// Writes one already-framed, newline-terminated UTF-8 line (<see cref="OutputNotificationFrame"/>)
    /// straight to the transport, under the same write lock, budget and send timeout as every other
    /// frame, so it is ordered against them and torn by none. The caller keeps
    /// <paramref name="frame"/> alive until the returned task completes and may reuse it after.
    /// Like <see cref="WriteLineAsync"/> it never throws for a dead transport: check
    /// <see cref="IsFaulted"/> afterwards.
    /// </summary>
    public Task WriteUtf8Async(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        => WriteCoreAsync(null, null, frame, null, frame.Length, cancellationToken);

    private volatile bool _wantsCompressedOutput;
    private OutputCompressor? _compressor; // under _writeLock

    /// <summary>
    /// What this client's <c>health</c> request says about compressed output. A client that never says anything gets plain output;
    /// a later request that says nothing changes nothing.
    /// </summary>
    internal void TakeOutputCodec(JsonRpcRequest request)
    {
        if (request.GetStringParam(CompressedOutput.Param) is { } codec) _wantsCompressedOutput = codec == CompressedOutput.Brotli;
    }

    /// <summary>
    /// Sends a terminal's output: compressed when the client asked for it and this host's user did not switch it off, else as
    /// <paramref name="frame"/>'s notification. It is compressed when its turn to be written has come, so the lines of a stream are
    /// written in the order they were made. The caller keeps <paramref name="output"/> until the task completes; as with
    /// <see cref="WriteUtf8Async"/>, <see cref="IsFaulted"/> says afterwards whether it was sent.
    /// </summary>
    /// <param name="stop">Cancelled when the terminal's reader is to end: its output then waits for no turn (<see cref="OutputTurns"/>).</param>
    internal async Task WriteOutputAsync(OutputNotificationFrame frame, ReadOnlyMemory<byte> output, long? number, CancellationToken stop = default)
    {
        if (_turns is not { } turns)
        {
            await WriteOutputNowAsync(frame, output, number);
            return;
        }
        var inTurn = await turns.TakeAsync(frame.Id, output.Length, stop);
        try { await WriteOutputNowAsync(frame, output, number); }
        finally { if (inTurn) turns.Written(); }
    }

    private volatile OutputTurns? _turns;
    internal OutputTurns? Turns => _turns;

    /// <summary>A window that offers to say what it receives is told to, once, and its terminals take turns from then on.</summary>
    internal async Task OfferTurnsAsync(JsonRpcRequest request)
    {
        if (request.GetParam(OutputTurns.Param) is not { ValueKind: System.Text.Json.JsonValueKind.True }
            || Interlocked.Exchange(ref _turnsOffered, 1) == 1) return;
        var turns = new OutputTurns(Time);
        // Under the write lock, so that both sides count from the same line on.
        await WriteCoreAsync(null, null, default, () => CountReceivedLine, 0, CancellationToken.None, written: () =>
        {
            turns.Start();
            _turns = turns;
        });
        if (IsFaulted || Volatile.Read(ref _readLoopEnded) == 1) turns.End();
    }

    private int _turnsOffered;

    private static readonly ReadOnlyMemory<byte> CountReceivedLine =
        Encoding.UTF8.GetBytes(JsonRpcProtocol.SerializeNotification(OutputTurns.CountMethod, new { }) + "\n");

    internal void HeardReceived(JsonRpcRequest request)
    {
        if (request.GetParam("bytes") is { ValueKind: System.Text.Json.JsonValueKind.Number } said && said.TryGetInt64(out var bytes))
            _turns?.Received(bytes);
    }

    /// <summary>The user typed in a terminal: its output goes first from here on.</summary>
    internal void TypedIn(string terminal) => _turns?.TypedIn(terminal);

    private async Task WriteOutputNowAsync(OutputNotificationFrame frame, ReadOnlyMemory<byte> output, long? number)
    {
        if (_wantsCompressedOutput && output.Length <= CompressedOutput.MaxOutputBytes && Settings.ServerSettings.Current.CompressOutput)
        {
            await WriteCoreAsync(null, null, default, () => (_compressor ??= new OutputCompressor())
                .Encode(frame, frame.Method, frame.IdName, frame.Id, output.Span, number), output.Length, CancellationToken.None);
            return;
        }
        int length;
        var plain = number is { } n ? frame.Rent(output.Span, n, out length) : frame.Rent(output.Span, out length);
        try { await WriteUtf8Async(plain.AsMemory(0, length), CancellationToken.None); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(plain); }
    }

    /// <summary>
    /// The one write path. Exactly one of <paramref name="serialize"/> (a response, serialized only
    /// once the writer is free), <paramref name="line"/> (a string line),
    /// <paramref name="utf8"/> (a UTF-8 frame) or <paramref name="encode"/> (UTF-8 frames made once the writer is free,
    /// good until the next ones are) is the frame.
    /// </summary>
    private async Task WriteCoreAsync(Func<string>? serialize, string? line, ReadOnlyMemory<byte> utf8, Func<ReadOnlyMemory<byte>>? encode,
        long retainedBytes, CancellationToken cancellationToken, Action? written = null)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _faulted) == 1) return;

        // A frame larger than the whole budget could never be queued: that is this frame's fault, not a backlog's,
        // so it alone is refused and said. It used to fault the client, cutting every terminal and chat on the
        // connection for one oversized notification.
        if (serialize is null && retainedBytes > PendingWriteByteBudget)
        {
            var method = FrameMethod(line, utf8);
            Console.Error.WriteLine($"Client {Id}: a {method ?? "frame"} of {retainedBytes} bytes is over the " +
                $"{PendingWriteByteBudget}-byte write budget; sent {FrameTooLargeMethod} in its place");
            await WriteCoreAsync(null, JsonRpcProtocol.SerializeNotification(FrameTooLargeMethod,
                new { method, bytes = retainedBytes, limit = PendingWriteByteBudget }), default, null, 0, cancellationToken);
            return;
        }

        var count = Interlocked.Increment(ref _pendingWrites);
        var bytes = Interlocked.Add(ref _pendingWriteBytes, retainedBytes);
        var lockTaken = false;
        try
        {
            if (count > MaxPendingWrites || bytes > PendingWriteByteBudget)
            {
                MarkFaulted($"outbound backlog exceeded ({count} writes, {bytes} bytes)");
                return;
            }

            // The wait for the lock is NOT on the send timeout. A queued write that has waited
            // 10s is behind a backlog, not behind a dead peer: the write in progress carries its
            // own timeout, and if the peer really is dead that write faults the client and every
            // waiter below returns on IsFaulted. Timing the wait too dropped healthy clients whose
            // burst merely took longer than 10s to drain.
            await _writeLock.WaitAsync(cancellationToken);
            lockTaken = true;
            if (IsFaulted) return;

            // Bound the send: a half-open client (GUI died / VPN dropped without a FIN) leaves
            // the socket write blocked once its buffer fills. Without a timeout that write — and
            // thus _writeLock — never returns, freezing the PTY output pump forever even after
            // the GUI reattaches. On timeout, treat the client as dead so it gets reaped.
            //
            // The caller's token governs the wait for the lock, never the write itself: a frame
            // that has started is written whole. A handler token can now be one request's
            // cancellation ($/cancelRequest), and cutting a write there would leave half a JSON
            // line on a connection that stays open — every later frame unparseable.
            //
            // Only a socket has a peer that can go half-open. A stream-backed client (the
            // in-process transport tests speak, a relaunch's reply capture) writes to a pipe or a
            // buffer in this process, and on Windows an anonymous pipe's WriteAsync is queued to
            // the thread pool and checks its token when it starts: a pool stall past the timeout
            // cancelled a frame to a healthy peer before it began, faulted the client, and every
            // later frame was dropped (ServerClientStalledWriteTests).
            var timeout = _socket is null ? CancellationToken.None : ArmSendTimeout();
            if (serialize is null && line is null)
            {
                // Past the StreamWriter, so whatever it holds must reach the stream first. The
                // production writer auto-flushes every line, so this is only a test writer's case.
                if (!_writer.AutoFlush) await _writer.FlushAsync(timeout);
                var bytesOut = encode?.Invoke() ?? utf8;
                // Before the write: the window may say it has the line before the write returns.
                _turns?.Sending(bytesOut.Length);
                await _rawOut.WriteAsync(bytesOut, timeout);
                written?.Invoke();
            }
            else
            {
                line ??= serialize!();
                if (line.Length > MaxSendChars)
                {
                    // Not a reply (those are fitted above): a notification nobody waits on. Sending it would end the
                    // connection at the reader, so it is left out, and said where someone will look.
                    ServerLog.Log($"Client {Id}: a {line.Length}-char notification is over the {MaxSendChars}-char frame limit; not sent");
                    return;
                }
                _turns?.Sending(Encoding.UTF8.GetByteCount(line) + 1);
                await _writer.WriteLineAsync(line.AsMemory(), timeout);
            }
        }
        catch (OperationCanceledException) when (lockTaken)
        {
            // Only the send timeout can cancel once the lock is held.
            MarkFaulted($"a write did not finish within {SendTimeout.TotalSeconds:0}s");
        }
        catch (IOException ex)
        {
            MarkFaulted($"a write failed: {ex.GetType().Name}: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
            MarkFaulted("its transport was closed during a write");
        }
        catch (Exception ex) when (encode is not null)
        {
            // The compressor has taken in output the client will never get: nothing after it could be read.
            MarkFaulted($"output could not be compressed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _pendingWrites);
            Interlocked.Add(ref _pendingWriteBytes, -retainedBytes);
            // Semaphore may already be disposed if DisposeAsync raced us; swallow that.
            if (lockTaken)
            {
                if (IsFaulted) DropCompressorLocked();
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>Under the write lock, once nothing more is sent: its memory is not the garbage collector's.</summary>
    private void DropCompressorLocked()
    {
        _compressor?.Dispose();
        _compressor = null;
    }

    /// <summary>Sent in place of a frame too large to send: <c>{method, bytes, limit}</c>, bytes as held while queued.</summary>
    internal const string FrameTooLargeMethod = "$/frameTooLarge";

    /// <summary>The <c>method</c> a frame's head names, if it names one: for saying which frame was refused.</summary>
    internal static string? FrameMethod(string? line, ReadOnlyMemory<byte> utf8)
    {
        var head = line is not null
            ? line[..Math.Min(line.Length, 512)]
            : System.Text.Encoding.UTF8.GetString(utf8.Span[..Math.Min(utf8.Length, 512)]);
        var m = System.Text.RegularExpressions.Regex.Match(head, "\"method\"\\s*:\\s*\"([^\"\\\\]{1,128})\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// The send timeout for the write about to start. Under <see cref="_writeLock"/> only.
    /// <see cref="CancellationTokenSource.TryReset"/> stops the previous write's timer and fails
    /// only if it ever fired — then that source is spent and a new one replaces it, so a timer
    /// already queued can never cancel the next frame.
    /// </summary>
    private CancellationToken ArmSendTimeout()
    {
        if (_sendTimeout is null || !_sendTimeout.TryReset()) _sendTimeout = new CancellationTokenSource(Timeout.InfiniteTimeSpan, Time);
        _sendTimeout.CancelAfter(SendTimeout);
        return _sendTimeout.Token;
    }

    /// <summary>
    /// Marks the client's transport as dead and forcibly aborts the socket so the parked
    /// <see cref="ReadLineAsync"/> in HandleClientAsync unblocks. That lets the read loop's
    /// finally-block run full cleanup and remove the client from the server's client set — which
    /// re-enables idle self-shutdown. Previously a wedged send set <c>_disposed=1</c> directly,
    /// which made <see cref="DisposeAsync"/> early-return without ever closing the socket, so the
    /// reader stayed parked forever and the client never left the set — defeating the exact
    /// hard-crash guard the send timeout exists for.
    /// </summary>
    /// <summary>
    /// Ends this connection because the window it belonged to has a new one to the same host
    /// (<c>client.supersede</c>). The same as a dead transport: the read loop unwinds and the
    /// disconnect cleanup releases — never closes — what it held.
    /// </summary>
    internal void Supersede() => MarkFaulted("superseded by a newer connection from its window");

    /// <summary>
    /// Gives up on this client, says why in the daemon log, and closes its connection BOTH ways, so the peer reads an end
    /// at once rather than silence: whatever it is waiting for fails now, as a closed connection.
    /// </summary>
    private void MarkFaulted(string why)
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 1) return;
        _turns?.End();
        ServerLog.Log($"client {Id[..8]}: {why}; its connection is closed");

        if (_socket is not null)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Dispose(); } catch { }
        }
        else
        {
            // Stream-backed (in-process) client with no socket: dispose the reader to unblock the
            // pending ReadLineAsync so the read loop can unwind the same way, and the writer's
            // stream so the peer reads an end. With the reader alone the peer saw silence: a
            // faulted test window waited out 2 minutes for a reply that would never come
            // (FaultedClientClosesTests). The stream, not the StreamWriter: disposing a writer
            // with a write in flight throws instead of closing. A frame in flight fails on it,
            // which is already the fault being handled.
            try { _reader.Dispose(); } catch { }
            try { _rawOut.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _turns?.End();

        try { _reader.Dispose(); } catch { }
        try { _writer.Dispose(); } catch { }
        if (_stream is not null)
        {
            try { await _stream.DisposeAsync(); } catch { }
        }
        if (_socket is not null)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Dispose(); } catch { }
        }
        // A write in progress holds the lock and drops it itself.
        if (_writeLock.Wait(0))
        {
            DropCompressorLocked();
            _writeLock.Release();
        }
        // _writeLock is dropped, NOT disposed. Disposing a SemaphoreSlim discards its queued
        // async waiters without completing them, so every write parked behind the one that was
        // in flight never returned: a PTY output pump stuck there kept its deliver gate forever,
        // and that terminal's output stayed frozen across every later reattach. Left alone, the
        // waiters drain in turn — each takes the lock, fails on the disposed writer, faults the
        // client and releases. A semaphore whose wait handle was never touched owns nothing
        // unmanaged (same reasoning as SmRpcHandler's gates).
    }
}

/// <summary>Where a window connection is (<see cref="ServerClient.WindowOrigin"/>).</summary>
internal enum WindowOrigin
{
    /// <summary>The desktop window on this computer.</summary>
    Local,
    /// <summary>A window on another of the user's devices, relayed by the web host (<c>BeagleTerm --serve</c>).</summary>
    Remote,
}
