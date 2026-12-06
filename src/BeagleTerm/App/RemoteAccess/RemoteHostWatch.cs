using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// The web host's view of the user's REMOTE hosts, for paired devices (docs/design/web-client/W3-contract.md
/// §3.3, §3.5). A phone with no desktop window open used to see this computer's daemon only, while most of the
/// user's agents run on WSL and SSH hosts.
///
/// <para>
/// <b>Attach, never set up.</b> The hosts are the ones the user already has — saved connection profiles and
/// recent connections (<see cref="SavedHosts"/>) — and each is reached through the process's own bridge
/// managers, which the web host restricts to <see cref="RemoteConnectPolicy.AttachOnly"/> at start. This class
/// also refuses any manager that is not attach-only, so no path through it can deploy, start a daemon, take a
/// deploy lock, ask a replace-server question or prompt for a credential. A host with nothing running, or a
/// key that wants a passphrase, is reported offline with a word (<see cref="WhyNotRunning"/>,
/// <see cref="WhySignIn"/>, …) and the phone says "open BeagleTerm on your computer to connect".
/// </para>
/// <para>
/// <b>A host is addressed like a session manager.</b> Each attached host is registered under a route id
/// (<see cref="RouteIdFor"/>, <c>host:&lt;connection key&gt;</c>) in the router's registry, so every observe read
/// and respond answer a device sends with <c>sessionManagerId: "host:…"</c> reaches that host's daemon through
/// the handlers that already exist (<see cref="SessionManagerBridgeResolver.RouteFor"/>), and every push from it
/// is stamped with that id as <c>sessionId</c> (<see cref="BridgeNotificationRouter"/>). The route id is never a
/// session manager on the daemon: nothing here sends <c>sm.connect</c>, and the registry never elects a remote
/// id as the default, so a request that names no host still goes to this computer.
/// </para>
/// <para>
/// <b>As the user's remote window.</b> Before anything else the daemon must say it honours remote windows
/// (<see cref="RemoteWindowFeature"/> in <c>server.capabilities</c>) — an older one would take the relay for the
/// user's LOCAL window. Only then does the web host declare itself (<c>window: true, remote: true</c>) and
/// subscribe to surfaces, posts and projects, as it does on the local daemon. The device's scopes are the web
/// host's to enforce (<c>DeviceGate</c>); the remote daemon knows nothing about devices.
/// </para>
/// <para>
/// <b>Lifetime.</b> One loop per host: attach; on failure wait (<see cref="BackoffFor"/>: 5 s doubling to a
/// 5 min cap) and try again; once attached, wait for the bridge to go, then retire the route (the host's rows
/// are dropped on the phone when <c>hosts:changed</c> says it is offline) and start over. The host list is
/// read again every <see cref="RescanEvery"/>, bounded to <see cref="MaxHosts"/>.
/// </para>
/// </summary>
internal sealed class RemoteHostWatch : IMessageHandler, IDisposable
{
    /// <summary>The prefix of every route id. A daemon-minted session manager id never starts with it.</summary>
    public const string RoutePrefix = "host:";

    /// <summary>At most this many remote hosts are watched (most recently used first).</summary>
    public const int MaxHosts = 16;

    /// <summary>The daemon feature that says it keeps local-window acts from a remote window.</summary>
    public const string RemoteWindowFeature = "window.remote";

    /// <summary>Why a host is offline, in the fixed words of W3-contract.md §3.3; the phone words them.</summary>
    public const string WhyNotRunning = "not-running";
    public const string WhySignIn = "sign-in";
    public const string WhyTooOld = "too-old";
    public const string WhyUnreachable = "unreachable";

    public const string StateConnecting = "connecting";
    public const string StateOnline = "online";
    public const string StateOffline = "offline";

    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RescanEvery = TimeSpan.FromMinutes(5);
    /// <summary>The budget of each RPC the attach makes after the bridge is up.</summary>
    internal static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);

    private readonly MessageSender _sender;
    private readonly Func<IReadOnlyList<TransportConfig>> _hosts;
    private readonly Func<TransportConfig, ISessionBridgeManager?> _managerFor;
    private readonly SessionTransportRegistry _registry;
    private readonly Action<ISessionBridge, string> _wire;
    private readonly Func<ISessionBridge, Task> _announce;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Host> _watched = new(StringComparer.Ordinal);
    private ITimer? _rescan;
    private int _disposed;

    /// <param name="hosts">The remote hosts the user has (<see cref="SavedHosts"/>); read at start and every rescan.</param>
    /// <param name="managerFor">The bridge manager that serves a config (<see cref="BridgeManagerSet.ManagerFor"/>).</param>
    /// <param name="wire">Wires the router's notification forwarding onto a host's bridge under its route id.</param>
    /// <param name="announce">Declares the web host a (remote) window on a bridge and subscribes it (surfaces, posts, projects).</param>
    public RemoteHostWatch(MessageSender sender, Func<IReadOnlyList<TransportConfig>> hosts,
        Func<TransportConfig, ISessionBridgeManager?> managerFor, SessionTransportRegistry registry,
        Action<ISessionBridge, string> wire, Func<ISessionBridge, Task> announce, TimeProvider? time = null)
    {
        _sender = sender;
        _hosts = hosts;
        _managerFor = managerFor;
        _registry = registry;
        _wire = wire;
        _announce = announce;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The id a device addresses <paramref name="config"/>'s host by.</summary>
    public static string RouteIdFor(TransportConfig config) => RoutePrefix + config.ConnectionKey;

    /// <summary>How long to wait before attempt <paramref name="failures"/> + 1: 5 s, 10 s, 20 s … capped at 5 min.</summary>
    internal static TimeSpan BackoffFor(int failures)
    {
        if (failures <= 1) return FirstRetry;
        if (failures >= 8) return MaxRetry;
        var delay = FirstRetry * Math.Pow(2, failures - 1);
        return delay < MaxRetry ? delay : MaxRetry;
    }

    /// <summary>
    /// The remote hosts the user already has, most recently used first: recent connections, then saved profiles.
    /// Only hosts with a session server of their own (WSL, SSH workspace) — never this computer, never a
    /// transport with no daemon. One per connection key, at most <see cref="MaxHosts"/>. A record that does not
    /// parse is skipped.
    /// </summary>
    public static IReadOnlyList<TransportConfig> SavedHosts(IEnumerable<string?> recentUris, IEnumerable<ConnectionProfile> profiles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hosts = new List<TransportConfig>();
        void Add(TransportConfig? config)
        {
            if (hosts.Count >= MaxHosts || config is null || config.ServedByLocalDaemon) return;
            if (config.ConnectionKey is not { Length: > 0 } key || !seen.Add(key)) return;
            hosts.Add(config);
        }
        foreach (var uri in recentUris)
        {
            if (string.IsNullOrWhiteSpace(uri)) continue;
            try { Add(TransportConfig.Parse(uri)); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException) { }
        }
        foreach (var profile in profiles)
        {
            try { Add(TransportConfigProfileFactory.FromProfile(profile)); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException) { }
        }
        return hosts;
    }

    /// <summary>The offline word for a failed attach. Walks the inner exceptions: managers wrap.</summary>
    internal static string WhyOf(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is RefusedHost refused) return refused.Why;
            if (e is ConnectionFailedException { Reason: ConnectionFailureReason.DaemonNotRunning }) return WhyNotRunning;
            if (e is ConnectionFailedException { Reason: ConnectionFailureReason.AuthFailed }) return WhySignIn;
        }
        return WhyUnreachable;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register("hosts:list", HandleListAsync);

    /// <summary>Reads the host list and starts a loop for each host; reads it again every <see cref="RescanEvery"/>.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        Rescan();
        _rescan = _time.CreateTimer(_ => Rescan(), null, RescanEvery, RescanEvery);
    }

    private Task HandleListAsync(JsonElement payload)
    {
        ReplyScope.ForMethod(_sender, "hosts:list", RequestIds.From(payload))
            .Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["hosts"] = Snapshot() });
        return Task.CompletedTask;
    }

    /// <summary>Every watched host as a device is told it (W3-contract.md §3.3): no address beyond the key, no credential.</summary>
    public IReadOnlyList<Dictionary<string, object?>> Snapshot()
    {
        lock (_gate)
        {
            return _watched.Values.OrderBy(h => h.Order).Select(h => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionManagerId"] = h.RouteId,
                ["connectionKey"] = h.Config.ConnectionKey,
                ["hostLabel"] = h.Config.HostLabel,
                ["computerName"] = h.ComputerName,
                ["state"] = h.State,
                ["why"] = h.State == StateOffline ? h.Why : null,
            }).ToList();
        }
    }

    private void Rescan()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        IReadOnlyList<TransportConfig> hosts;
        try { hosts = _hosts(); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[RemoteHostWatch] reading the saved hosts failed: {ex.GetType().Name}");
            return;
        }

        var changed = false;
        var started = new List<Host>();
        lock (_gate)
        {
            var wanted = hosts.Take(MaxHosts).ToList();
            var keys = wanted.Select(RouteIdFor).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _watched.Values.Where(h => !keys.Contains(h.RouteId)).ToList())
            {
                _watched.Remove(gone.RouteId);
                gone.Cts.Cancel();
                changed = true;
            }
            var order = 0;
            foreach (var config in wanted)
            {
                var id = RouteIdFor(config);
                if (_watched.TryGetValue(id, out var existing))
                {
                    existing.Order = order++;
                    continue;
                }
                var host = new Host(config, id, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token)) { Order = order++ };
                _watched[id] = host;
                started.Add(host);
                changed = true;
            }
        }
        foreach (var host in started)
            host.Loop = Task.Run(() => RunAsync(host, host.Cts.Token));
        if (changed) Publish();
    }

    private async Task RunAsync(Host host, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            ISessionBridge? bridge = null;
            var why = WhyUnreachable;
            try
            {
                bridge = await AttachAsync(host, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                why = WhyOf(ex);
                DiagnosticLog.Log($"[RemoteHostWatch] {host.RouteId}: offline ({why}): {ex.GetType().Name}");
            }

            if (bridge is null)
            {
                // A daemon too old for a remote window will not change until someone replaces it at the computer.
                failures = why == WhyTooOld ? int.MaxValue : Math.Min(failures, 64) + 1;
                SetState(host, StateOffline, why);
                if (!await DelayAsync(BackoffFor(failures), ct).ConfigureAwait(false)) break;
                continue;
            }

            failures = 0;
            SetState(host, StateOnline, null);
            await WaitForDropAsync(host, bridge, ct).ConfigureAwait(false);
            Retire(host);
            if (ct.IsCancellationRequested) break;
            SetState(host, StateOffline, WhyUnreachable);
            if (!await DelayAsync(FirstRetry, ct).ConfigureAwait(false)) break;
        }
        Retire(host);
    }

    /// <summary>
    /// One attach: an attach-only manager's bridge, the daemon's word that it honours remote windows, its name,
    /// then the route, the forwarding and the window subscriptions. Throws when the host cannot be shown.
    /// </summary>
    private async Task<ISessionBridge> AttachAsync(Host host, CancellationToken ct)
    {
        var manager = _managerFor(host.Config) ?? throw new RefusedHost(WhyUnreachable, "no bridge manager serves this host");
        // The one rule this class exists to keep: it never connects through a manager that may set a host up.
        if (manager.ConnectPolicy != RemoteConnectPolicy.AttachOnly)
            throw new RefusedHost(WhyUnreachable, "the bridge manager is not attach-only");

        var bridge = await manager.GetOrCreateBridgeAsync(host.Config, ct).ConfigureAwait(false);

        // Before any window declaration: a daemon that does not know `remote` would take one as the LOCAL window.
        var capabilities = await bridge.SendRequestAsync("server.capabilities", null, ct)
            .WaitAsync(RequestBudget, _time, ct).ConfigureAwait(false);
        if (capabilities.IsError || !HasFeature(capabilities.Result, RemoteWindowFeature))
        {
            manager.RemoveBridge(host.Config);
            throw new RefusedHost(WhyTooOld, "the host's session server does not declare window.remote");
        }

        string? reportedName = null;
        try
        {
            var health = await bridge.SendRequestAsync("health", null, ct).WaitAsync(RequestBudget, _time, ct).ConfigureAwait(false);
            if (!health.IsError && health.Result is { ValueKind: JsonValueKind.Object } h
                && h.TryGetProperty("hostName", out var n) && n.ValueKind == JsonValueKind.String)
                reportedName = n.GetString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The name is a nicety: a host that does not say is named by its config.
        }
        lock (_gate) host.ComputerName = host.Config.ComputerNameFor(reportedName);

        _registry.Register(host.RouteId, host.Config);
        _wire(bridge, host.RouteId);
        await _announce(bridge).ConfigureAwait(false);
        return bridge;
    }

    private static bool HasFeature(JsonElement? result, string feature) =>
        result is { ValueKind: JsonValueKind.Object } r
        && r.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array
        && features.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == feature);

    /// <summary>Returns when the host's bridge has gone (disconnected, closed, or no longer the manager's live one) or on cancel.</summary>
    private async Task WaitForDropAsync(Host host, ISessionBridge bridge, CancellationToken ct)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<TransportDisconnectedEventArgs> onDisconnected = (_, _) => dropped.TrySetResult();
        EventHandler onClosed = (_, _) => dropped.TrySetResult();
        // The bridge outlives nothing here, but it is the transport's long-lived object: track the pair.
        using var tracker = new EventSubscriptionTracker(msg => DiagnosticLog.Log(msg));
        tracker.Track(() => bridge.Disconnected += onDisconnected, () => bridge.Disconnected -= onDisconnected);
        tracker.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed);
        using var cancel = ct.Register(() => dropped.TrySetResult());

        // A drop that landed before the subscriptions: the manager no longer reports this bridge as its live one.
        var manager = _managerFor(host.Config);
        if (manager is { CanReportConnectedBridge: true } && !ReferenceEquals(manager.TryGetConnectedBridge(host.Config), bridge))
            dropped.TrySetResult();

        await dropped.Task.ConfigureAwait(false);
        DiagnosticLog.Log($"[RemoteHostWatch] {host.RouteId}: bridge gone{(ct.IsCancellationRequested ? " (stopping)" : "")}");
    }

    /// <summary>The host's route leaves the registry: requests naming it stop routing there, its forwarding is forgotten.</summary>
    private void Retire(Host host)
    {
        if (_registry.TryGet(host.RouteId, out _)) _registry.Unregister(host.RouteId);
    }

    private void SetState(Host host, string state, string? why)
    {
        lock (_gate)
        {
            if (!_watched.TryGetValue(host.RouteId, out var current) || !ReferenceEquals(current, host)) return;
            if (host.State == state && host.Why == why) return;
            host.State = state;
            host.Why = why;
        }
        Publish();
    }

    /// <summary><c>hosts:changed {hosts}</c>: the whole list, every time (a phone replaces its copy).</summary>
    private void Publish()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        try { _sender.Send("hosts:changed", new Dictionary<string, object?>(StringComparer.Ordinal) { ["hosts"] = Snapshot() }); }
        catch (Exception ex) { DiagnosticLog.Log($"[RemoteHostWatch] hosts:changed failed: {ex.GetType().Name}"); }
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _rescan?.Dispose();
        _stop.Cancel();
        List<Host> hosts;
        lock (_gate)
        {
            hosts = [.. _watched.Values];
            _watched.Clear();
        }
        foreach (var host in hosts) Retire(host);
        _stop.Dispose();
    }

    /// <summary>A host this class chose not to show, with the word the phone is told.</summary>
    private sealed class RefusedHost(string why, string detail) : Exception(detail)
    {
        public string Why { get; } = why;
    }

    private sealed class Host(TransportConfig config, string routeId, CancellationTokenSource cts)
    {
        public TransportConfig Config { get; } = config;
        public string RouteId { get; } = routeId;
        public CancellationTokenSource Cts { get; } = cts;
        public Task? Loop { get; set; }
        public int Order { get; set; }
        public string State { get; set; } = StateConnecting;
        public string? Why { get; set; }
        public string? ComputerName { get; set; }
    }
}
