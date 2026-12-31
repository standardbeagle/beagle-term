using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.PtyHost;

/// <summary>
/// The host: accepts session servers on its pipe and serves them the pseudoconsoles it owns.
///
/// <para><b>Ownership is not lifetime.</b> A client that goes away (a daemon exiting after a live
/// upgrade, a daemon that crashed) only DETACHES its sessions; they keep running and their output
/// keeps landing in each session's ring until a client attaches again. Only <c>close</c> (a daemon
/// ending a terminal on purpose) and <c>kill</c> end one.</para>
///
/// <para><b>Output has absolute offsets.</b> Each session's output is numbered from 0; the ring keeps
/// the last <see cref="HostSession.RingBytes"/>. A client attaches FROM an offset — the next byte it
/// has not consumed — so a daemon taking over from another resumes exactly where the old one's screen
/// stops, and bytes the old one received but never read are sent again rather than lost.</para>
///
/// <para><b>Output that was not sent is not written over.</b> While the ring is full of it the host does not
/// read, so the program waits, for a limited time (<see cref="RingRoom"/>).</para>
/// </summary>
internal sealed class PtyHostServer
{
    private readonly string _pipe;
    private readonly BoundedLineLog _log;
    private readonly TimeSpan _idle;
    private readonly int _protocol;
    private readonly string[] _features;
    private readonly TimeSpan _longestWait;
    private readonly ConcurrentDictionary<uint, HostSession> _sessions = new();
    private readonly ConcurrentDictionary<HostClient, byte> _clients = new();
    private readonly CancellationTokenSource _stop = new();
    private int _nextSession;
    private readonly IdleTime _idleTime;
    private readonly ITerminalSource? _source;
    // Whether the host ends and whether a terminal is opened are decided under one lock, so none is opened into a host that goes.
    private readonly Lock _life = new();
    private int _opening;
    private bool _ending;

    /// <param name="source">Where the terminals come from; null: pseudoconsoles of this computer.</param>
    public PtyHostServer(string pipe, BoundedLineLog log, TimeSpan idle, int protocol, string[] features, TimeSpan? longestWait = null,
        ITerminalSource? source = null)
    {
        _source = source;
        _pipe = pipe;
        _log = log;
        _idle = idle;
        _idleTime = new IdleTime(TimeProvider.System, idle);
        _protocol = protocol;
        _features = features;
        _longestWait = longestWait ?? RingRoom.Longest;
    }

    public async Task RunAsync()
    {
        _log.Write($"PTY host pid {Environment.ProcessId} serving {_pipe} (protocol {_protocol}, features {string.Join(",", _features)})");
        var idleWatch = WatchIdleAsync();
        NamedPipeServerStream server;
        try { server = Listen(first: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) // Windows says the second
        {
            _log.Write($"{_pipe} is already served by another host; exiting");
            return;
        }
        while (true)
        {
            try
            {
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                // Windows: a client connected to the instance and left before the wait began. It must not end the terminals.
                _log.Write($"a client left as it connected: {ex.GetType().Name}: {ex.Message}");
                var failed = server;
                server = Listen(first: false);
                await failed.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            // The next instance listens before this client is served: on Unix they share one socket, which closes with the
            // last of them, so a client that left at once took the connects waiting on it along.
            var accepted = server;
            server = Listen(first: false);
            var client = new HostClient(accepted, _log);
            _clients[client] = 0;
            _idleTime.Used();
            _ = ServeAsync(client);
        }
        await idleWatch.ConfigureAwait(false);
        foreach (var session in _sessions.Values) session.Close();
        _log.Write("PTY host stopped");
    }

    private NamedPipeServerStream Listen(bool first)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (first && OperatingSystem.IsWindows()) options |= PipeOptions.FirstPipeInstance;
        return new NamedPipeServerStream(_pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options);
    }

    private async Task WatchIdleAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            lock (_life)
            {
                if (!_idleTime.IsOver(inUse: _opening > 0 || !_sessions.IsEmpty || !_clients.IsEmpty || _source?.Busy == true)) continue;
                _ending = true;
            }
            _log.Write($"no terminals and no session server for {_idle.TotalSeconds:0}s; exiting");
            _stop.Cancel();
        }
    }

    private async Task ServeAsync(HostClient client)
    {
        try
        {
            while (true)
            {
                var frame = await PtyHostFrames.ReadAsync(client.Stream, _stop.Token).ConfigureAwait(false);
                if (frame is not { } f) break;
                switch (f.Kind)
                {
                    case PtyHostProtocol.KindInput:
                    {
                        var (id, data) = f.Input();
                        if (_sessions.TryGetValue(id, out var session)) session.Input(data.ToArray());
                        break;
                    }
                    case PtyHostProtocol.KindControl:
                        await HandleAsync(client, f.Control()).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidDataException($"unknown frame kind {f.Kind}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        {
            _log.Write($"client {client.Name}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // Detach, never end: the client's terminals belong to whichever session server comes next.
            _idleTime.Used();
            _clients.TryRemove(client, out _);
            foreach (var session in _sessions.Values)
            {
                session.DetachIf(client);
                if (session.CloseIfOnlyKnownTo(client)) _log.Write($"session {session.Id}: {client.Name} left before it wrote a note; ended it");
            }
            client.Dispose();
            _log.Write($"client {client.Name} gone");
        }
    }

    private async Task HandleAsync(HostClient client, JsonObject msg)
    {
        var op = msg["op"]?.GetValue<string>();
        var req = msg["req"]?.GetValue<long>();
        try
        {
            switch (op)
            {
                case "hello":
                    client.Name = $"{msg["client"]?.GetValue<string>() ?? "client"}/{msg["pid"]?.GetValue<int>() ?? 0}";
                    Reply(client, req, "welcome", new JsonObject
                    {
                        ["protocol"] = _protocol,
                        ["features"] = new JsonArray(_features.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                        ["hostPid"] = Environment.ProcessId,
                        ["hostBuild"] = typeof(PtyHostServer).Assembly.GetName().Version?.ToString(),
                    });
                    _log.Write($"client {client.Name} connected");
                    break;

                case "spawn" when _source is not null:
                    BeginOpening(_source);
                    // Not waited for: the keys of the terminals that are open already come over the same pipe.
                    _ = OpenFromSourceAsync(_source, client, req, msg);
                    break;

                case "spawn" when msg["stdio"]?.GetValue<bool>() == true:
                {
                    // A pipes child (a line-protocol agent): only when this host lists the feature, which it does.
                    var app = msg["app"]?.GetValue<string>() ?? throw new InvalidDataException("spawn without app");
                    var argv = msg["args"]?.AsArray().Select(a => a?.GetValue<string>() ?? "").ToArray() ?? [];
                    var env = msg["env"]?.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? "") ?? [];
                    _log.Write($"spawning {CommandLog.Name(app, argv)} (stdio) for {client.Name}");
                    StdioChild child;
                    try { child = StdioChild.Start(app, argv, msg["cwd"]?.GetValue<string>(), env, msg["inheritEnv"]?.GetValue<bool>() ?? true, _log.Write); }
                    catch (Exception ex) when (CommandLog.StartFault(app, argv, ex) is { } fault) { throw fault; }
                    var id = (uint)Interlocked.Increment(ref _nextSession);
                    var session = new HostSession(id, child, 0, 0, _log, s => _sessions.TryRemove(s.Id, out _), _longestWait, stdio: true);
                    _sessions[id] = session;
                    session.Attach(client, 0, Acks(msg));
                    child.StartStderr(session.Stderr);
                    session.Start();
                    Reply(client, req, "spawned", new JsonObject { ["session"] = id, ["pid"] = child.Pid });
                    session.Ready(client);
                    _log.Write($"spawned session {id} pid {child.Pid} ({CommandLog.Program(app)}, stdio) for {client.Name}");
                    break;
                }

                case "spawn":
                {
                    var options = OptionsOf(msg, defaultFolder: null);
                    _log.Write($"spawning {CommandLog.Name(options.App, options.CommandLine)} for {client.Name}");
                    IPtyConnection pty;
                    try { pty = await PtyWinsize.SpawnAsync(options, _stop.Token).ConfigureAwait(false); }
                    // Its message quotes the whole command line, and the failure below logs and answers it.
                    catch (Exception ex) when (CommandLog.StartFault(options.App, options.CommandLine, ex) is { } fault) { throw fault; }
                    var id = (uint)Interlocked.Increment(ref _nextSession);
                    var session = new HostSession(id, pty, options.Cols, options.Rows, _log, s => _sessions.TryRemove(s.Id, out _), _longestWait);
                    _sessions[id] = session;
                    session.Attach(client, 0, Acks(msg));
                    session.Start();
                    Reply(client, req, "spawned", new JsonObject { ["session"] = id, ["pid"] = pty.Pid });
                    session.Ready(client);
                    _log.Write($"spawned session {id} pid {pty.Pid} ({CommandLog.Program(options.App)}) for {client.Name}");
                    break;
                }

                case "attach":
                {
                    var session = Session(msg);
                    var from = msg["from"]?.GetValue<long>() ?? 0;
                    var (offset, gap, previous) = session.Attach(client, from, Acks(msg));
                    if (previous is not null && previous != client)
                        _ = previous.TrySendAsync(PtyHostFrames.Control(new JsonObject { ["op"] = "taken", ["session"] = session.Id }));
                    Reply(client, req, "attached", new JsonObject
                    {
                        ["session"] = session.Id,
                        ["pid"] = session.Pid,
                        ["offset"] = offset,
                        ["gap"] = gap,
                        ["cols"] = session.Cols,
                        ["rows"] = session.Rows,
                    });
                    session.Ready(client);
                    _log.Write($"session {session.Id} attached by {client.Name} from {from} (sending from {offset}{(gap ? ", gap" : "")})");
                    break;
                }

                case "ack":
                    // One that crosses the session's close is nothing.
                    if (msg["session"]?.GetValue<uint>() is { } ackId && _sessions.TryGetValue(ackId, out var acked)
                        && msg["offset"]?.GetValue<long>() is { } upTo)
                        acked.Ack(client, upTo);
                    break;

                case "detach":
                    Session(msg).DetachIf(client);
                    break;

                case "resize":
                {
                    var session = Session(msg);
                    session.Resize(msg["cols"]?.GetValue<int>() ?? session.Cols, msg["rows"]?.GetValue<int>() ?? session.Rows,
                        Pixels(msg, "xPixels"), Pixels(msg, "yPixels"));
                    break;
                }

                case "kill":
                {
                    var session = Session(msg);
                    var tree = msg["tree"]?.GetValue<bool>() ?? false;
                    var grace = msg["graceMs"]?.GetValue<int>() is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
                    await session.KillAsync(tree, grace).ConfigureAwait(false);
                    if (req is not null) Reply(client, req, "killed", new JsonObject { ["session"] = session.Id });
                    break;
                }

                case "close":
                    if (msg["session"]?.GetValue<uint>() is { } closeId && _sessions.TryGetValue(closeId, out var closing))
                    {
                        closing.Close();
                        _log.Write($"session {closeId} closed by {client.Name}");
                    }
                    break;

                case "note":
                {
                    var session = Session(msg);
                    var kept = session.SetNote(client, msg["note"]?.GetValue<string>());
                    if (req is not null) Reply(client, req, "noted", new JsonObject { ["session"] = session.Id, ["kept"] = kept });
                    break;
                }

                case "list":
                {
                    // With notes, one session at a time may be asked for: many full notes would not fit one frame.
                    var withNotes = msg["notes"]?.GetValue<bool>() == true;
                    var only = msg["session"]?.GetValue<uint>();
                    Reply(client, req, "listed", new JsonObject
                    {
                        ["sessions"] = new JsonArray(_sessions.Values.Where(x => only is null || x.Id == only)
                            .OrderBy(x => x.Id).Select(x => (JsonNode)x.Describe(withNotes && only is not null)).ToArray()),
                    });
                    break;
                }

                default:
                    if (_source is not null && op is not null) _ = AskSourceAsync(_source, client, req, op, msg);
                    else if (req is not null) ReplyError(client, req, $"unknown op '{op}'");
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not IOException)
        {
            _log.Write($"{op} for {client.Name} failed: {ex.GetType().Name}: {ex.Message}");
            if (req is not null) ReplyError(client, req, ex.Message);
        }
    }

    private static ushort Pixels(JsonObject msg, string field) =>
        (ushort)Math.Clamp(msg[field]?.GetValue<int>() ?? 0, 0, ushort.MaxValue);

    /// <param name="defaultFolder">Null: the host's own. Asked for only when needed: it is an error once that folder is removed.</param>
    private static PtyOptions OptionsOf(JsonObject msg, string? defaultFolder) => new SizedPtyOptions
    {
        Name = msg["name"]?.GetValue<string>(),
        App = msg["app"]?.GetValue<string>() ?? throw new InvalidDataException("spawn without app"),
        CommandLine = msg["args"]?.AsArray().Select(a => a?.GetValue<string>() ?? "").ToArray() ?? [],
        VerbatimCommandLine = msg["verbatim"]?.GetValue<bool>() ?? false,
        Cwd = msg["cwd"]?.GetValue<string>() ?? defaultFolder ?? Environment.CurrentDirectory,
        Cols = msg["cols"]?.GetValue<int>() ?? 80,
        Rows = msg["rows"]?.GetValue<int>() ?? 24,
        InheritEnvironment = msg["inheritEnv"]?.GetValue<bool>() ?? true,
        Environment = msg["env"]?.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? "") ?? [],
        XPixels = Pixels(msg, "xPixels"),
        YPixels = Pixels(msg, "yPixels"),
    };

    private void BeginOpening(ITerminalSource source)
    {
        lock (_life)
        {
            if (_ending) throw new InvalidOperationException("the host is ending");
            if (_sessions.Count + _opening >= source.MaxTerminals)
                throw new TooManyTerminalsException($"{source.MaxTerminals} terminals are open on this connection, the most it holds. Close one of them first.");
            _opening++;
        }
    }

    private async Task OpenFromSourceAsync(ITerminalSource source, HostClient client, long? req, JsonObject msg)
    {
        try
        {
            var options = OptionsOf(msg, "");
            var pty = await source.OpenAsync(options, _stop.Token).ConfigureAwait(false);
            var id = (uint)Interlocked.Increment(ref _nextSession);
            var session = new HostSession(id, pty, options.Cols, options.Rows, _log, s => _sessions.TryRemove(s.Id, out _), _longestWait, opener: client);
            _sessions[id] = session;
            session.Attach(client, 0, Acks(msg));
            session.Start();
            // Opening may take minutes. Whoever asked and left meanwhile never hears its number, and without a note no other session
            // server finds it: it would run on unseen. Looked at after the session is listed: a client is taken off the list before
            // its sessions are looked through, so one that leaves from here on ends it there, until it has written a note.
            // tests/Statewalk/models/checked/remote-terminal-unnoted.kdl
            if (!_clients.ContainsKey(client))
            {
                if (!session.CloseIfOnlyKnownTo(client)) return;
                _log.Write($"session {id} opened after {client.Name} had left; ended it");
                return;
            }
            Reply(client, req, "spawned", new JsonObject { ["session"] = id, ["pid"] = pty.Pid });
            session.Ready(client);
            _log.Write($"opened session {id} for {client.Name}");
        }
        catch (Exception ex)
        {
            _log.Write($"opening a terminal for {client.Name} failed: {ex.GetType().Name}");
            if (req is not null) ReplyError(client, req, ex.Message, (ex as IRefusalForUser)?.Reason);
        }
        finally
        {
            lock (_life) _opening--;
        }
    }

    private async Task AskSourceAsync(ITerminalSource source, HostClient client, long? req, string op, JsonObject msg)
    {
        try
        {
            var reply = await source.AskAsync(op, msg, _stop.Token).ConfigureAwait(false);
            if (req is null) return;
            if (reply is null) ReplyError(client, req, $"unknown op '{op}'");
            else Reply(client, req, op, reply);
        }
        catch (Exception ex)
        {
            // The type only: such a request may carry a password.
            _log.Write($"a request of {client.Name} to the terminals' source failed: {ex.GetType().Name}");
            if (req is not null) ReplyError(client, req, "the request failed");
        }
    }

    /// <summary>Whether the client says that it acknowledges this session's output (<see cref="PtyHostProtocol.Features.Ack"/>).</summary>
    private bool Acks(JsonObject msg) => _features.Contains(PtyHostProtocol.Features.Ack) && msg["acks"]?.GetValue<bool>() == true;

    private HostSession Session(JsonObject msg) =>
        msg["session"]?.GetValue<uint>() is { } id && _sessions.TryGetValue(id, out var session)
            ? session
            : throw new KeyNotFoundException("no such session");

    /// <summary>
    /// Queued, not waited for: a session server that does not read its replies can still press a key or end a terminal.
    /// What is sent to it afterwards comes after the reply.
    /// </summary>
    private static void Reply(HostClient client, long? req, string op, JsonObject body)
    {
        body["op"] = op;
        if (req is not null) body["req"] = req;
        client.Queue(PtyHostFrames.Control(body));
    }

    /// <param name="reason">Given when the message is for the user (<see cref="IRefusalForUser"/>).</param>
    private static void ReplyError(HostClient client, long? req, string message, string? reason = null)
    {
        var error = new JsonObject { ["op"] = "error", ["req"] = req, ["message"] = message };
        if (reason is not null) error["reason"] = reason;
        client.Queue(PtyHostFrames.Control(error));
    }
}

internal sealed class TooManyTerminalsException(string message) : Exception(message), IRefusalForUser
{
    public string Reason => "TooManyTerminals";
}

/// <summary>One connected session server. Frames are written one at a time.</summary>
internal sealed class HostClient : IDisposable
{
    private readonly SemaphoreSlim _write = new(1, 1);
    private int _dead;
    private long _queued;

    /// <summary>
    /// Bytes of replies that may wait for a session server. One frame's worth, so a reply of any size is sent when none
    /// is waiting, and only one that no longer reads gets there.
    /// </summary>
    internal const long MaxQueuedBytes = PtyHostProtocol.MaxFrameBytes;

    /// <summary>What a waiting reply costs beside its bytes, so that many small ones are bounded too.</summary>
    private const int ReplyOverhead = 1024;

    public HostClient(Stream stream, BoundedLineLog log)
    {
        Stream = stream;
        Log = log;
    }

    public Stream Stream { get; }
    public BoundedLineLog Log { get; }
    public string Name { get; set; } = "client";
    public bool IsDead => Volatile.Read(ref _dead) == 1;

    public async Task SendAsync(byte[] frame)
    {
        if (IsDead) throw new IOException("client gone");
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await Stream.WriteAsync(frame).ConfigureAwait(false);
            await Stream.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _dead, 1);
            throw;
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// Sends a reply without waiting for it, in its turn. A session server that asks for more than
    /// <see cref="MaxQueuedBytes"/> without reading is let go of; its terminals stay.
    /// </summary>
    public void Queue(byte[] frame)
    {
        var cost = frame.Length + ReplyOverhead;
        if (Interlocked.Add(ref _queued, cost) - cost > MaxQueuedBytes)
        {
            Log.Write($"client {Name} does not read its replies ({MaxQueuedBytes} bytes wait); letting it go");
            Dispose();
            return;
        }
        _ = SendQueuedAsync();

        async Task SendQueuedAsync()
        {
            await TrySendAsync(frame).ConfigureAwait(false);
            Interlocked.Add(ref _queued, -cost);
        }
    }

    public async Task<bool> TrySendAsync(byte[] frame)
    {
        try { await SendAsync(frame).ConfigureAwait(false); return true; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return false; }
    }

    public void Dispose()
    {
        Volatile.Write(ref _dead, 1);
        try { Stream.Dispose(); } catch { }
    }
}

/// <summary>A pseudoconsole and its child, with the ring of its recent output.</summary>
internal sealed class HostSession
{
    /// <summary>How much output a session keeps for a client that attaches from an earlier offset.</summary>
    internal const int RingBytes = 1024 * 1024;

    private readonly IPtyConnection _pty;
    private readonly ITerminalWithState? _stateful;
    private readonly BoundedLineLog _log;
    private readonly ErrorOutputAllowance _errorOutput = new();
    private readonly Action<HostSession> _forget;
    private readonly object _lock = new();
    private readonly byte[] _ring = new byte[RingBytes];
    // Of the current attach: each has its own send loop.
    private Channel<bool> _kick = NewKick();
    private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly RingRoom _room;
    private long _end;
    private long _lastOutputAt;
    private HostClient? _attached;
    // Of a terminal on another computer: who opened it, until there is a note or another client has it. It ends with that one.
    private HostClient? _onlyKnownTo;
    // False from an attach until its reply has been sent: output must not reach a client before the reply
    // that makes it the holder, or the client drops it as output for a session it does not hold.
    private bool _ready;
    private long _sentTo;
    // Up to where the output is taken: what the holder acknowledged if it acknowledges, else what its pipe has accepted. It stays
    // when the holder goes, so what a session server had not stored is still here for the next one.
    private long _takenTo;
    // The furthest any holder acknowledged. An attach starts _takenTo again from the last note; this stays, so a server that
    // goes while it takes over leaves the next one the same mark between what is replayed and what is new.
    private long _storedTo;
    private bool _acks;
    private bool _badAckLogged;
    private long _attachNo;
    // Set while the reader waits for room, and completed by whatever may have made some.
    private TaskCompletionSource? _roomMade;
    private long _waitingSince;
    private string? _note;
    private bool _readDone;
    private bool _exited;
    private long _endAtExit;
    private long _exitedAt;
    private int _exitCode;
    private int _exitSignal;
    private HostClient? _exitToldTo;
    private int _closed;
    private readonly TaskCompletionSource _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HostSession(uint id, IPtyConnection pty, int cols, int rows, BoundedLineLog log, Action<HostSession> forget, TimeSpan longestWait, bool stdio = false,
        HostClient? opener = null)
    {
        _onlyKnownTo = opener;
        _room = new RingRoom(_clock, RingBytes, longestWait);
        _lastOutputAt = _clock.GetTimestamp();
        Id = id;
        Stdio = stdio;
        _pty = pty;
        _stateful = pty as ITerminalWithState;
        Cols = cols;
        Rows = rows;
        _log = log;
        _forget = forget;
        Pid = pty.Pid;
    }

    public uint Id { get; }
    public int Pid { get; }
    /// <summary>A child over pipes (<c>spawn {stdio: true}</c>), not a pseudoconsole.</summary>
    public bool Stdio { get; }
    public int Cols { get; private set; }
    public int Rows { get; private set; }
    private long RingStart => Math.Max(0, _end - RingBytes);

    public void Start()
    {
        _pty.ProcessExited += OnExited;
        if (_stateful is not null) _stateful.StateChanged = SendState;
        if (UnheardExit.Of(_pty) is not null) OnExited(this, null);
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(InputLoopAsync);
    }

    /// <summary>Gives the session to <paramref name="client"/>, sending from <paramref name="from"/> (or the oldest byte still kept).</summary>
    /// <param name="acks">It acknowledges what it has stored (<see cref="Ack"/>).</param>
    public (long Offset, bool Gap, HostClient? Previous) Attach(HostClient client, long from, bool acks)
    {
        HostClient? previous;
        long offset;
        bool gap;
        lock (_lock)
        {
            Kick(); // the send loop of the attach before this one ends
            _kick = NewKick();
            previous = _attached;
            var start = RingStart;
            gap = from < start;
            offset = Math.Clamp(from, start, _end);
            _attached = client;
            if (_onlyKnownTo != client) _onlyKnownTo = null;
            _ready = false;
            _sentTo = offset;
            _takenTo = offset;
            _acks = acks;
            _badAckLogged = false;
            _attachNo++;
            _exitToldTo = null;
            // What the one before it left unfinished is not continued by this one's first key.
            _input.Writer.TryWrite([]);
            RoomMayBeMadeLocked();
        }
        return (offset, gap, previous);
    }

    /// <summary>The attach's reply is on the wire: start sending to the holder.</summary>
    public void Ready(HostClient client)
    {
        lock (_lock)
        {
            if (_attached != client || _ready) return;
            _ready = true;
            var (no, kicks) = (_attachNo, _kick.Reader);
            _ = Task.Run(() => SendLoopAsync(client, no, kicks));
        }
        SendState();
    }

    /// <summary>
    /// Tells the holder the terminal's state (<see cref="ITerminalWithState"/>): at each change, and once per attach. Read and
    /// put in the client's line of writes under one lock, so the last one sent is the last one there was.
    /// </summary>
    private void SendState()
    {
        if (_stateful is null) return;
        lock (_lock)
        {
            if (!_ready || _attached is not { } client || _stateful.State is not { } state) return;
            _ = client.TrySendAsync(PtyHostFrames.Control(new JsonObject { ["op"] = "state", ["session"] = Id, ["state"] = state }));
        }
    }

    /// <summary>
    /// The holder has stored the output up to <paramref name="offset"/>: it is in its screen, and the host need not keep it for a
    /// successor. An offset that was never sent, or lies behind the last one, says nothing and is ignored.
    /// </summary>
    public void Ack(HostClient client, long offset)
    {
        string? wrong = null;
        lock (_lock)
        {
            if (_attached != client || !_acks || offset == _takenTo) return;
            if (offset > _takenTo && offset <= _sentTo)
            {
                _takenTo = offset;
                _storedTo = Math.Max(_storedTo, offset);
                RoomMayBeMadeLocked();
            }
            else if (!_badAckLogged)
            {
                _badAckLogged = true;
                wrong = $"session {Id}: ignored an acknowledgement of {offset}: {_takenTo} was the last, {_sentTo} is sent (said once per attach)";
            }
        }
        if (wrong is not null) _log.Write(wrong);
    }

    /// <summary>Ends the terminal when <paramref name="client"/>, which has gone, opened it and nobody else can find it. False when it stays.</summary>
    public bool CloseIfOnlyKnownTo(HostClient client)
    {
        lock (_lock)
            if (_onlyKnownTo != client) return false;
        Close();
        return true;
    }

    public void DetachIf(HostClient client)
    {
        lock (_lock)
        {
            if (_attached == client) _attached = null;
        }
        Kick();
    }

    /// <summary>
    /// The holder's note about this session (<see cref="PtyHostProtocol.Features.Note"/>). Only the holder's: a client
    /// that has lost the session must not overwrite what its successor wrote. False when it was not kept.
    /// </summary>
    public bool SetNote(HostClient client, string? note)
    {
        if (note is { Length: > PtyHostProtocol.MaxNoteChars }) return false;
        lock (_lock)
        {
            if (_attached != client) return false;
            _note = note;
            if (note is { Length: > 0 }) _onlyKnownTo = null;
            return true;
        }
    }

    public void Input(byte[] data)
    {
        if (Volatile.Read(ref _closed) == 0) _input.Writer.TryWrite(data);
    }

    public void Resize(int cols, int rows, ushort xPixels, ushort yPixels)
    {
        if (Stdio) return;
        if (cols < 1 || rows < 1 || cols > 2000 || rows > 1000) return;
        try { PtyWinsize.Apply(_pty, cols, rows, xPixels, yPixels); Cols = cols; Rows = rows; }
        catch (Exception ex) { _log.Write($"session {Id} resize failed: {ex.GetType().Name}"); }
    }

    public async Task KillAsync(bool tree, TimeSpan? grace)
    {
        // A tree kill then ends what is left of the terminal's session (SessionEnding): the program's own tree walk misses
        // what its leader's death hands to init, and a job-control shell's command group.
        var (sid, groups) = tree ? SessionGroups() : (0, new HashSet<int>());
        try { await _pty.KillAsync(tree, grace).ConfigureAwait(false); }
        catch (Exception ex) { _log.Write($"session {Id} kill failed: {ex.GetType().Name}: {ex.Message}"); }
        HangUpSession(sid, groups);
    }

    /// <summary>
    /// The terminal's session and its groups, read before the kill: while the leader runs, the id is unambiguous. A leader
    /// reaped while they were read may have freed its pid, so that reading is not trusted.
    /// </summary>
    private (int Sid, HashSet<int> Groups) SessionGroups()
    {
        // A program of another computer has no process group here, and its number may be someone else's.
        if (Stdio || _stateful is not null || _pty.HasExited) return (0, []);
        try
        {
            var sid = _pty.Pid;
            var groups = SessionEnding.Groups(sid);
            return _pty.HasExited ? (0, []) : (sid, groups);
        }
        catch (Exception ex) { _log.Write($"session {Id} could not read its terminal's session: {ex.GetType().Name}"); return (0, []); }
    }

    /// <summary>Hangs up what is left of the terminal's session once the program's own kill has run (SessionEnding).</summary>
    private void HangUpSession(int sid, HashSet<int> before)
    {
        if (sid <= 0) return;
        try
        {
            var groups = SessionEnding.HangUp(sid, before);
            if (groups > 0) _log.Write($"session {Id}: hung up {groups} process group(s) of its terminal that outlived the kill");
        }
        catch (Exception ex) { _log.Write($"session {Id} could not hang up its terminal's session: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Ends the terminal (if it still runs) and forgets it.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _forget(this);
        _input.Writer.TryComplete();
        // Read on to the end from here, whatever the ring holds: on Windows closing a pseudoconsole waits until its output
        // has been read.
        lock (_lock) RoomMayBeMadeLocked();
        _closing.TrySetResult();
        _ = Task.Run(async () =>
        {
            // The session id is the leader's pid; it outlives the leader, so it finds the rest after the program's own kill.
            var (sid, groups) = SessionGroups();
            try
            {
                if (!_pty.HasExited) await _pty.KillAsync(entireProcessTree: true, grace: TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch { /* already gone */ }
            HangUpSession(sid, groups);
            try { _pty.Dispose(); } catch { }
            _log.Write($"session {Id} closed");
            Kick();
        });
    }

    public JsonObject Describe(bool withNote = false)
    {
        lock (_lock)
        {
            var described = new JsonObject
            {
                ["session"] = Id,
                ["pid"] = Pid,
                ["attached"] = _attached is not null,
                ["exited"] = _exited,
                ["exitCode"] = _exited ? _exitCode : null,
                ["end"] = _end,
                ["cols"] = Cols,
                ["rows"] = Rows,
                ["stdio"] = Stdio,
                ["noted"] = _note is not null,
                ["waiting"] = _roomMade is not null,
            };
            if (withNote)
            {
                described["note"] = _note;
                described["sent"] = _sentTo;
                if (_acks) described["acked"] = Math.Max(_storedTo, _takenTo);
            }
            return described;
        }
    }

    /// <summary>
    /// One stderr line of a stdio child: logged here (within <see cref="ErrorOutputAllowance"/>), and told to the holder
    /// (whose log is where people look). Not kept for a later holder: it is diagnostics, never the protocol stream.
    /// </summary>
    public void Stderr(string line)
    {
        string? logged;
        lock (_errorOutput) logged = _errorOutput.Take(line, DateTime.UtcNow);
        if (logged is not null) _log.Write($"session {Id} pid {Pid} stderr: {logged}");
        HostClient? client;
        lock (_lock) client = _ready ? _attached : null;
        if (client is not null)
            _ = client.TrySendAsync(PtyHostFrames.Control(new JsonObject { ["op"] = "stderr", ["session"] = Id, ["line"] = line }));
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (await ReadChunkAsync(buffer).ConfigureAwait(false)) Kick();
            lock (_lock) _readDone = true;
            Kick();
            await _closing.Task.ConfigureAwait(false);
            while (await _pty.ReaderStream.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The pseudoconsole closed under the read: the same end as EOF.
        }
        lock (_lock) _readDone = true;
        Kick();
    }

    /// <summary>One read, as far as the ring has room for it. False when that was the end of the output.</summary>
    private async Task<bool> ReadChunkAsync(byte[] buffer)
    {
        var may = await WhenRoomAsync(() => Closed ? buffer.Length : _room.MayRead(_end, _takenTo, _acks, buffer.Length)).ConfigureAwait(false);
        if (may == 0) return false;
        var n = await _pty.ReaderStream.ReadAsync(buffer.AsMemory(0, may)).ConfigureAwait(false);
        if (n <= 0) return false;
        if (await WhenRoomAsync(() => Closed || _room.Fits(_end, _takenTo, n) ? n : 0, () => KeepLocked(buffer, n)).ConfigureAwait(false) == 0) return false;
        // Here, not only when the quiet is looked at: a child that never stops writing pushes the program's
        // own last output out of the ring long before that.
        lock (_lock) return !_exited || ExitDrain.Left(TimeSpan.Zero, TimeSpan.Zero, _end - _endAtExit, mayFlood: true) is not null;
    }

    private bool Closed => Volatile.Read(ref _closed) == 1;

    /// <summary>
    /// Waits until <paramref name="room"/>, asked under the lock, is more than 0, and gives that. 0 when the end of the output was
    /// decided meanwhile.
    /// </summary>
    /// <param name="then">Done under the same lock as the answer.</param>
    private async Task<int> WhenRoomAsync(Func<int> room, Action? then = null)
    {
        while (true)
        {
            TimeSpan left;
            Task made;
            lock (_lock)
            {
                if (_readDone) return 0;
                if (room() is > 0 and var may)
                {
                    EndWaitLocked();
                    then?.Invoke();
                    return may;
                }
                if (_room.Hold() is not { } wait)
                {
                    _log.Write($"session {Id}: no output was taken for {_room.Limit.TotalSeconds:0} s; the program runs on and its oldest output is lost");
                    continue;
                }
                if (_roomMade is null) _waitingSince = _clock.GetTimestamp();
                _roomMade = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                made = _roomMade.Task;
                left = wait;
            }
            // A timer counts whole milliseconds: rounded up, or the last part of one is spent looking again and again.
            try { await made.WaitAsync(TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)), _clock).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private void KeepLocked(byte[] buffer, int n)
    {
        var at = (int)(_end % RingBytes);
        var first = Math.Min(n, RingBytes - at);
        Buffer.BlockCopy(buffer, 0, _ring, at, first);
        if (first < n) Buffer.BlockCopy(buffer, first, _ring, 0, n - first);
        _end += n;
        _lastOutputAt = _clock.GetTimestamp();
    }

    /// <summary>
    /// The time spent waiting for room says nothing about the terminal, which may have had output all along: it counts
    /// neither as quiet nor as time since the exit.
    /// </summary>
    private void EndWaitLocked()
    {
        if (_roomMade is null) return;
        _roomMade = null;
        var now = _clock.GetTimestamp();
        _lastOutputAt = now;
        if (_exited) _exitedAt += now - Math.Max(_waitingSince, _exitedAt);
    }

    private void RoomMayBeMadeLocked()
    {
        _room.Progress();
        _roomMade?.TrySetResult();
    }

    private void OnExited(object? sender, PtyExitedEventArgs? e)
    {
        lock (_lock)
        {
            if (_exited) return;
            _exited = true;
            _endAtExit = _end;
            _exitedAt = _clock.GetTimestamp();
            _exitCode = e?.ExitCode ?? _pty.ExitCode;
            _exitSignal = e?.ExitSignal ?? _pty.ExitSignal;
        }
        string leftOut;
        lock (_errorOutput) leftOut = _errorOutput.LeftOut();
        _log.Write($"session {Id} pid {Pid} exited ({_exitCode}{(_exitSignal != 0 ? $", signal {_exitSignal}" : "")}){(leftOut.Length > 0 ? $"; {leftOut}" : "")}");
        _ = Task.Run(EndOutputWhenQuietAsync);
        Kick();
    }

    /// <summary>
    /// The read normally reaches the end of the output once the child is gone. If a pseudoconsole keeps its pipe open, the
    /// exit is told when nothing more has come for a while (<see cref="ExitDrain"/>) rather than never.
    /// </summary>
    private async Task EndOutputWhenQuietAsync()
    {
        while (true)
        {
            TimeSpan? left;
            lock (_lock)
            {
                if (_readDone) return;
                // While the reader waits for room nothing is known about what the terminal still has.
                left = _roomMade is not null ? ExitDrain.Quiet : ExitDrain.Left(_clock.GetElapsedTime(Math.Max(_lastOutputAt, _exitedAt)),
                    _clock.GetElapsedTime(_exitedAt), _end - _endAtExit, mayFlood: true);
                if (left is null) _readDone = true;
            }
            if (left is not { } wait) break;
            await Task.Delay(wait, _clock).ConfigureAwait(false);
        }
        Kick();
    }

    /// <summary>
    /// Sends to the holder of attach <paramref name="attachNo"/>, until another takes its place. One loop per attach: a
    /// session server that has stopped reading keeps its own loop waiting, never the one of its successor.
    /// </summary>
    private async Task SendLoopAsync(HostClient client, long attachNo, ChannelReader<bool> kicks)
    {
        while (true)
        {
            while (true)
            {
                Task<bool> sent;
                long takenTo;
                lock (_lock)
                {
                    if (Volatile.Read(ref _closed) == 1 || _attachNo != attachNo || _attached != client) return;
                    var start = RingStart;
                    byte[]? frame = null;
                    byte[]? gap = null;
                    if (_sentTo < start)
                    {
                        gap = PtyHostFrames.Control(new JsonObject { ["op"] = "gap", ["session"] = Id, ["from"] = _sentTo, ["to"] = start });
                        _sentTo = start;
                    }
                    if (_sentTo < _end)
                    {
                        var count = (int)Math.Min(PtyHostProtocol.MaxOutputChunk, _end - _sentTo);
                        var chunk = new byte[count];
                        var at = (int)(_sentTo % RingBytes);
                        var first = Math.Min(count, RingBytes - at);
                        Buffer.BlockCopy(_ring, at, chunk, 0, first);
                        if (first < count) Buffer.BlockCopy(_ring, 0, chunk, first, count - first);
                        frame = PtyHostFrames.Output(Id, _sentTo, chunk);
                        _sentTo += count;
                    }
                    else if (_readDone && _exited && _exitToldTo != client)
                    {
                        _exitToldTo = client;
                        frame = PtyHostFrames.Control(new JsonObject
                        {
                            ["op"] = "exited", ["session"] = Id, ["exitCode"] = _exitCode, ["exitSignal"] = _exitSignal,
                        });
                    }
                    else if (gap is null)
                    {
                        break;
                    }
                    takenTo = _sentTo;
                    // Started under the lock, so it has its place in the client's line of writes: if this client attaches
                    // again, the reply to that comes after it and not before.
                    sent = client.TrySendAsync(gap is null ? frame! : frame is null ? gap : [.. gap, .. frame]);
                }
                if (!await sent.ConfigureAwait(false)) { DetachIf(client); return; }
                lock (_lock)
                {
                    // An attach while this was sent has said itself from where it wants the output.
                    // One that acknowledges says itself what it has taken.
                    if (_attachNo != attachNo || _acks || _takenTo == takenTo) continue;
                    _takenTo = takenTo;
                    RoomMayBeMadeLocked();
                }
            }
            await kicks.ReadAsync().ConfigureAwait(false);
        }
    }

    /// <summary>There may be something to send, or to stop sending for.</summary>
    private void Kick() => Volatile.Read(ref _kick).Writer.TryWrite(true);

    /// <summary>One place: a kick that finds another waiting is refused, and adds nothing.</summary>
    private static Channel<bool> NewKick() => Channel.CreateBounded<bool>(1);

    /// <summary>
    /// How long a write to the terminal may take before the host reads further for it all the same: one that does not go through
    /// may be waiting for exactly that.
    /// </summary>
    private static readonly TimeSpan InputWriteWait = TimeSpan.FromMilliseconds(50);

    private async Task InputLoopAsync()
    {
        try
        {
            var continues = false;
            await foreach (var data in _input.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (data.Length == 0)
                {
                    continues = false;
                    continue;
                }
                var pending = continues ? 0 : 1;
                // Once it is written, not when it arrives: the reader could be done with the little more it may read before the
                // program can have the input.
                void ReadFurther()
                {
                    if (Interlocked.Exchange(ref pending, 0) == 0) return;
                    lock (_lock)
                    {
                        _room.Input(_end);
                        _roomMade?.TrySetResult();
                    }
                }
                using (_clock.CreateTimer(CallbackGuard.ForTimer("pty input write wait", _log.Write, ReadFurther, _clock), null, InputWriteWait, Timeout.InfiniteTimeSpan))
                {
                    await _pty.WriterStream.WriteAsync(data).ConfigureAwait(false);
                    await _pty.WriterStream.FlushAsync().ConfigureAwait(false);
                }
                ReadFurther();
                continues = PtyHostProtocol.InputContinues(data.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log.Write($"session {Id} input ended: {ex.GetType().Name}");
        }
    }
}
