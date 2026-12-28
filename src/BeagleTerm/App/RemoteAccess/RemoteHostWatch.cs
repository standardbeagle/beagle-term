using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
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
/// <b>Attach, never set up.</b> The hosts are the ones the user already has — first the hosts this computer's
/// desktops run work on, which is where the desktop window's host rows come from, then recent connections,
/// saved connection profiles and the hosts with desktops of their own (<see cref="SavedHosts"/>) — and each is reached through the process's own bridge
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
    public const string RoutePrefix = SessionTransportRegistry.HostLinkPrefix;

    /// <summary>At most this many remote hosts are watched (most recently used first).</summary>
    public const int MaxHosts = 16;

    /// <summary>The daemon feature that says it keeps local-window acts from a remote window.</summary>
    public const string RemoteWindowFeature = "window.remote";

    /// <summary>Why a host is offline, in the fixed words of W3-contract.md §3.3; the phone words them.</summary>
    public const string WhyNotRunning = "not-running";
    public const string WhySignIn = "sign-in";
    public const string WhyTooOld = "too-old";
    public const string WhyUnreachable = "unreachable";
    /// <summary>The host answers and lacks something the session server needs; <c>setup</c> says what.</summary>
    public const string WhyNeedsSetup = "needs-setup";

    public const string StateConnecting = "connecting";
    public const string StateOnline = "online";
    public const string StateOffline = "offline";

    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RescanEvery = TimeSpan.FromMinutes(5);
    /// <summary>The budget of each RPC the attach makes after the bridge is up.</summary>
    internal static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(15);

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<HostCandidates>> _hosts;
    private readonly Func<TransportConfig, ISessionBridgeManager?> _managerFor;
    private readonly SessionTransportRegistry _registry;
    private readonly Action<ISessionBridge, string> _wire;
    private readonly Func<ISessionBridge, TransportConfig, Task> _announce;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Host> _watched = new(StringComparer.Ordinal);
    private ITimer? _rescan;
    private int _disposed;
    private int _scanning;
    // What the last read of the host list said, so `hosts:list` can tell "nothing configured" from "not read yet"
    // and "could not read". Guarded by _gate.
    private string _scanState = ScanPending;
    private int _candidateCount;
    private IReadOnlyList<string> _unread = [];
    private string? _lastLogged;

    /// <summary>The host list has not been read yet.</summary>
    public const string ScanPending = "pending";
    /// <summary>The host list was read (it may be empty: the user has no remote hosts).</summary>
    public const string ScanDone = "done";
    /// <summary>The host list could not be read at all.</summary>
    public const string ScanFailed = "failed";

    /// <summary>A source of the host list, as <c>hosts:list</c>'s <c>scan.unread</c> names it when it could not be read.</summary>
    public const string SourceDesktops = "desktops";

    /// <param name="hosts">The remote hosts the user has (<see cref="SavedHosts"/>); read at start and every rescan.</param>
    /// <remarks>Never deploys or connects for the read: the router's reader asks this computer's daemon and its own store.</remarks>
    /// <param name="managerFor">The bridge manager that serves a config (<see cref="BridgeManagerSet.ManagerFor"/>).</param>
    /// <param name="wire">Wires the router's notification forwarding onto a host's bridge under its route id.</param>
    /// <param name="announce">Declares the web host a (remote) window on a bridge and subscribes it (surfaces, posts, projects).</param>
    public RemoteHostWatch(MessageSender sender, Func<CancellationToken, Task<HostCandidates>> hosts,
        Func<TransportConfig, ISessionBridgeManager?> managerFor, SessionTransportRegistry registry,
        Action<ISessionBridge, string> wire, Func<ISessionBridge, TransportConfig, Task> announce, TimeProvider? time = null)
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
    /// The hosts recorded on desktops, in the order the window shows them: attached desktops (tabs) first, then
    /// detached ones; within a desktop its processes, then its attachments (inline terminals, agent chats). Each is a
    /// recorded source URI — the same field the window keys a process's host row by (<c>processConnectionKey</c>:
    /// a process that has not connected yet is keyed by the host it was recorded against) and the same record
    /// <see cref="DesktopShutdown"/> resolves a host from. A record on this computer has no URI and is skipped.
    /// </summary>
    public static IEnumerable<string> RecordedHostUris(IEnumerable<DesktopSnapshot> desktops)
    {
        foreach (var d in desktops.OrderBy(d => d.DetachedAt is null ? 0 : 1).ThenBy(d => d.SortOrder))
        {
            foreach (var p in d.Processes.OrderBy(p => p.SortOrder))
                if (p.SourceKind is not "local" && !string.IsNullOrWhiteSpace(p.SourceUri)) yield return p.SourceUri;
            foreach (var a in d.Attachments ?? [])
                if (a.SourceKind is not "local" && !string.IsNullOrWhiteSpace(a.SourceUri)) yield return a.SourceUri;
        }
    }

    /// <summary>
    /// The remote hosts the user already has: the hosts this computer's desktops run work on
    /// (<see cref="RecordedHostUris"/> — what the desktop window lists in its host rows), then recent connections,
    /// then saved profiles, then <paramref name="remembered"/>: the hosts that had desktops of their own when the window
    /// last listed them (<see cref="RememberedHosts"/>), which no other source names. Only hosts with a session server of their own (WSL, SSH workspace) — never this
    /// computer, never a transport with no daemon. One per connection key, at most <see cref="MaxHosts"/>. A record
    /// that does not parse is skipped. <paramref name="unread"/> names a source that could not be read.
    /// </summary>
    public static HostCandidates SavedHosts(IEnumerable<string?> desktopUris, IEnumerable<string?> recentUris,
        IEnumerable<ConnectionProfile> profiles, IReadOnlyList<string>? unread = null, IEnumerable<string>? remembered = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hosts = new List<TransportConfig>();
        bool Add(TransportConfig? config)
        {
            if (hosts.Count >= MaxHosts || config is null || config.ServedByLocalDaemon) return false;
            if (config.ConnectionKey is not { Length: > 0 } key || !seen.Add(key)) return false;
            hosts.Add(config);
            return true;
        }
        int AddUris(IEnumerable<string?> uris)
        {
            var added = 0;
            foreach (var uri in uris)
            {
                if (string.IsNullOrWhiteSpace(uri)) continue;
                try { if (Add(TransportConfig.Parse(uri))) added++; }
                catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException) { }
            }
            return added;
        }
        var fromDesktops = AddUris(desktopUris);
        var fromRecent = AddUris(recentUris);
        var fromProfiles = 0;
        foreach (var profile in profiles)
        {
            try { if (Add(TransportConfigProfileFactory.FromProfile(profile))) fromProfiles++; }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException) { }
        }
        var fromRemembered = AddUris(remembered ?? []);
        return new HostCandidates(hosts, fromDesktops, fromRecent, fromProfiles, unread ?? [], fromRemembered);
    }

    /// <summary>The offline word for a failed attach. Walks the inner exceptions: managers wrap.</summary>
    internal static string WhyOf(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is RefusedHost refused) return refused.Why;
            if (e is ConnectionFailedException { Reason: ConnectionFailureReason.DaemonNotRunning }) return WhyNotRunning;
            if (e is ConnectionFailedException { Reason: ConnectionFailureReason.AuthFailed }) return WhySignIn;
            if (e is ConnectionFailedException { Reason: ConnectionFailureReason.HostSetupNeeded }) return WhyNeedsSetup;
        }
        return WhyUnreachable;
    }

    /// <summary>What the host lacks, composed by <see cref="HostSetup"/>: safe to show, never host output.</summary>
    internal static string? SetupOf(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is ConnectionFailedException { Setup: { } setup })
                return setup.Command is null ? $"{setup.Reason}. {setup.Advice}" : $"{setup.Reason}. Run there: {setup.Command}";
        return null;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register("hosts:list", HandleListAsync);

    /// <summary>Reads the host list and starts a loop for each host; reads it again every <see cref="RescanEvery"/>.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        DiagnosticLog.Log("[RemoteHostWatch] started (attach-only)");
        _ = Task.Run(RescanAsync);
        _rescan = _time.CreateTimer(_ => _ = Task.Run(RescanAsync), null, RescanEvery, RescanEvery);
    }

    private Task HandleListAsync(JsonElement payload)
    {
        ReplyScope.ForMethod(_sender, "hosts:list", RequestIds.From(payload)).Result(ListPayload());
        return Task.CompletedTask;
    }

    /// <summary>
    /// <c>hosts:list</c> / <c>hosts:changed</c>: every watched host, and <c>scan</c> — whether the host list has been
    /// read (<see cref="ScanPending"/>, <see cref="ScanDone"/>, <see cref="ScanFailed"/>), how many hosts it named,
    /// and which sources could not be read. An empty <c>hosts</c> with <c>scan.state: "done"</c> and
    /// <c>candidates: 0</c> means the user has no remote hosts; the same empty list while pending or failed does not.
    /// </summary>
    internal Dictionary<string, object?> ListPayload() => new(StringComparer.Ordinal)
    {
        ["hosts"] = Snapshot(),
        ["scan"] = ScanSnapshot(),
    };

    /// <summary>The last read of the host list (see <see cref="ListPayload"/>).</summary>
    public Dictionary<string, object?> ScanSnapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["state"] = _scanState,
                ["candidates"] = _candidateCount,
                ["unread"] = _unread.ToArray(),
            };
        }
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
                ["setup"] = h.State == StateOffline ? h.Setup : null,
            }).ToList();
        }
    }

    private async Task RescanAsync()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        // One read at a time: a slow read (this computer's daemon starting) must not stack a second one behind it.
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try { await RescanOnceAsync().ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticLog.Log($"[RemoteHostWatch] rescan failed: {ex.GetType().Name}"); }
        finally { Volatile.Write(ref _scanning, 0); }
    }

    private async Task RescanOnceAsync()
    {
        HostCandidates found;
        try { found = await _hosts(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[RemoteHostWatch] reading the saved hosts failed: {ex.GetType().Name}");
            bool first;
            lock (_gate)
            {
                // A list read before stays watched; only a watch that never read one says it failed.
                first = _scanState == ScanPending;
                if (first) _scanState = ScanFailed;
            }
            if (first) Publish();
            return;
        }
        if (Volatile.Read(ref _disposed) == 1) return;
        LogCandidates(found);

        var hosts = found.Hosts;
        var changed = false;
        var started = new List<Host>();
        lock (_gate)
        {
            if (_scanState != ScanDone || _candidateCount != hosts.Count || !_unread.SequenceEqual(found.Unread)) changed = true;
            _scanState = ScanDone;
            _candidateCount = hosts.Count;
            _unread = found.Unread;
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

    /// <summary>
    /// The candidate list, by connection key only (never an address beyond it, never a credential), when it differs
    /// from the last one logged — so a quiet 5-minute rescan is not a log line, and an empty list still is one.
    /// </summary>
    private void LogCandidates(HostCandidates found)
    {
        var keys = string.Join(", ", found.Hosts.Select(h => h.ConnectionKey));
        var unread = found.Unread.Count > 0 ? $"; could not read: {string.Join(", ", found.Unread)}" : "";
        var line = found.Hosts.Count == 0
            ? $"no remote hosts on this computer's desktops, in recent connections, in saved profiles or remembered{unread}"
            : $"{found.Hosts.Count} candidate(s) (desktops {found.FromDesktops}, recent {found.FromRecent}, profiles {found.FromProfiles}, remembered {found.FromRemembered}): {keys}{unread}";
        lock (_gate)
        {
            if (line == _lastLogged) return;
            _lastLogged = line;
        }
        DiagnosticLog.Log($"[RemoteHostWatch] {line}");
    }

    private async Task RunAsync(Host host, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            ISessionBridge? bridge = null;
            var why = WhyUnreachable;
            string? setup = null;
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
                setup = SetupOf(ex);
                // Once per cause, not once per retry: the same line every five minutes for a day says nothing new.
                if (host.State != StateOffline || host.Why != why || host.Setup != setup)
                    DiagnosticLog.Log($"[RemoteHostWatch] {host.RouteId}: offline ({why}{(setup is null ? "" : ": " + setup)}): {ex.GetType().Name}");
            }

            if (bridge is null)
            {
                // A daemon too old for a remote window will not change until someone replaces it at the computer.
                failures = why == WhyTooOld ? int.MaxValue : Math.Min(failures, 64) + 1;
                SetState(host, StateOffline, why, setup);
                if (!await DelayAsync(BackoffFor(failures), ct).ConfigureAwait(false)) break;
                continue;
            }

            failures = 0;
            DiagnosticLog.Log($"[RemoteHostWatch] {host.RouteId}: attached");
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
        await _announce(bridge, host.Config).ConfigureAwait(false);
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

    private void SetState(Host host, string state, string? why, string? setup = null)
    {
        lock (_gate)
        {
            if (!_watched.TryGetValue(host.RouteId, out var current) || !ReferenceEquals(current, host)) return;
            if (host.State == state && host.Why == why && host.Setup == setup) return;
            host.State = state;
            host.Setup = setup;
            host.Why = why;
        }
        Publish();
    }

    /// <summary><c>hosts:changed {hosts}</c>: the whole list, every time (a phone replaces its copy).</summary>
    private void Publish()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        try { _sender.Send("hosts:changed", ListPayload()); }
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
        public string? Setup { get; set; }
        public string? ComputerName { get; set; }
    }
}

/// <summary>
/// The remote hosts the web host should watch (<see cref="RemoteHostWatch.SavedHosts"/>), with how many each source
/// contributed and which sources could not be read — for the watch's log and <c>hosts:list</c>'s <c>scan</c>.
/// </summary>
internal sealed record HostCandidates(
    IReadOnlyList<TransportConfig> Hosts, int FromDesktops, int FromRecent, int FromProfiles, IReadOnlyList<string> Unread,
    int FromRemembered = 0);
