using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's one registry of session managers: who exists (<see cref="Managers"/>), which
/// reattach key names which manager (the index), which client holds which managers, and the
/// per-key lock that makes "judge a manager, then act on it" atomic against every other actor.
///
/// <para>
/// These four used to be loose dictionaries mutated from four places — <c>sm.connect</c> /
/// <c>sm.stop</c> / <c>sm.disconnect</c> / the <c>sm.exec</c> takeover in <c>SmRpcHandler</c>,
/// disconnect cleanup in <c>PsRpcHandler</c>, the client-default create path, and the
/// abandonment sweep in <c>SessionServer</c> — with the key lock acquired by hand at five sites,
/// two of which skipped the "is this gate still the current one" re-check. A stop holding a gate
/// that had been retired and replaced ran beside the connect holding the replacement, and its
/// transcript delete could land after that connect had bound the transcript. Here the lock can
/// only be taken one way (<see cref="EnterKeyLockAsync"/> / <see cref="TryWithKeyLock"/>), and
/// both always re-check; removal by value lives in one place (<see cref="TryRemove"/>).
/// </para>
/// <para>
/// <see cref="Managers"/> stays a <see cref="ConcurrentDictionary{TKey,TValue}"/> because the
/// handlers that only LOOK managers up (process, session, runtime) take one. Nothing outside this
/// class adds to or removes from it.
/// </para>
/// </summary>
internal sealed class SessionManagerRegistry
{
    /// <summary>The URI a local <c>sm.connect</c> that names none is indexed under.</summary>
    public const string LocalConnectionUri = "local://localhost";

    // Reattach index: a namespaced reattach key -> a live session-manager id. Keys are prefixed by
    // kind ("key:" for a client-supplied sessionKey, "uri:" for a connectionUri) so a client cannot
    // pass sessionKey="ssh://host" and collide with a URI-keyed slot. See IndexKeyFor.
    private readonly ConcurrentDictionary<string, string> _index;
    private readonly ConcurrentDictionary<string, HashSet<string>> _clientSessions;
    // Per-key lock. An entry exists while something holds or waits on it, and while a manager is
    // indexed under the key; a lease retires it once neither is true (KeyLock.Dispose).
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new(StringComparer.Ordinal);

    /// <param name="managers">Storage, injectable so a test can observe it. Null: a fresh one.</param>
    /// <param name="clientSessions">Client id -> the ids of the managers it holds.</param>
    /// <param name="reattachIndex">Namespaced reattach key -> manager id.</param>
    public SessionManagerRegistry(
        ConcurrentDictionary<string, SessionManagerInstance>? managers = null,
        ConcurrentDictionary<string, HashSet<string>>? clientSessions = null,
        ConcurrentDictionary<string, string>? reattachIndex = null)
    {
        Managers = managers ?? new ConcurrentDictionary<string, SessionManagerInstance>();
        _clientSessions = clientSessions ?? new ConcurrentDictionary<string, HashSet<string>>();
        _index = reattachIndex ?? new ConcurrentDictionary<string, string>();
    }

    /// <summary>Every live manager by id. Read-only for everyone but this class.</summary>
    public ConcurrentDictionary<string, SessionManagerInstance> Managers { get; }

    /// <summary>
    /// The reattach key <c>sm.connect</c> publishes a manager under, and the one its stop and
    /// its console transcript are keyed by. The only place the namespacing is written.
    /// </summary>
    public static string IndexKeyFor(string? sessionKey, string? connectionUri)
        => !string.IsNullOrEmpty(sessionKey)
            ? SessionKeyPrefix + sessionKey
            : "uri:" + (string.IsNullOrEmpty(connectionUri) ? LocalConnectionUri : connectionUri);

    private const string SessionKeyPrefix = "key:";

    /// <summary>
    /// The client-supplied session key an index key was built from (<see cref="IndexKeyFor"/>'s
    /// inverse), or null for a URI-keyed slot or no key at all. It is what a client presents to
    /// <c>sm.connect</c> to reach the same manager again — the identity <c>sm.attach</c> hands an
    /// adopting window so its reload comes back to the shell it adopted.
    /// </summary>
    public static string? SessionKeyOf(string? indexKey)
        => indexKey is not null && indexKey.StartsWith(SessionKeyPrefix, StringComparison.Ordinal)
            && indexKey.Length > SessionKeyPrefix.Length
            ? indexKey[SessionKeyPrefix.Length..]
            : null;

    /// <summary>
    /// The key a manager's lock is taken under: its reattach key, so a connect, a stop and the
    /// sweep for one key exclude each other; or, for a manager published under none (a client's
    /// default), one of its own, so a takeover and the sweep still cannot interleave on it.
    /// </summary>
    public static string LockKeyOf(SessionManagerInstance sm) => sm.IndexKey ?? "id:" + sm.Id;

    public bool TryGet(string id, [MaybeNullWhen(false)] out SessionManagerInstance sm)
        => Managers.TryGetValue(id, out sm);

    /// <summary>The manager published under <paramref name="indexKey"/>, if it still exists.</summary>
    public bool TryGetIndexed(string indexKey, [MaybeNullWhen(false)] out SessionManagerInstance sm)
    {
        sm = null;
        return _index.TryGetValue(indexKey, out var id) && Managers.TryGetValue(id, out sm);
    }

    /// <summary>Whether <paramref name="indexKey"/> currently names <paramref name="id"/>.</summary>
    public bool IsIndexedAs(string indexKey, string id)
        => _index.TryGetValue(indexKey, out var current) && current == id;

    /// <summary>The reattach key a live manager was published under, or null. For dispatch ordering.</summary>
    public string? IndexKeyOf(string managerId)
        => Managers.TryGetValue(managerId, out var sm) ? sm.IndexKey : null;

    /// <summary>
    /// Registers a manager built by <c>sm.connect</c>: by id, under its reattach key, and in its
    /// client's set. The caller holds the key's lock. False (nothing changed) when the id is taken.
    /// </summary>
    public bool TryPublish(SessionManagerInstance sm, string indexKey, string clientId)
    {
        if (!Managers.TryAdd(sm.Id, sm)) return false;
        _index[indexKey] = sm.Id;
        AddToClient(clientId, sm.Id);
        return true;
    }

    /// <summary>Registers a client's default manager (no reattach key). False when the id is taken.</summary>
    public bool TryAddUnindexed(SessionManagerInstance sm) => Managers.TryAdd(sm.Id, sm);

    public void AddToClient(string clientId, string id)
    {
        var sessions = _clientSessions.GetOrAdd(clientId, _ => new HashSet<string>());
        lock (sessions) { sessions.Add(id); }
    }

    /// <summary>Drops <paramref name="id"/> from a client's set, and the set itself once empty.</summary>
    public void RemoveFromClient(string clientId, string id)
    {
        if (!_clientSessions.TryGetValue(clientId, out var sessions)) return;
        lock (sessions)
        {
            sessions.Remove(id);
            if (sessions.Count == 0)
                _clientSessions.TryRemove(new KeyValuePair<string, HashSet<string>>(clientId, sessions));
        }
    }

    /// <summary>A snapshot of the ids <paramref name="clientId"/> holds.</summary>
    public string[] ClientSessionIds(string clientId)
    {
        if (!_clientSessions.TryGetValue(clientId, out var sessions)) return [];
        lock (sessions) { return sessions.ToArray(); }
    }

    /// <summary>Removes and returns a disconnected client's set, for its cleanup to walk once.</summary>
    public string[]? TakeClientSessions(string clientId)
    {
        if (!_clientSessions.TryRemove(clientId, out var sessions)) return null;
        lock (sessions) { return sessions.ToArray(); }
    }

    /// <summary>
    /// Forgets <paramref name="sm"/> — by VALUE everywhere: a replacement registered under the
    /// same id, or published under the same key, is never touched. An unconditional index removal
    /// orphaned a fresh manager rebound to the key, so the next reconnect built a third runspace.
    /// Does not dispose. True when this call removed it.
    /// </summary>
    public bool TryRemove(SessionManagerInstance sm)
    {
        if (!Managers.TryRemove(new KeyValuePair<string, SessionManagerInstance>(sm.Id, sm)))
            return false;
        if (sm.IndexKey is { } indexKey)
            _index.TryRemove(new KeyValuePair<string, string>(indexKey, sm.Id));
        foreach (var sessions in _clientSessions.Values)
            lock (sessions) sessions.Remove(sm.Id);
        return true;
    }

    /// <summary>Forgets every manager (server dispose, after it has disposed them).</summary>
    public void Clear()
    {
        Managers.Clear();
        _index.Clear();
        _clientSessions.Clear();
    }

    /// <summary>
    /// Acquires <paramref name="key"/>'s lock — the lock <c>sm.connect</c>'s check-build-publish,
    /// <c>sm.stop</c>, <c>sm.disconnect</c>, an <c>sm.exec</c> takeover and the abandonment sweep
    /// all take, so none of them can judge a manager and act on it while another changes who
    /// holds it. Dispose the lease to release it.
    /// </summary>
    public async Task<KeyLock> EnterKeyLockAsync(string key, CancellationToken ct)
    {
        // A lock can be retired between GetOrAdd and acquiring it. Holding a retired one would let
        // this caller run beside one that took the replacement — the race the lock exists to
        // prevent — so every acquisition re-checks that it is still current.
        while (true)
        {
            var gate = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            if (_keyLocks.TryGetValue(key, out var current) && ReferenceEquals(current, gate))
                return new KeyLock(this, key, gate);
            gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> under <paramref name="key"/>'s lock if it is free right now;
    /// false without running it when it is held — a connect, a stop or a takeover for the key is
    /// in flight. For the abandonment sweep, which must not judge a manager detached and then
    /// dispose it after a reconnect has claimed it, and must not wait on one either.
    /// </summary>
    public bool TryWithKeyLock(string key, Action action)
    {
        var gate = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0)) return false;
        using var lease = new KeyLock(this, key, gate);
        // Retired between GetOrAdd and Wait: not the key's lock. Report it busy; the caller
        // (the sweep) comes back on its next pass.
        if (!_keyLocks.TryGetValue(key, out var current) || !ReferenceEquals(current, gate))
            return false;
        action();
        return true;
    }

    /// <summary>
    /// Drops <paramref name="key"/>'s lock once nothing needs it: nobody holds it and no manager
    /// is indexed under the key. Without this the map kept one semaphore per key the daemon had
    /// ever seen — every desktop ever opened, every missing key a stop was ever asked about.
    ///
    /// <para>
    /// Dropped, not disposed: a <see cref="SemaphoreSlim"/> whose <c>AvailableWaitHandle</c> was
    /// never touched owns nothing unmanaged, and a late waiter may still hold a reference — it
    /// acquires, sees the lock is no longer current, and retries (<see cref="EnterKeyLockAsync"/>).
    /// </para>
    /// </summary>
    private void TryRetire(string key, SemaphoreSlim gate)
    {
        if (_index.ContainsKey(key)) return;
        if (!_keyLocks.TryGetValue(key, out var current) || !ReferenceEquals(current, gate)) return;
        if (!gate.Wait(0)) return; // someone holds it, or is about to; they retire it after
        try
        {
            if (!_index.ContainsKey(key))
                _keyLocks.TryRemove(new KeyValuePair<string, SemaphoreSlim>(key, gate));
        }
        finally { gate.Release(); }
    }

    /// <summary>How many key locks exist. Test seam.</summary>
    internal int KeyLockCount => _keyLocks.Count;

    /// <summary>The key-lock map itself. Test seam.</summary>
    internal ConcurrentDictionary<string, SemaphoreSlim> KeyLocksForTest => _keyLocks;

    /// <summary>The reattach index itself. Test seam.</summary>
    internal ConcurrentDictionary<string, string> ReattachIndexForTest => _index;

    /// <summary>
    /// A held key lock. <see cref="Release"/> lets the key go early (idempotent) — a stop does,
    /// once its manager refuses new work, so a connect for the key is answered "stopping" at once
    /// rather than waiting out the stop. <see cref="Dispose"/> releases if still held, then
    /// retires the lock if nothing needs it any more.
    /// </summary>
    internal sealed class KeyLock : IDisposable
    {
        private readonly SessionManagerRegistry _owner;
        private readonly string _key;
        private readonly SemaphoreSlim _gate;
        private int _released;
        private int _disposed;

        internal KeyLock(SessionManagerRegistry owner, string key, SemaphoreSlim gate)
        {
            _owner = owner;
            _key = key;
            _gate = gate;
        }

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _gate.Release();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Release();
            _owner.TryRetire(_key, _gate);
        }
    }
}
