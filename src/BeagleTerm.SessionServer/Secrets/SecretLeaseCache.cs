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
    private IReadOnlyDictionary<string, SecretLease> _byVariable = new Dictionary<string, SecretLease>(StringComparer.Ordinal);
    private IReadOnlyList<SecretVariableConflict> _conflicts = [];
    private long _version;

    /// <summary>Whether this daemon has been told all it may hold: by its own vault, or by a window that answers for its user.</summary>
    private bool _told;
    /// <summary>Of what it was told, the secrets the user is still being asked about.</summary>
    private IReadOnlySet<string> _awaited = new HashSet<string>(StringComparer.Ordinal);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
    /// and is not in the set is forgotten — what a broker sends when it knows the whole answer, but for
    /// <paramref name="awaited"/>, which the user is being asked about.
    /// </summary>
    public void Lease(IEnumerable<SecretLease> leases, bool replace, IEnumerable<string>? awaited = null)
    {
        lock (_gate)
        {
            if (replace)
            {
                _told = true;
                _awaited = (awaited ?? []).ToHashSet(StringComparer.Ordinal);
            }
            var next = replace
                ? new Dictionary<string, SecretLease>(StringComparer.Ordinal)
                : new Dictionary<string, SecretLease>(_leases, StringComparer.Ordinal);
            foreach (var lease in leases) next[lease.Name] = lease;
            _leases = next;
            PruneLocked(force: true);
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Completes once raw output that may hold the secrets <paramref name="names"/> can be read: each is held here again,
    /// or this daemon was told what it may hold and that one is not among it (removed, or refused by the user).
    /// A daemon that starts anew holds nothing, and until then it could not replace their values.
    /// </summary>
    internal async Task CanReplaceAsync(IReadOnlyCollection<string> names, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                PruneLocked();
                if (names.All(n => _leases.ContainsKey(n) || (_told && !_awaited.Contains(n)))) return;
                changed = _changed.Task;
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Test seam: as in a process that has just started.</summary>
    internal void ForgetForTests()
    {
        Revoke(null);
        lock (_gate)
        {
            _told = false;
            _awaited = new HashSet<string>(StringComparer.Ordinal);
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
    /// What a new terminal on this host starts with: every unexpired <c>auto</c> secret, under its name
    /// and each of its aliases. A variable two held secrets set is in it under neither — never a pick —
    /// and is in <see cref="Conflicts"/> (and the daemon log) instead.
    /// </summary>
    public IReadOnlyDictionary<string, string> AutoEnvironment()
    {
        lock (_gate)
        {
            PruneLocked();
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (variable, lease) in _byVariable)
                if (lease.Delivery == SecretDelivery.Auto) env[variable] = lease.Value;
            return env;
        }
    }

    /// <summary>The variables two held secrets would both set (<see cref="SecretVariables"/>): names only.</summary>
    public IReadOnlyList<SecretVariableConflict> Conflicts
    {
        get
        {
            lock (_gate)
            {
                PruneLocked();
                return _conflicts;
            }
        }
    }

    /// <summary>The variables <paramref name="lease"/> is set as on this host now: its own, less any contested one.</summary>
    public IReadOnlyList<string> DeliveredVariables(SecretLease lease)
    {
        lock (_gate)
        {
            PruneLocked();
            return lease.Variables.Where(v => _byVariable.TryGetValue(v, out var owner) && owner.Name == lease.Name).ToList();
        }
    }

    /// <summary>
    /// The held leases for <paramref name="names"/>, each matched by secret name or else by an alias
    /// (<see cref="SecretVariables.Find"/>), the names nothing held matches, and the conflicts: an alias two
    /// held secrets share, or two of the found secrets that would set the same variable. One lookup for
    /// every caller that resolves names (<c>secret.resolve</c>, <c>process.spawn {secrets}</c>); a caller
    /// that delivers must refuse when <c>Conflicts</c> is not empty.
    /// </summary>
    public (IReadOnlyList<SecretLease> Found, IReadOnlyList<string> Missing, IReadOnlyList<SecretVariableConflict> Conflicts)
        Resolve(IEnumerable<string> names)
    {
        var held = Snapshot();
        var found = new List<SecretLease>();
        var missing = new List<string>();
        var conflicts = new List<SecretVariableConflict>();
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            var (lease, conflict) = SecretVariables.Find(held, name);
            if (conflict is not null) conflicts.Add(conflict);
            else if (lease is null) missing.Add(name);
            else if (!found.Contains(lease)) found.Add(lease);
        }
        conflicts.AddRange(SecretVariables.Conflicts(found.Select(l => (l.Name, l.Variables))));
        return (found, missing, conflicts);
    }

    /// <summary>Every held lease, and the conflicts among them — what <c>secret.resolve</c> with no names delivers.</summary>
    public (IReadOnlyList<SecretLease> Found, IReadOnlyList<SecretVariableConflict> Conflicts) ResolveAll()
    {
        lock (_gate)
        {
            PruneLocked();
            return (_leases.Values.OrderBy(l => l.Name, StringComparer.Ordinal).ToList(), _conflicts);
        }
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
            var (byVariable, conflicts) = SecretVariables.Plan(_leases.Values);
            _byVariable = byVariable;
            // Said once per change of the held set, not per terminal: names and the variable, no value.
            foreach (var c in conflicts.Where(c => !_conflicts.Contains(c)))
                ServerLog.Log($"[secrets] {c.Secret} and {c.Other} both set {c.Variable}; it is set as neither");
            _conflicts = conflicts;
            _version++;
        }
    }
}
