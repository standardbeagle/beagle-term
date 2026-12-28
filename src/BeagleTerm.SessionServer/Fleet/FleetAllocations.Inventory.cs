namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The machine inventory on the aggregating daemon: read at start, and read again whenever the file changes, without a
/// daemon restart (docs/features/fleet-allocation.md, "Who does what").
/// </summary>
internal sealed partial class FleetAllocations
{
    /// <summary>How often the push timer looks at the inventory file's size and time (a stat, nothing more).</summary>
    internal static readonly TimeSpan InventoryCheckEvery = TimeSpan.FromSeconds(30);

    /// <param name="IsMe">The test seam; null decides by this machine's addresses, read afresh on each load.</param>
    private sealed record InventorySource(string Path, string LocalName, string Os, Func<string, bool>? IsMe);

    private sealed record InventoryStamp(bool Exists, long Length, long WrittenTicks);

    private readonly InventorySource? _inventory;
    // One load at a time: the start, a timer check and an explicit reload never interleave their edits of _pollers/_specs.
    private readonly SemaphoreSlim _inventoryLock = new(1, 1);
    private volatile InventoryStamp? _inventoryStamp; // written under _inventoryLock, read by the timer without it
    private bool _inventoryRead;                     // under _inventoryLock: a good inventory has been applied
    private long _inventoryCheckedTicks;
    // Machines the file no longer names that still have live holds here: polled and shown until those end. Under _inventoryLock.
    private readonly Dictionary<string, FleetMachineSpec> _kept = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hasKept;

    /// <summary>The last background inventory check the timer started (tests wait on it).</summary>
    internal Task InventoryChecked { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// On the push timer: at most every <see cref="InventoryCheckEvery"/>, a stat of the inventory file; when its size or
    /// time moved (or a removed machine is still waiting for its holds to end) the work goes to the thread pool, so the
    /// timer never waits on a file read, still less on the locality check's <c>ssh -G</c>.
    /// </summary>
    internal void CheckInventory()
    {
        if (_inventory is null || !InventoryLoaded.IsCompleted) return;
        var now = _time.GetUtcNow().UtcTicks;
        if (now - Interlocked.Read(ref _inventoryCheckedTicks) < InventoryCheckEvery.Ticks) return;
        Interlocked.Exchange(ref _inventoryCheckedTicks, now);
        if (!_hasKept && Equals(StampOf(_inventory.Path), _inventoryStamp)) return;
        if (!_inventoryLock.Wait(0)) return;
        InventoryChecked = Task.Run(() =>
        {
            try { RefreshInventoryLocked(force: false); }
            finally { _inventoryLock.Release(); }
        });
    }

    /// <summary>Reads the inventory again now, whether or not the file looks changed.</summary>
    internal async Task ReloadInventoryAsync(CancellationToken ct = default)
    {
        if (_inventory is null) return;
        await _inventoryLock.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(() => RefreshInventoryLocked(force: true), CancellationToken.None).ConfigureAwait(false); }
        finally { _inventoryLock.Release(); }
    }

    private void RefreshInventory(bool force)
    {
        _inventoryLock.Wait();
        try { RefreshInventoryLocked(force); }
        finally { _inventoryLock.Release(); }
    }

    private static InventoryStamp StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new InventoryStamp(true, info.Length, info.LastWriteTimeUtc.Ticks) : new InventoryStamp(false, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new InventoryStamp(false, -1, 0);
        }
    }

    // Under _inventoryLock.
    private void RefreshInventoryLocked(bool force)
    {
        var src = _inventory!;
        try
        {
            // The stamp before the read: an edit landing during it moves the stamp again, and the next check reads it.
            var stamp = StampOf(src.Path);
            if (force || !_inventoryRead || !Equals(stamp, _inventoryStamp))
            {
                _inventoryStamp = stamp;
                LoadInventory(src, stamp.Exists);
            }
            RetireKept();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"fleet: reading the machine inventory failed: {ex.GetType().Name}");
        }
    }

    // Under _inventoryLock.
    private void LoadInventory(InventorySource src, bool exists)
    {
        var (machines, problem) = FleetInventory.Load(src.Path, src.LocalName, src.Os,
            src.IsMe ?? FleetLocality.ForThisMachine(src.LocalName));
        if (_inventoryRead && (problem is not null || !exists))
        {
            // A file that is half-written, malformed or gone (an editor's save is a delete and a rename) never takes
            // machines away: what was read last stays, and the problem is shown until the file reads again.
            _inventoryProblem = (problem ?? "the machine inventory is gone") + "; showing the machines last read";
            ServerLog.Log($"fleet: {_inventoryProblem}");
            MarkDirty();
            return;
        }
        _inventoryProblem = problem;
        if (problem is not null) ServerLog.Log($"fleet: {problem}");
        var reload = _inventoryRead;
        _inventoryRead = true;

        var self = machines.First(m => m.Reach == "local");
        if (!string.Equals(self.Name, _localMachine, StringComparison.OrdinalIgnoreCase))
        {
            // The inventory names this host: its poller answers to that name too, and the old names stay aliases.
            var existing = _pollers[_localMachine];
            if (_transportOf(self) is { } transport)
            {
                var renamed = NewPoller(transport, self);
                _pollers[self.Name] = renamed;
                foreach (var (alias, p) in _pollers)
                    if (ReferenceEquals(p, existing)) _pollers[alias] = renamed;
                existing.Dispose();
                if (_startPolling) renamed.Start();
            }
            _localMachine = self.Name;
        }
        var local = _pollers.GetValueOrDefault(_localMachine);
        var before = _specs.Concat(_kept.Values).GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var spec in machines)
        {
            _kept.Remove(spec.Name);
            if (!_pollers.TryGetValue(spec.Name, out var current))
            {
                if (AddPoller(spec) is { } poller && _startPolling) poller.Start();
            }
            else if (!ReferenceEquals(current, local) && before.TryGetValue(spec.Name, out var was) && !SamePoller(was, spec))
            {
                // Reached another way, or its disk is read now and was not (or the reverse): a poller is bound to its transport and
                // its disk reader, so a new one replaces it. Holds are not
                // touched — their tman processes run on; later tman calls for them find the new transport by name.
                if (ReplacePoller(spec.Name, current, spec) is { } poller && _startPolling) poller.Start();
            }
            // Anything else about a machine (bookings, host cores, share, role) is read from _specs, never from its poller.
        }

        // Gone from the file: a machine whose holds still run here stays until they end; any other goes now.
        var named = new HashSet<string>(machines.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        var drop = new List<string>();
        foreach (var (name, spec) in before)
        {
            if (named.Contains(name)) continue;
            var poller = _pollers.GetValueOrDefault(name);
            if (poller is not null && ReferenceEquals(poller, local)) continue;   // a former name of this host: an alias, kept
            if (poller is not null && HasLiveHolds(name, poller))
            {
                if (_kept.TryAdd(name, spec))
                    ServerLog.Log($"fleet: {name} is no longer in the machine inventory; kept until its holds end");
            }
            else
            {
                _kept.Remove(name);
                drop.Add(name);
            }
        }
        _hasKept = _kept.Count > 0;
        // Pollers first, then the list, then removals: a snapshot never shows a machine without its poller.
        _specs = [.. machines, .. _kept.Values];
        foreach (var name in drop) RemovePoller(name, local);
        if (reload)
            ServerLog.Log($"fleet: machine inventory read again: {machines.Count} machines"
                + (drop.Count > 0 ? $", {drop.Count} removed" : "") + (_kept.Count > 0 ? $", {_kept.Count} kept for their holds" : ""));
        MarkDirty();
    }

    // Under _inventoryLock: a kept machine whose holds have all ended goes.
    private void RetireKept()
    {
        if (_kept.Count == 0) return;
        var local = _pollers.GetValueOrDefault(_localMachine);
        var gone = _kept.Keys.Where(n => !(_pollers.GetValueOrDefault(n) is { } p && HasLiveHolds(n, p))).ToList();
        if (gone.Count == 0) return;
        foreach (var name in gone) _kept.Remove(name);
        _hasKept = _kept.Count > 0;
        var goneSet = new HashSet<string>(gone, StringComparer.OrdinalIgnoreCase);
        _specs = _specs.Where(s => !goneSet.Contains(s.Name)).ToList();
        foreach (var name in gone)
        {
            RemovePoller(name, local);
            ServerLog.Log($"fleet: {name}'s holds have ended; it is no longer polled");
        }
        MarkDirty();
    }

    /// <summary>Whether a hold that has not ended is on this machine (by its name, or any name of its poller).</summary>
    private bool HasLiveHolds(string machine, FleetMachinePoller poller) => Holds.List().Any(h => h.State != "ended"
        && (string.Equals(h.Spec.Machine, machine, StringComparison.OrdinalIgnoreCase)
            || (_pollers.TryGetValue(h.Spec.Machine, out var p) && ReferenceEquals(p, poller))));

    private static bool SamePoller(FleetMachineSpec a, FleetMachineSpec b) =>
        a.Reach == b.Reach && a.Ssh == b.Ssh && a.Wsl == b.Wsl && a.ReadsDisk == b.ReadsDisk;

    private FleetMachinePoller? ReplacePoller(string name, FleetMachinePoller current, FleetMachineSpec spec)
    {
        ITmanTransport? transport;
        try { transport = _transportOf(spec); }
        catch (ArgumentException) { transport = null; }
        if (transport is null)
        {
            // Holds still running there keep the way they were reached: their release needs it.
            if (HasLiveHolds(name, current)) return null;
            // No way to reach it now: shown unreachable (Unpolled), as one read at start would be.
            RemovePoller(name, _pollers.GetValueOrDefault(_localMachine));
            return null;
        }
        var poller = NewPoller(transport, spec);
        foreach (var (alias, p) in _pollers)
            if (ReferenceEquals(p, current)) _pollers[alias] = poller;
        current.Dispose();
        return poller;
    }

    private void RemovePoller(string name, FleetMachinePoller? local)
    {
        if (!_pollers.TryRemove(name, out var poller) || ReferenceEquals(poller, local)) return;
        if (!_pollers.Values.Any(p => ReferenceEquals(p, poller))) poller.Dispose();
    }
}
