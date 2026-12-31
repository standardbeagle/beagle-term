using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Secrets;

/// <summary>
/// A secret a connected host may have by its scopes and does not have yet, because the user has not said yes to it there.
/// <paramref name="Denied"/>: they said no; otherwise nobody has answered since <paramref name="Since"/>.
/// <paramref name="Ask"/> names the last question about it: a new question has a new one.
/// </summary>
internal sealed record SecretWaiting(string ConnectionKey, string Name, bool Denied, DateTimeOffset Since, string Ask);

/// <summary>
/// Lends the user's secrets to every host this window is connected to (docs/design/secrets/SPEC.md
/// §5.2). The vault lives in the LOCAL daemon; the bridges to remote daemons live here, in the GUI
/// backend — so this is the one place that can carry a lease from one to the other.
/// </summary>
/// <remarks>
/// <para>
/// Each send is the whole answer for that host (<c>replace: true</c>), so a secret whose scope no
/// longer covers the host, or that was deleted, is forgotten there by the same message that renews
/// the rest. Which secret MAY go where is the local daemon's (<c>secret.leasesFor</c> applies it).
/// </para>
/// <para>
/// Consent (SPEC §6.2) is the one decision made here, because the user is here: a secret that reaches
/// a host only through <c>hosts:*</c> is lent after the user says so. "Allow on this host" writes a
/// <c>host:</c> scope (policy again, the vault's); "Allow once" lends it over this connection; "Deny"
/// is remembered until the app exits; no answer lends nothing and asks on the next connect. A secret
/// whose scopes name the host (or <c>local</c>) is never asked about — the user already decided.
/// </para>
/// <para>
/// The local daemon is never lent to: it leases its own <c>local</c> secrets from its vault. While
/// the window is closed nothing is renewed, and a remote host keeps what it holds until the lease
/// expires — which is the point of a lease.
/// </para>
/// </remarks>
internal sealed class SecretBroker : IDisposable
{
    /// <summary>Renewal well inside the daemon's default 12h lease.</summary>
    internal static readonly TimeSpan RenewEvery = TimeSpan.FromHours(4);

    /// <summary>This computer's own session server.</summary>
    private static readonly string LocalKey = new LocalTransportConfig().ConnectionKey!;

    private readonly Func<CancellationToken, Task<ISessionBridge>> _vault;
    private readonly ISecretConsentAsker? _asker;
    private readonly ConcurrentDictionary<ISessionBridge, string> _hosts = new(ReferenceEqualityComparer.Instance);
    /// <summary>"Allow once": names lent over one connection (bridge) only.</summary>
    private readonly ConcurrentDictionary<ISessionBridge, ConcurrentDictionary<string, byte>> _allowedOnce = new(ReferenceEqualityComparer.Instance);
    /// <summary>"Deny": (connection key, name), until the app exits.</summary>
    private readonly ConcurrentDictionary<(string Key, string Name), byte> _denied = new(DeniedComparer.Instance);
    /// <summary>Hosts with a question on screen, so a renewal does not ask it twice.</summary>
    private readonly ConcurrentDictionary<string, object> _asking = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _renew;
    private readonly EventSubscriptionTracker _tracker = new();
    /// <summary>Each remote bridge's subscriptions: its end, and its host's store requests (<see cref="SecretStoreRelay"/>).</summary>
    private readonly ConcurrentDictionary<ISessionBridge, IDisposable[]> _watching = new(ReferenceEqualityComparer.Instance);
    private readonly SecretStoreRelay? _relay;
    /// <summary>The local bridges whose <c>secret.vaultChanged</c> is heard.</summary>
    private readonly ConcurrentDictionary<ISessionBridge, byte> _vaults = new(ReferenceEqualityComparer.Instance);
    /// <summary>One lend at a time per host: an answer read before a vault change must not arrive after the one read behind it.</summary>
    private readonly ConditionalWeakTable<ISessionBridge, SemaphoreSlim> _lending = new();
    /// <summary>Per host, what its last lend held back: the question may be gone from the screen, this stays.</summary>
    private readonly Dictionary<string, (ISessionBridge Bridge, Dictionary<string, (DateTimeOffset Since, string Ask)> Names)> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _waitingGate = new();
    private int _disposed;

    /// <summary>Told the whole list each time it may have changed, in order.</summary>
    internal Action<IReadOnlyList<SecretWaiting>>? WaitingChanged { get; set; }

    public SecretBroker(Func<CancellationToken, Task<ISessionBridge>> vaultBridge, ISecretConsentAsker? asker = null)
    {
        _vault = vaultBridge;
        _asker = asker;
        if (asker is not null) _relay = new SecretStoreRelay(vaultBridge, asker, () => RefreshAllAsync());
        _renew = new Timer(_ => _ = RefreshAllAsync(), null, RenewEvery, RenewEvery);
    }

    /// <summary>How many remote bridges are being lent to (diagnostics, tests).</summary>
    internal int HostCount => _hosts.Count;

    /// <summary>The bridges being lent to and their connection keys (usage aggregation).</summary>
    internal IReadOnlyList<(ISessionBridge Bridge, string ConnectionKey)> Hosts =>
        _hosts.Select(h => (h.Key, h.Value)).ToList();

    /// <summary>The last lend finished (tests wait on it instead of on a clock).</summary>
    internal Task LastLend { get; private set; } = Task.CompletedTask;

    /// <summary>The last consent question and what was done with its answer (tests).</summary>
    internal Task LastConsent { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// A bridge to a session server is up. Idempotent per bridge object — a reconnect builds a new
    /// bridge, and that one is lent to afresh. Never throws, never blocks the caller.
    /// </summary>
    public void OnBridgeConnected(ISessionBridge bridge, TransportConfig config)
    {
        var key = config.ConnectionKey;
        // A config the local daemon serves (psremote://) rides the local bridge, which is not a host to lend to.
        if (string.IsNullOrEmpty(key)) return;
        if (config.ServedByLocalDaemon || string.Equals(key, LocalKey, StringComparison.OrdinalIgnoreCase))
        {
            // What changed while this bridge was not there was announced to nobody.
            if (WatchVault(bridge)) _ = RefreshAllAsync();
            return;
        }
        if (!_hosts.TryAdd(bridge, key)) return;
        // Lost or closed, this bridge never comes back: a reconnect is a new one.
        EventHandler<TransportDisconnectedEventArgs> onLost = (_, _) => Forget(bridge);
        EventHandler onClosed = (_, _) => Forget(bridge);
        List<IDisposable> watch =
        [
            _tracker.Track(() => bridge.Disconnected += onLost, () => bridge.Disconnected -= onLost),
            _tracker.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed),
        ];
        if (_relay is { } relay)
        {
            EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) => relay.OnNotification(bridge, key, e.Method, e.Params);
            watch.Add(_tracker.Track(
                () => bridge.NotificationReceived += onNotification,
                () => bridge.NotificationReceived -= onNotification));
        }
        _watching[bridge] = [.. watch];
        LastLend = LendAsync(bridge, key, CancellationToken.None);
    }

    /// <summary>
    /// This window is connected to a host (<see cref="HostLinks"/>), with or without a tab on it. For this computer's
    /// session server that is enough to hear it: a terminal there may ask while every tab here is on another host.
    /// </summary>
    public void OnHostLinked(ISessionBridge bridge, string? hostId)
    {
        if (hostId == SessionTransportRegistry.HostLinkPrefix + LocalKey) OnBridgeConnected(bridge, new LocalTransportConfig());
    }

    /// <summary>The vault changed: every connected host gets its new answer.</summary>
    public Task RefreshAllAsync(CancellationToken ct = default) =>
        LastLend = Task.WhenAll(_hosts.ToArray().Select(h => LendAsync(h.Key, h.Value, ct)));

    /// <summary>
    /// Hears that the vault changed by another way than this window (<c>bctl secret</c> on this computer), so that the
    /// hosts follow at once and not at the next renewal, and what a terminal on this computer asks the user.
    /// </summary>
    private bool WatchVault(ISessionBridge vault)
    {
        if (Volatile.Read(ref _disposed) == 1 || !_vaults.TryAdd(vault, 0)) return false;
        EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) =>
        {
            if (e.Method == "secret.vaultChanged") _ = RefreshAllAsync();
            // A terminal on this computer asked for a change: the user is asked here, as for a host's.
            else _relay?.OnNotification(vault, LocalKey, e.Method, e.Params, ownVault: true);
        };
        _tracker.Track(() => vault.NotificationReceived += onNotification, () => vault.NotificationReceived -= onNotification);
        return true;
    }

    /// <summary>Every secret held back from a connected host until the user answers.</summary>
    internal IReadOnlyList<SecretWaiting> Waiting
    {
        get { lock (_waitingGate) return WaitingLocked(); }
    }

    private List<SecretWaiting> WaitingLocked() =>
        _waiting.SelectMany(h => h.Value.Names.Select(n => new SecretWaiting(h.Key, n.Key, _denied.ContainsKey((h.Key, n.Key)), n.Value.Since, n.Value.Ask)))
            .OrderBy(w => w.ConnectionKey, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Name, StringComparer.Ordinal).ToList();

    /// <summary>Says the list again, for a page that has just opened.</summary>
    internal void AnnounceWaiting()
    {
        // Under the gate, so that an older list is never sent after a newer one. The callback only queues.
        lock (_waitingGate) WaitingChanged?.Invoke(WaitingLocked());
    }

    private void SetWaiting(ISessionBridge bridge, string connectionKey, IReadOnlyCollection<string> names)
    {
        lock (_waitingGate)
        {
            // A lend that answered just as its bridge ended: Forget has been, or will be, here after _hosts lost it.
            if (!_hosts.ContainsKey(bridge)) return;
            var before = _waiting.TryGetValue(connectionKey, out var held) ? held.Names : null;
            if (names.Count == 0) _waiting.Remove(connectionKey);
            else
            {
                var fresh = (DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"));
                _waiting[connectionKey] = (bridge, names.ToDictionary(n => n,
                    n => before is not null && before.TryGetValue(n, out var known) ? known : fresh, StringComparer.Ordinal));
            }
        }
        AnnounceWaiting();
    }

    /// <summary>A question about these goes on screen: one the user cleared from the Inbox was another.</summary>
    private void MarkAsked(string connectionKey, IReadOnlyList<string> names)
    {
        lock (_waitingGate)
        {
            if (!_waiting.TryGetValue(connectionKey, out var held)) return;
            var ask = Guid.NewGuid().ToString("N");
            foreach (var name in names)
                if (held.Names.TryGetValue(name, out var known)) held.Names[name] = (known.Since, ask);
        }
        AnnounceWaiting();
    }

    /// <summary>
    /// The user wants the question again: about <paramref name="name"/> (also one they denied), or about everything this
    /// host waits for. Lends nothing by itself. False: the host cannot be reached, so nothing was asked.
    /// </summary>
    internal async Task<bool> AskAgainAsync(string connectionKey, string? name, CancellationToken ct = default)
    {
        ISessionBridge bridge;
        lock (_waitingGate)
        {
            if (!_waiting.TryGetValue(connectionKey, out var held)) return false;
            bridge = held.Bridge;
        }
        var wasDenied = name is not null && _denied.TryRemove((connectionKey, name), out _);
        if (await LendAsync(bridge, connectionKey, ct)) return true;
        // Nothing was asked, so the "no" still stands.
        if (wasDenied)
        {
            _denied[(connectionKey, name!)] = 0;
            AnnounceWaiting();
        }
        return false;
    }

    private readonly record struct Offered(JsonElement Lease, string Name, bool ByWildcard);

    /// <returns>Whether the host has its new answer.</returns>
    private async Task<bool> LendAsync(ISessionBridge bridge, string connectionKey, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) == 1) return false;
        var turn = _lending.GetValue(bridge, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            JsonRpcResponse answer;
            try
            {
                var vault = await _vault(ct);
                // The vault's daemon was replaced, and this lend is the first to see the new one: the other hosts follow too.
                if (WatchVault(vault))
                    foreach (var (other, otherKey) in _hosts.ToArray())
                        if (!ReferenceEquals(other, bridge)) _ = LendAsync(other, otherKey, ct);
                answer = await vault.SendRequestAsync("secret.leasesFor", new { connectionKey }, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The vault's daemon is away, not the host: the host stays, and is lent to when the vault is back.
                DiagnosticLog.Log($"[SecretBroker] the vault did not answer for {connectionKey}: {ex.GetType().Name}");
                return false;
            }
            if (answer.Error is { } vaultError)
            {
                // An older local daemon (MethodNotFound) or no vault on this computer: nothing to lend.
                DiagnosticLog.Log($"[SecretBroker] no leases for {connectionKey}: {vaultError.Code}");
                return false;
            }
            var offered = Parse(answer.Result);
            var once = _allowedOnce.TryGetValue(bridge, out var o) ? o : null;
            var lendable = new List<JsonElement>();
            var unresolved = new List<string>();
            var withheld = new List<string>();
            foreach (var offer in offered)
            {
                if (!offer.ByWildcard || once?.ContainsKey(offer.Name) == true) lendable.Add(offer.Lease);
                else
                {
                    withheld.Add(offer.Name);
                    if (!_denied.ContainsKey((connectionKey, offer.Name))) unresolved.Add(offer.Name);
                }
            }

            var lent = await bridge.SendRequestAsync("secret.lease", new { leases = lendable, replace = true }, ct);
            if (lent.Error is { } hostError)
            {
                // A host running a build from before secrets: it keeps nothing, which is the safe failure.
                DiagnosticLog.Log($"[SecretBroker] {connectionKey} did not take leases: {hostError.Code}");
                return false;
            }
            DiagnosticLog.Log($"[SecretBroker] lent {lendable.Count} secret(s) to {connectionKey}; {unresolved.Count} await consent");
            SetWaiting(bridge, connectionKey, withheld);

            if (unresolved.Count > 0 && _asker is not null && _asking.TryAdd(connectionKey, unresolved))
                LastConsent = AskAndApplyAsync(bridge, connectionKey, unresolved);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The host's bridge cannot carry a request, so it is gone; the reconnect that replaces it is
            // wired (and lent to) as a new bridge. Never the exception's message: it may quote params.
            Forget(bridge);
            DiagnosticLog.Log($"[SecretBroker] lending to {connectionKey} failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task AskAndApplyAsync(ISessionBridge bridge, string connectionKey, IReadOnlyList<string> names)
    {
        // Only this question's own mark: once it is released, the next question for the host may hold one.
        void Answered() => _asking.TryRemove(new KeyValuePair<string, object>(connectionKey, names));
        try
        {
            MarkAsked(connectionKey, names);
            var answer = await _asker!.AskAsync(connectionKey, names, CancellationToken.None);
            DiagnosticLog.Log($"[SecretBroker] consent for {names.Count} secret(s) on {connectionKey}: {answer}");
            switch (answer)
            {
                case SecretConsentAnswer.AllowHost:
                    // The answer is recorded: what the re-lend finds still open for this host is another question. Not when it
                    // could not be recorded, or the same question would come straight back.
                    if (await AddHostScopeAsync(connectionKey, names)) Answered();
                    // Policy changed: every connection to this host (and the vault's own `local`) re-lends.
                    await RefreshAllAsync();
                    break;
                case SecretConsentAnswer.AllowOnce:
                    var once = _allowedOnce.GetOrAdd(bridge, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
                    foreach (var name in names) once[name] = 0;
                    Answered();
                    if (_hosts.ContainsKey(bridge)) await LendAsync(bridge, connectionKey, CancellationToken.None);
                    break;
                case SecretConsentAnswer.Deny:
                    foreach (var name in names) _denied[(connectionKey, name)] = 0;
                    AnnounceWaiting();
                    break;
                case SecretConsentAnswer.NotNow:
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[SecretBroker] consent for {connectionKey} failed: {ex.GetType().Name}");
        }
        finally
        {
            Answered();
        }
    }

    /// <summary>"Allow on this host": each secret gains <c>host:&lt;key&gt;</c>, keeping its other scopes.</summary>
    /// <returns>Whether the vault took it for every one of them.</returns>
    private async Task<bool> AddHostScopeAsync(string connectionKey, IReadOnlyList<string> names)
    {
        var vault = await _vault(CancellationToken.None);
        var list = await vault.SendRequestAsync("secret.list", new { }, CancellationToken.None);
        if (list.Error is not null || list.Result is not { } result
            || !result.TryGetProperty("secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Array) return false;
        var scope = "host:" + connectionKey;
        var all = true;
        foreach (var secret in secrets.EnumerateArray())
        {
            var name = secret.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (name is null || !names.Contains(name, StringComparer.Ordinal)) continue;
            var scopes = secret.TryGetProperty("scopes", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToList()
                : [];
            if (scopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) continue;
            scopes.Add(scope);
            var updated = await vault.SendRequestAsync("secret.update", new { name, scopes }, CancellationToken.None);
            if (updated.Error is { } e)
            {
                all = false;
                DiagnosticLog.Log($"[SecretBroker] could not add a host scope to a secret: {e.Code}");
            }
        }
        return all;
    }

    private static List<Offered> Parse(JsonElement? result)
    {
        var offered = new List<Offered>();
        if (result is not { } r || !r.TryGetProperty("leases", out var leases) || leases.ValueKind != JsonValueKind.Array)
            return offered;
        foreach (var lease in leases.EnumerateArray())
        {
            var name = lease.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (name is null) continue;
            var byWildcard = lease.TryGetProperty("byWildcard", out var w) && w.ValueKind == JsonValueKind.True;
            offered.Add(new Offered(lease, name, byWildcard));
        }
        return offered;
    }

    private void Forget(ISessionBridge bridge)
    {
        _hosts.TryRemove(bridge, out _);
        if (_watching.TryRemove(bridge, out var watch)) foreach (var w in watch) w.Dispose();
        _allowedOnce.TryRemove(bridge, out _);
        bool dropped;
        lock (_waitingGate)
        {
            // A reconnect may have answered for this host already: that list is the newer bridge's.
            dropped = _waiting.FirstOrDefault(h => ReferenceEquals(h.Value.Bridge, bridge)).Key is { } key && _waiting.Remove(key);
        }
        if (dropped) AnnounceWaiting();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _renew.Dispose();
        _tracker.Dispose();
        _watching.Clear();
        _hosts.Clear();
        _allowedOnce.Clear();
    }

    private sealed class DeniedComparer : IEqualityComparer<(string Key, string Name)>
    {
        public static readonly DeniedComparer Instance = new();
        public bool Equals((string Key, string Name) x, (string Key, string Name) y) =>
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Name, y.Name, StringComparison.Ordinal);
        public int GetHashCode((string Key, string Name) v) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(v.Key), StringComparer.Ordinal.GetHashCode(v.Name));
    }
}
