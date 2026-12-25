using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>What a connection holds one of the server's places as.</summary>
internal enum PlaceKind
{
    /// <summary>Connected, and has not said yet what it is.</summary>
    Arriving,
    /// <summary>
    /// Has only asked how the server is, or told it to stop, to upgrade or to end an earlier connection. That works on a
    /// full server too: a stop that is refused is followed by a kill, and the state is not saved.
    /// </summary>
    Upkeep,
    /// <summary>A window of the user's.</summary>
    Window,
    /// <summary>A program that asks for something and goes (<c>bctl</c>, its MCP server).</summary>
    Call,
    /// <summary>A program that stays: it waits for something, watches a terminal, feeds one, or holds a machine.</summary>
    Wait,
    /// <summary>Gone: it holds nothing.</summary>
    Left,
}

/// <summary>Why a request gets no place: which kind is full, and how many there are of it.</summary>
internal sealed record NoPlace(PlaceKind Kind, int Limit)
{
    /// <summary><c>data.reason</c> of the refusal. <c>bctl</c> reads it (exit 75).</summary>
    public const string Reason = "server-full";

    public string Message => Kind switch
    {
        PlaceKind.Window => $"The session server is full: {Limit} windows are connected, the most it takes. Nothing was done.",
        PlaceKind.Wait => $"The session server is full: {Limit} programs are already waiting on it, the most it takes. Nothing was done; what you wait for goes on.",
        PlaceKind.Upkeep => $"The session server is full: {Limit} connections are asking about its state, the most it takes. Nothing was done; try again in a moment.",
        _ => $"The session server is full: {Limit} programs are connected, the most it takes (BEAGLE_MAX_CLIENTS). Nothing was done; try again in a moment.",
    };

    public object Data => new { reason = Reason, kind = Kind.ToString().ToLowerInvariant(), limit = Limit };
}

/// <summary>
/// The places for connections, counted by what each connection is, so that one kind can never use up another's:
/// a window is refused only by other windows, and a program that waits never takes the place of one that asks.
///
/// <para>
/// There was one count of 16 for everybody. Agents that waited on long runs (<c>bctl op wait</c>) filled it, and the
/// server then refused the next <c>bctl</c> and would have refused the user's window alike.
/// </para>
/// <para>
/// What a connection is shows only in its first request, so a new one is <see cref="PlaceKind.Arriving"/> until then.
/// Those have places of their own; with none left the server stops accepting until one is free
/// (<see cref="ArriveAsync"/>), and the next connection waits in the socket's queue instead of being refused.
/// One that says nothing within <see cref="ArrivingFor"/> is counted as a program.
/// </para>
/// <para>A connection that says it is a window gets a window's place and no authority (<see cref="ServerClient.IsWindow"/>).</para>
/// Model: tests/Statewalk/models/checked/client-places.kdl.
/// </summary>
internal sealed class ClientPlaces
{
    internal const int MaxWindows = 32;
    internal const int MaxWaits = 64;
    internal const int DefaultMaxCalls = 32;
    internal const int MaxArriving = 32;
    internal const int MaxUpkeep = 32;

    /// <summary>How long a connection may be silent before it is counted as a program.</summary>
    internal static readonly TimeSpan ArrivingFor = TimeSpan.FromSeconds(10);

    /// <summary>The parameter a window's backend adds to its first request: <c>place: "window"</c>.</summary>
    internal const string Param = "place";

    // Requests that are answered when something happens, or that keep the connection for as long as something lasts. Any
    // other request that says how long it may wait (waitMs), that lasts as long as its connection (whileConnected), or that is
    // done when a terminal is ready for it (whenReady) is one too.
    private static readonly HashSet<string> Waits = new(StringComparer.Ordinal)
    {
        "operation.wait", "operation.subscribe", "events.subscribe", "surface.waitEvent", "process.waitActivity",
        "notice.waitAction", "post.wait", "msg.waitFor", "msg.lock", "browser.watch", "process.watch",
        "process.createReadonly", "serve.waitListening",
    };

    private static readonly HashSet<string> UpkeepMethods = new(StringComparer.Ordinal)
    {
        "health", ServerCapabilities.Method, "server.shutdown", SessionServer.UpgradeMethod, SessionServer.ClientSupersedeMethod,
    };

    private readonly Lock _gate = new();
    private readonly int[] _held = new int[(int)PlaceKind.Left];
    private readonly SemaphoreSlim _arriving = new(MaxArriving, MaxArriving);
    private readonly TimeProvider _time;

    public ClientPlaces(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>
    /// How many programs may be connected to ask for something. Read fresh each time (a request that needs a place is
    /// not a hot path), so a test can set <c>BEAGLE_MAX_CLIENTS</c> per case.
    /// </summary>
    internal static int MaxCalls =>
        int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_MAX_CLIENTS"), out var configured) && configured > 0
            ? configured : DefaultMaxCalls;

    private static int LimitOf(PlaceKind kind) => kind switch
    {
        PlaceKind.Window => MaxWindows,
        PlaceKind.Wait => MaxWaits,
        PlaceKind.Upkeep => MaxUpkeep,
        _ => MaxCalls,
    };

    /// <summary>Waits until there is room for one more connection that has not said what it is. Call before accepting.</summary>
    public Task ArriveAsync(CancellationToken ct) => _arriving.WaitAsync(ct);

    /// <summary>Gives back a room taken with <see cref="ArriveAsync"/> that no connection used.</summary>
    public void NobodyArrived() => _arriving.Release();

    /// <summary>
    /// The place of a connection just accepted, in the room <see cref="ArriveAsync"/> took.
    /// <paramref name="refused"/> runs when it stays silent and there is no place for it as a program.
    /// </summary>
    public Place Enter(Action<NoPlace> refused)
    {
        lock (_gate) _held[(int)PlaceKind.Arriving]++;
        return new Place(this, refused);
    }

    /// <summary>How many connections hold a place of each kind (<c>health</c>).</summary>
    public object Snapshot()
    {
        lock (_gate)
            return new
            {
                windows = _held[(int)PlaceKind.Window], maxWindows = MaxWindows,
                calls = _held[(int)PlaceKind.Call], maxCalls = MaxCalls,
                waits = _held[(int)PlaceKind.Wait], maxWaits = MaxWaits,
                arriving = _held[(int)PlaceKind.Arriving], upkeep = _held[(int)PlaceKind.Upkeep],
            };
    }

    internal int Held(PlaceKind kind)
    {
        lock (_gate) return _held[(int)kind];
    }

    internal static bool IsWait(JsonRpcRequest request) =>
        Waits.Contains(request.Method)
        || request.GetParam("whileConnected") is { ValueKind: JsonValueKind.True }
        || request.GetParam("whenReady") is { ValueKind: JsonValueKind.True }
        || request.GetParam("waitMs") is { ValueKind: JsonValueKind.Number } ms && ms.TryGetDouble(out var wait) && wait > 0;

    private static bool SaysWindow(JsonRpcRequest request) =>
        request.GetStringParam(Param) == "window"
        || request.GetParam("window") is { ValueKind: JsonValueKind.True }
            && ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param)) is null;

    /// <summary>One connection's place. Dispose gives it back.</summary>
    internal sealed class Place : IDisposable
    {
        private readonly ClientPlaces _all;
        private readonly Action<NoPlace> _refused;
        private readonly ITimer _silent;
        private PlaceKind _kind = PlaceKind.Arriving;
        private bool _window;

        internal Place(ClientPlaces all, Action<NoPlace> refused)
        {
            _all = all;
            _refused = refused;
            _silent = all._time.CreateTimer(CallbackGuard.ForTimer("client place", m => ServerLog.Log(m), Silent), null, ArrivingFor, Timeout.InfiniteTimeSpan);
        }

        public PlaceKind Kind { get { lock (_all._gate) return _kind; } }

        /// <summary>
        /// Gives the connection the place <paramref name="request"/> needs. Null: it has one, serve the request.
        /// Otherwise the request is not to be served; a connection that has no place yet (<see cref="PlaceKind.Arriving"/>)
        /// is to be closed, one that has keeps it.
        /// </summary>
        public NoPlace? For(JsonRpcRequest request, bool authenticated)
        {
            lock (_all._gate)
            {
                if (_kind is PlaceKind.Window or PlaceKind.Left) return null;
                if (!_window) _window = SaysWindow(request);
                // Which place it gets is settled from the key on. Until then only `auth` and `health` are served.
                if (!authenticated || request.Method == "auth") return null;
                if (_window)
                {
                    // A program's place it already has will do for a window that says so late.
                    var none = Move(PlaceKind.Window);
                    return _kind is PlaceKind.Arriving or PlaceKind.Upkeep ? none : null;
                }
                if (UpkeepMethods.Contains(request.Method)) return _kind == PlaceKind.Arriving ? Move(PlaceKind.Upkeep) : null;
                // Once a waiter, always one: between two waits it asks little, and going back could find its place taken.
                if (_kind == PlaceKind.Wait) return null;
                if (IsWait(request)) return Move(PlaceKind.Wait);
                return _kind == PlaceKind.Call ? null : Move(PlaceKind.Call);
            }
        }

        private void Silent()
        {
            NoPlace? none;
            lock (_all._gate)
            {
                if (_kind != PlaceKind.Arriving) return;
                none = Move(_window ? PlaceKind.Window : PlaceKind.Call);
            }
            if (none is not null) _refused(none);
        }

        // Under the gate. The place it had is given back only with the new one in hand.
        private NoPlace? Move(PlaceKind to)
        {
            var limit = LimitOf(to);
            if (_all._held[(int)to] >= limit) return new NoPlace(to, limit);
            Leave();
            _all._held[(int)to]++;
            _kind = to;
            return null;
        }

        private void Leave()
        {
            _all._held[(int)_kind]--;
            if (_kind != PlaceKind.Arriving) return;
            _silent.Dispose();
            _all._arriving.Release();
        }

        public void Dispose()
        {
            lock (_all._gate)
            {
                if (_kind == PlaceKind.Left) return;
                Leave();
                _kind = PlaceKind.Left;
            }
        }
    }
}
