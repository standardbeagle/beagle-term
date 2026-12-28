using BeagleTerm.SessionServer.Events;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Two daemons on one lease file (tests/Statewalk/models/fleet-displaced.kdl). When another daemon takes this one's socket path,
/// this one stays for its terminals, and the lease table is the other's: it has read these leases from the file. From then on
/// this one writes no table and grants nothing. What its own terminals do with the leases they hold reaches the
/// other daemon as notes (<see cref="FleetLeaseNotes"/>), which that one takes into its table on its sweep.
/// </summary>
internal sealed partial class FleetRpcHandler
{
    private readonly FleetLeaseNotes? _notes;
    /// <summary>Another daemon serves this one's path for good (<see cref="GiveUp"/>). Set under <see cref="_persistGate"/>.</summary>
    private volatile bool _displaced;
    internal bool IsDisplaced => _displaced;
    /// <summary>By lease id: what the daemon at the path must still be told. Under <see cref="_persistGate"/>.</summary>
    private readonly Dictionary<string, FleetLeaseNote> _owedNotes = new(StringComparer.Ordinal);
    private bool _notesFailed;

    /// <summary>
    /// Another daemon serves this one's path. Writes nothing itself, for whoever calls may have terminals waiting: the sweep does,
    /// at once. What still waits here ends, since a machine the other daemon gives it would be held by a waiter nobody tells.
    /// </summary>
    internal void GiveUp()
    {
        lock (_persistGate)
        {
            if (_displaced) return;
            _writesHeld = true; // the ends below are kept, and written by the sweep
        }
        _table?.StopGranting(FleetLeaseTable.Displaced);
        lock (_persistGate) _displaced = true;
        _sweep?.Change(TimeSpan.Zero, SweepEvery);
    }

    void IHandoverParticipant.OnPathTaken() => GiveUp();

    /// <summary>
    /// A change of the table, on its way to the file. An end is kept while the file may be another daemon's: that one has the
    /// lease still. Not an expiry: the other daemon's copy runs out by itself.
    /// </summary>
    private void Record(FleetChange change)
    {
        lock (_persistGate)
        {
            if ((_displaced || _writesHeld) && change is { Type: EventTypes.FleetReleased, Why: not "expired" })
                _owedNotes[change.Lease.Id] = new(change.Lease.Id, change.Lease.Holder.Host, change.Lease.Holder.ProcessId, Ended: true, _time.GetUtcNow(),
                    Waited: change.Why == FleetLeaseTable.Displaced);
            Persist();
        }
    }

    /// <summary>A renewal, on its way to the file, or to the daemon that serves the path.</summary>
    private void RecordRenewal(string leaseId, bool? active)
    {
        lock (_persistGate)
        {
            // One that ended meanwhile has its end noted, or is about to: that stands.
            if (_displaced && _table!.Export().FirstOrDefault(l => l.Id == leaseId) is { } l)
                _owedNotes[leaseId] = new(l.Id, l.Host, l.ProcessId, Ended: false, l.LastSeenAt, l.Ttl, active);
            Persist();
        }
    }

    /// <summary>Displaced: writes the notes still owed (under <see cref="_persistGate"/>). What fails is tried again on the next sweep.</summary>
    private bool SendNotes()
    {
        if (_notes is null) return true;
        Exception? failed = null;
        foreach (var (id, note) in _owedNotes)
        {
            try
            {
                _notes.Write(note);
                _owedNotes.Remove(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = ex; } // the others may still go
        }
        if (failed is not null && !_notesFailed)
            ServerLog.Log($"fleet: the daemon that serves the path could not be told of {_owedNotes.Count} lease(s): {failed.GetType().Name}; it is tried again");
        _notesFailed = failed is not null;
        return !_notesFailed;
    }

    /// <summary>The timer's turn: notes are sent or taken first, so a renewal that came by note counts before leases expire.</summary>
    private void Sweep()
    {
        try
        {
            if (_displaced) lock (_persistGate) SendNotes();
            else TakeNotes();
        }
        finally { _table!.ExpireStale(); }
    }

    /// <summary>
    /// Takes in what a displaced daemon noted. A note is deleted only when the file has what it says: this daemon can hand over, or
    /// lose its own path, in between, and whoever owns the file then reads the note again.
    /// </summary>
    private void TakeNotes()
    {
        if (_notes is null || !_restored || !_home.Owns) return;
        lock (_persistGate) if (_writesHeld || _displaced) return;
        var notes = _notes.Take();
        if (notes.Count == 0) return;
        foreach (var (_, note) in notes)
        {
            // No such lease here, or another's: nothing to do for it.
            var holder = new FleetHolder(note.Host, note.ProcessId, null);
            if (note.Ended) _table!.Release(note.Id, holder, byUser: false, unlessHeard: note.Waited);
            else _table!.Renew(note.Id, holder, note.Ttl, note.Active, note.At);
        }
        lock (_persistGate)
        {
            if (_writesHeld || _displaced || !Persist()) return;
            _notes.Done(notes.Select(n => n.File));
        }
    }
}
