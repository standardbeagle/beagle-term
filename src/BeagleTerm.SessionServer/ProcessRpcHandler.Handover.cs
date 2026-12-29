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
    /// terminal has none, a pipes process (<c>/claude</c>) goes in a list of its own (<see cref="PipeHandoverCandidates"/>), and a
    /// command's own terminal (<see cref="AdoptCommandTerminal"/>) dies with its runspace.
    /// </summary>
    internal IReadOnlyList<ManagedProcess> HandoverCandidates() =>
        LiveProcesses().Where(p => p.HasScreen && !p.IsReadOnly && !_commandTerminals.ContainsKey(p.Id)).ToList();

    /// <summary>
    /// The pipes processes (<c>process.spawn {usePty: false}</c>, <c>/claude</c>) a handover moves: those whose child
    /// the PTY host runs (<see cref="PtyHost.PtyHostClient.SpawnStdioAsync"/>), so the successor attaches from where this
    /// daemon stopped reading, exactly as for a host terminal. One this daemon spawned itself (no host, or a host
    /// without the feature) stays a ledger record and restarts with <c>--resume</c>; none of them refuses the upgrade.
    /// </summary>
    internal IReadOnlyList<ManagedProcess> PipeHandoverCandidates() =>
        LiveProcesses().Where(p => !p.HasScreen && !p.IsReadOnly && !_commandTerminals.ContainsKey(p.Id)
            && p.Connection is PtyHost.HostPtyConnection { Client.IsClosed: false }).ToList();

    /// <summary>Whether this server holds that session of the host at <paramref name="pipe"/>, on whichever connection, ended or not.</summary>
    internal bool HoldsHostSession(string pipe, uint session) => _processIndex.Values.Any(p =>
        p.Connection is PtyHost.HostPtyConnection { Client.IsClosed: false } c && c.Session == session && c.PipeName == pipe);

    /// <summary>What the activity tick keeps of a terminal's turns (<see cref="ActivityPublisher.Describe"/>), once wired.</summary>
    internal Func<string, HandedTurn?>? DescribeTurn { get; set; }

    /// <summary>The adopter's half (<see cref="ActivityPublisher.Restore"/>), once wired.</summary>
    internal Action<string, HandedTurn?, DateTime, long>? RestoreTurn { get; set; }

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
            WindowHeld = managed.Pump.IsWindowHeld,
            Screen = screen,
            Token = ProcessTokens.TokenOf(id),
            QuestionToken = ProcessTokens.QuestionTokenOf(id),
            PaneNumber = pane?.Number,
            PaneWindow = pane?.Window,
            PaneTitle = pane?.Title,
            PaneCwd = pane?.Cwd,
            ReportedCwd = managed.ReportedCwd?.Path,
            ReportedCwdHost = managed.ReportedCwd?.Host,
            GivenName = managed.GivenName,
            Tags = _tags.TryGetValue(id, out var tags) ? tags.ToList() : null,
            AddonTagsReserved = true,
            ServiceTagsReserved = true,
            HistoryTestTagsReserved = true,
            ReportTo = reportTo.Parent,
            ReportToCommand = reportTo.Command,
            ProvenParent = _provenParent.TryGetValue(id, out var parent) ? parent : null,
            StartedBy = _startedBy.TryGetValue(id, out var starter) ? starter : null,
            StartersRecorded = true,
            EndWithParentLabel = _endWithParent.TryGetValue(id, out var label) ? label : null,
            RunOnce = managed.RunOnce,
            Rerun = managed.Rerun,
            EndsWithParent = managed.EndsWithParent,
            RelaunchSpec = managed.RelaunchSpec,
            RelaunchAttempt = managed.RelaunchAttempt,
            PriorOperationIds = managed.PriorOperationIds.Count > 0 ? managed.PriorOperationIds.ToList() : null,
            UnderJobParent = managed.UnderJobParent,
            ExitCode = managed.ExitCodeToHand(nobodyToAsk: host is null && pidfdIndex < 0),
            Host = host,
            AgentSlot = Allocations?.AgentSlotFor(id),
            Program = managed.DescribeProgramState(),
            Activity = managed.DescribeActivity(),
            Rest = DescribeRest(id),
            Turn = DescribeTurn?.Invoke(id) ?? new HandedTurn(),
            Attention = _attention.TryGetValue(id, out var noted) ? new HandedAttention(noted.Waiting, noted.Noted, noted.LastNoteAt) : null,
            HeldResume = managed.HeldResume?.Hand(),
            TypedKeys = managed.TypedKeys.ForHandover(),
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
        // A slot not handed to the successor in place (HandSlotsToAsync) goes back now: the adopter books it again
        // once this daemon has gone, never beside it.
        Allocations?.ReleaseHandedOver([id]);
        managed.ReleaseForHandover();
        _processIndex.TryRemove(id, out _);
        _processOwners.TryRemove(id, out _);
        _tags.TryRemove(id, out _);
        _reportTo.TryRemove(id, out _);
        _provenParent.TryRemove(id, out _);
        _startedBy.TryRemove(id, out _);
        _endWithParent.TryRemove(id, out _);
        _lastScreenSinks.TryRemove(id, out _);
        if (_sessionManagers.TryGetValue(managed.Model.SessionManagerId, out var sm)) sm.ForgetHandedOver(id);
    }

    /// <summary>
    /// Told when a chat taken over is not read because this daemon lacks secrets it was given (their names), and with
    /// null when it goes on. Set before anything is taken over.
    /// </summary>
    internal Action<ManagedProcess, IReadOnlyList<string>?>? ChatWaitsForSecrets { get; set; }

    /// <summary>The chats taken over whose queues have not gone on yet.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _queuesTakenOver = new();

    /// <summary>
    /// The queues of the chats taken over go on. Only once this daemon serves: the donor may take the chats back until then, and it
    /// would send the same prompt again. Model: chat-queue-handover.kdl.
    /// </summary>
    internal void ContinueQueuesTakenOver()
    {
        while (_queuesTakenOver.TryDequeue(out var id)) _chatQueue.Post(q => q.ContinueAfterHandoverAsync(id));
    }

    /// <summary>
    /// The adopter's half: indexes a terminal it was handed, restoring its record, and starts reading.
    /// Nobody holds it until a client attaches (exactly a detached terminal after a reload), but one the user's window held stays
    /// guarded as that window's meanwhile (<see cref="PtyOutputPump.KeepForWindow"/>).
    /// </summary>
    internal void AdoptHandedOver(ManagedProcess managed, HandedProcess handed)
    {
        var id = managed.Id;
        ProcessTokens.Restore(id, handed.Token, handed.QuestionToken);
        if (handed.PaneNumber is { } number)
            _panes.Restore(id, new PaneRegistry.Pane(number, handed.PaneWindow ?? number, handed.PaneTitle, handed.PaneCwd));
        SetInitialTags(managed, TagsHandedOver(handed));
        managed.GivenName = handed.GivenName;
        managed.RestoreReportedCwd(handed.ReportedCwd, handed.ReportedCwdHost);
        if (handed.ReportTo is { } reportTo) _reportTo[id] = (reportTo, handed.ReportToCommand ?? "");
        if (handed.ProvenParent is { } parent) _provenParent[id] = parent;
        // An older donor recorded no starters: a proven parent is the one it can name.
        RecordStarter(id, handed.StartersRecorded ? handed.StartedBy : handed.ProvenParent);
        if (handed.Attention is { } noted) _attention[id] = (noted.Waiting, noted.Noted, noted.LastNoteAt);
        if (handed.EndWithParentLabel is { } label) _endWithParent[id] = label;
        // Before the index: a window that lists it is told the turn it is in, not that it has none.
        RestoreTurn?.Invoke(id, handed.Turn, ActivityClock.GetUtcNow().UtcDateTime, managed.AnswersRead);
        if (handed.WindowHeld) managed.Pump.KeepForWindow();
        RestoreRest(id, handed.Rest); // before the index: its first look here is measured from the donor's last
        _processIndex[id] = managed;
        WireIndexed(managed);
        // A /claude chat came across still running: its queue's facts are read again, and the queue the previous daemon
        // left (read back paused, as after a restart) drains again — this chat had no restart.
        if (IsClaudeChat(managed))
        {
            WireChatQueue(managed, midStream: true);
            // The donor's place in the line it was reading; without it (an older one) the first line is skipped.
            if (handed.PipeState is { WatcherTail: { } tail } pipe)
                managed.StreamWatcher!.RestoreFromHandover(Convert.FromBase64String(tail), pipe.WatcherDiscarding);
            _queuesTakenOver.Enqueue(id); // sends only once this daemon serves (ContinueQueuesTakenOver)
        }
        _operations?.Begin("process", id, managed.Model.SessionManagerId, managed.Model.Command);
        CameBackAs(id, id);
        // At once, not at a later look: it may end before that, and one that ended by itself is not run again. After the line above:
        // mail for it finds it either way.
        Ledger?.DropTakenOver(id);
        managed.HeldResume = HeldShellResume.From(handed.HeldResume); // typed only once this daemon serves (StartHeldResumes)
        managed.WaitsForSecrets = ChatWaitsForSecrets;
        managed.ReadStoredToReaders();
        managed.AttachAndStartReading(null);
        if (managed.UnseenArrow is { } arrow) StartArrowWatch(managed, arrow);
        if (managed.AnsweredPrompt is { Left: false } answered) StartAnswerWatch(managed, answered);
        ServerLog.Log($"process.adopt: id={id} pid={handed.Pid} sm={managed.Model.SessionManagerId} (live upgrade)");
    }
}
