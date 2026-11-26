namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The secrets THIS daemon currently holds, in memory only (SPEC §5.2). Every daemon has one; on a
/// remote host it is the only place a secret exists, and it is never written to disk — a restart
/// forgets everything, on purpose. The local daemon fills its own from its vault.
/// </summary>
/// <remarks>
/// <para>
/// Process-wide (<see cref="Process"/>): a lease is a fact about this daemon process, and the two
/// consumers that need it — <see cref="PtyEnvironment.Build"/> for a new terminal and the output
/// redactor in <see cref="PtyOutputPump"/> — sit far below any handler that could be handed an
/// instance. Tests construct their own.
/// </para>
/// <para>
/// A secret is never placed in this process's own environment: ps-bash keeps every shell variable
/// there and every runspace of the process shares it (SPEC §5.4), so that would hand one session's
/// secret to every other.
/// </para>
/// </remarks>
internal sealed class SecretLeaseCache
{
    public static SecretLeaseCache Process { get; } = new();

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private Dictionary<string, SecretLease> _leases = new(StringComparer.Ordinal);
    private RedactionSet _redaction = RedactionSet.Empty;
    private long _version;

    public SecretLeaseCache(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The patterns output is redacted with; a new instance whenever the held values change.</summary>
    public RedactionSet Redaction
    {
        get
        {
            lock (_gate)
            {
                PruneLocked();
                return _redaction;
            }
        }
    }

    /// <summary>
    /// Takes <paramref name="leases"/>. With <paramref name="replace"/>, what this daemon held before
    /// and is not in the set is forgotten — what a broker sends when it knows the whole answer.
    /// </summary>
    public void Lease(IEnumerable<SecretLease> leases, bool replace)
    {
        lock (_gate)
        {
            var next = replace
                ? new Dictionary<string, SecretLease>(StringComparer.Ordinal)
                : new Dictionary<string, SecretLease>(_leases, StringComparer.Ordinal);
            foreach (var lease in leases) next[lease.Name] = lease;
            _leases = next;
            PruneLocked(force: true);
        }
    }

    /// <summary>Forgets the named secrets, or every one with null. Returns how many were held.</summary>
    public int Revoke(IReadOnlyCollection<string>? names)
    {
        lock (_gate)
        {
            int removed;
            if (names is null)
            {
                removed = _leases.Count;
                _leases = new Dictionary<string, SecretLease>(StringComparer.Ordinal);
            }
            else
            {
                var next = new Dictionary<string, SecretLease>(_leases, StringComparer.Ordinal);
                removed = names.Count(next.Remove);
                _leases = next;
            }
            PruneLocked(force: true);
            return removed;
        }
    }

    /// <summary>
    /// What a new terminal on this host starts with: every unexpired <c>auto</c> secret, by its
    /// environment name.
    /// </summary>
    public IReadOnlyDictionary<string, string> AutoEnvironment()
    {
        lock (_gate)
        {
            PruneLocked();
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var lease in _leases.Values)
                if (lease.Delivery == SecretDelivery.Auto) env[lease.EnvName] = lease.Value;
            return env;
        }
    }

    /// <summary>What is held, for <c>secret.status</c>: names and expiry, never values.</summary>
    /// <summary>
    /// The held leases for <paramref name="names"/>, each matched by secret name or else by the
    /// variable it is set as, and the names nothing held matches. One lookup for every caller that
    /// resolves names (<c>secret.resolve</c>, <c>process.spawn {secrets}</c>).
    /// </summary>
    public (IReadOnlyList<SecretLease> Found, IReadOnlyList<string> Missing) Resolve(IEnumerable<string> names)
    {
        var held = Snapshot();
        var found = new List<SecretLease>();
        var missing = new List<string>();
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            var lease = held.FirstOrDefault(l => l.Name == name) ?? held.FirstOrDefault(l => l.EnvName == name);
            if (lease is null) missing.Add(name); else found.Add(lease);
        }
        return (found, missing);
    }

    /// <summary>
    /// <see cref="Snapshot"/> with a number that changes whenever the held set does (a lease, a
    /// revocation, an expiry), so a session runspace re-reads it only then.
    /// </summary>
    public (long Version, IReadOnlyList<SecretLease> Held) VersionedSnapshot()
    {
        lock (_gate)
        {
            PruneLocked();
            return (_version, _leases.Values.OrderBy(l => l.Name, StringComparer.Ordinal).ToList());
        }
    }

    public IReadOnlyList<SecretLease> Snapshot()
    {
        lock (_gate)
        {
            PruneLocked();
            return _leases.Values.OrderBy(l => l.Name, StringComparer.Ordinal).ToList();
        }
    }

    private void PruneLocked(bool force = false)
    {
        var now = _time.GetUtcNow();
        var expired = _leases.Values.Where(l => l.ExpiresAt <= now).Select(l => l.Name).ToList();
        if (expired.Count > 0)
        {
            var next = new Dictionary<string, SecretLease>(_leases, StringComparer.Ordinal);
            foreach (var name in expired) next.Remove(name);
            _leases = next;
            force = true;
        }
        if (force)
        {
            _redaction = RedactionSet.From(_leases.Values);
            _version++;
        }
    }
}
