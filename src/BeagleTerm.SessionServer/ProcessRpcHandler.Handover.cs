using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The <c>process.*</c> half of a live upgrade (docs/design/live-upgrade.md §4): what a terminal's
/// record says beyond its process, written into the manifest by the donor and read back into the
/// same maps by the adopter.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>
    /// The terminals a handover moves: live <c>process.*</c> PTYs with a real child. A read-only
    /// terminal has none, a pipes process (<c>/claude</c>) is a ledger record in this format, and a
    /// command's own terminal (<see cref="AdoptCommandTerminal"/>) dies with its runspace.
    /// </summary>
    internal IReadOnlyList<ManagedProcess> HandoverCandidates() =>
        LiveProcesses().Where(p => p.HasScreen && !p.IsReadOnly && !_commandTerminals.ContainsKey(p.Id)).ToList();

    /// <summary>The donor's description of one terminal; its master and pidfd go at the given indexes.</summary>
    internal HandedProcess DescribeForHandover(ManagedProcess managed, int masterIndex, int pidfdIndex, string? screen, HostTerminal? host = null)
    {
        var id = managed.Id;
        var pane = _panes.TryGet(id, out var p) ? p : null;
        var reportTo = _reportTo.TryGetValue(id, out var link) ? link : default;
        return new HandedProcess
        {
            Id = id,
            SessionManagerId = managed.Model.SessionManagerId,
            Pid = managed.Model.Pid ?? managed.Connection.Pid,
            MasterFd = masterIndex,
            Pidfd = pidfdIndex,
            Command = managed.Model.Command,
            Args = managed.Model.Args.ToArray(),
            Name = managed.Model.Name,
            Cols = managed.Model.Cols,
            Rows = managed.Model.Rows,
            CellWidth = managed.CellSize?.Width,
            CellHeight = managed.CellSize?.Height,
            StartedAt = managed.Model.StartedAt,
            LaunchCwd = managed.LaunchCwd,
            Screen = screen,
            Token = ProcessTokens.TokenOf(id),
            QuestionToken = ProcessTokens.QuestionTokenOf(id),
            PaneNumber = pane?.Number,
            PaneWindow = pane?.Window,
            PaneTitle = pane?.Title,
            PaneCwd = pane?.Cwd,
            Tags = _tags.TryGetValue(id, out var tags) ? tags.ToList() : null,
            ReportTo = reportTo.Parent,
            ReportToCommand = reportTo.Command,
            ProvenParent = _provenParent.TryGetValue(id, out var parent) ? parent : null,
            EndWithParentLabel = _endWithParent.TryGetValue(id, out var label) ? label : null,
            RunOnce = managed.RunOnce,
            EndsWithParent = managed.EndsWithParent,
            RelaunchSpec = managed.RelaunchSpec,
            RelaunchAttempt = managed.RelaunchAttempt,
            PriorOperationIds = managed.PriorOperationIds.Count > 0 ? managed.PriorOperationIds.ToList() : null,
            UnderJobParent = managed.UnderJobParent,
            ExitCode = managed.CollectedExitCode,
            Host = host,
            AgentSlot = Allocations?.AgentSlotFor(id),
        };
    }

    /// <summary>
    /// The donor lets go of a terminal the adopter now serves. Unlike every other way out of the index
    /// this is not the terminal ending: its token is NOT revoked (the adopter holds it now, and in a
    /// test both daemons share the static map), its end-with-parent children are not ended, its
    /// surfaces stay, no exit is reported to anyone.
    /// </summary>
    internal void ForgetHandedOver(ManagedProcess managed)
    {
        var id = managed.Id;
        // Its slot goes back now: the adopter books it again once this daemon has gone, never beside it.
        Allocations?.ReleaseHandedOver([id]);
        managed.ReleaseForHandover();
        _processIndex.TryRemove(id, out _);
        _processOwners.TryRemove(id, out _);
        _tags.TryRemove(id, out _);
        _reportTo.TryRemove(id, out _);
        _provenParent.TryRemove(id, out _);
        _endWithParent.TryRemove(id, out _);
        _lastScreenSinks.TryRemove(id, out _);
        _feeders.TryRemove(id, out _);
        if (_sessionManagers.TryGetValue(managed.Model.SessionManagerId, out var sm)) sm.ForgetHandedOver(id);
    }

    /// <summary>
    /// The adopter's half: indexes a terminal it was handed, restoring its record, and starts reading.
    /// Nobody holds it until a client attaches (exactly a detached terminal after a reload).
    /// </summary>
    internal void AdoptHandedOver(ManagedProcess managed, HandedProcess handed)
    {
        var id = managed.Id;
        ProcessTokens.Restore(id, handed.Token, handed.QuestionToken);
        if (handed.PaneNumber is { } number)
            _panes.Restore(id, new PaneRegistry.Pane(number, handed.PaneWindow ?? number, handed.PaneTitle, handed.PaneCwd));
        SetInitialTags(id, handed.Tags);
        if (handed.ReportTo is { } reportTo) _reportTo[id] = (reportTo, handed.ReportToCommand ?? "");
        if (handed.ProvenParent is { } parent) _provenParent[id] = parent;
        if (handed.EndWithParentLabel is { } label) _endWithParent[id] = label;
        _processIndex[id] = managed;
        WireIndexed(managed);
        _operations?.Begin("process", id, managed.Model.SessionManagerId, managed.Model.Command);
        managed.AttachAndStartReading(null);
        ServerLog.Log($"process.adopt: id={id} pid={handed.Pid} sm={managed.Model.SessionManagerId} (live upgrade)");
    }

    /// <summary>
    /// The adopter books the agent slots of the terminals it was handed, once the donor (which gave them back) has
    /// gone: <see cref="FleetAllocations.BookAdoptedSlotsAsync"/>. Null when fleet allocation is off here.
    /// </summary>
    internal Task? BookAdoptedSlots(IEnumerable<HandedProcess> handed, int donorPid)
    {
        if (Allocations is not { } fleet) return null;
        var slots = handed.Where(h => h.AgentSlot is not null).Select(h => (h.Id, h.AgentSlot!)).ToList();
        return fleet.BookAdoptedSlotsAsync(slots, donorPid,
            id => TryGetLiveProcess(id, out _));
    }
}
