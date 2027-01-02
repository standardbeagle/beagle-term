using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>The process's handover to the next daemon: freeze and thaw, what the donor describes, and what the adopter restores.</summary>
internal sealed partial class ManagedProcess
{
    // ── Live upgrade (docs/design/live-upgrade.md) ──────────────────────────────────────────

    private int _frozen;

    /// <summary>The terminal's connection, for a live upgrade to hand its master on.</summary>
    internal IPtyConnection Connection => _connection;

    /// <summary>The last cell size a window reported, for the manifest.</summary>
    internal CellPixelSize? CellSize => _cell;

    /// <summary>The exit code for the manifest (<see cref="PtyExitTracker.CodeToHand"/>).</summary>
    internal int? ExitCodeToHand(bool nobodyToAsk) => NeverRan ? null : _exit.CodeToHand(_connection, nobodyToAsk);

    /// <summary>Whether its read loop is frozen for a handover.</summary>
    internal bool IsFrozen => Volatile.Read(ref _frozen) == 1;

    private int _typedRecordMoves;

    /// <summary>
    /// The record of the numbered keys taken (<see cref="TypedKeys"/>) is on its way to the next session server: none is written here.
    /// Over as soon as the hand-over is called off, also when the read loop cannot be started again.
    /// </summary>
    internal bool TypedRecordMoves => Volatile.Read(ref _typedRecordMoves) == 1;

    /// <summary>
    /// Stops reading the PTY without ending anything: the read loop is cancelled and awaited, so no
    /// byte is read after this returns true, and what was read is on the screen. Only a connection
    /// whose reads honour cancellation can be frozen (a blocking read would take the next chunk after
    /// the snapshot); false otherwise, or when the loop did not stop within <paramref name="timeout"/>
    /// — then the caller thaws it.
    /// </summary>
    internal async Task<bool> FreezeAsync(TimeSpan timeout)
    {
        if (!_connection.SupportsCancellableRead || _readTask is null || Volatile.Read(ref _disposed) == 1) return false;
        lock (_startOrFreeze)
        {
            if (NeverRan) return false; // it is being ended, which is not for another daemon to finish
            Volatile.Write(ref _typedRecordMoves, 1);
            Volatile.Write(ref _frozen, 1);
        }
        _readCts?.Cancel();
        return await ReadLoopStop.WithinAsync(_readTask, timeout).ConfigureAwait(false);
    }

    /// <summary>Undoes <see cref="FreezeAsync"/>: the read loop starts again from where it stopped.</summary>
    internal async Task ThawAsync()
    {
        Volatile.Write(ref _typedRecordMoves, 0);
        if (Volatile.Read(ref _frozen) == 0) return;
        if (_readTask is { } previous)
        {
            try { await previous.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Still inside a delivery to a wedged client: it ends on its own (the token is
                // cancelled); a second loop beside it would split the stream, so it is left to.
                ServerLog.Log($"Process {Id}: read loop did not stop for the thaw; leaving it frozen");
                return;
            }
        }
        Volatile.Write(ref _frozen, 0);
        if (Volatile.Read(ref _disposed) == 1) return;
        var old = _readCts;
        _readCts = new CancellationTokenSource();
        _pump.ReaderStops = _readCts.Token;
        old?.Dispose();
        SettleEarlierExit();
        _readTask = ReadOutputAsync(_readCts.Token);
    }

    /// <summary>
    /// The donor's last act for a terminal another daemon now serves: let go of it WITHOUT signalling
    /// the child or closing anything — no exit is reported, no transcript or resume record is
    /// touched, and a later <see cref="Dispose"/> is a no-op. The connection's copy of the master is
    /// left to the process's exit.
    /// </summary>
    internal void ReleaseForHandover()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _connection.ProcessExited -= OnProcessExited;
        Secrets.SecretUsage.Process.Forget(Model.Id);
        // A PTY-host terminal is told to stop routing here, so this daemon's exit never closes it.
        (_connection as PtyHost.HostPtyConnection)?.Release();
        lock (_turnChainLock) _turnChainClosed = true;
    }

    /// <summary>Output that follows the seeded screen, shown but not observed (<see cref="PtyOutputPump.SeedReplay"/>).</summary>
    internal void SeedReplay(IReadOnlyList<ReplayPiece> pieces)
    {
        _screenHoldsMore = true;
        foreach (var piece in pieces) _pump.SeedReplay(piece.Output, piece.Lost);
    }

    /// <summary>The adopter's half: the donor's screen, before the first live byte.</summary>
    internal void SeedScreen(string? snapshot)
    {
        if (snapshot is null) return;
        _screenHoldsMore = true;
        _pump.SeedScreenFromHandover(snapshot);
    }

    /// <summary>
    /// The donor's half: what the program said about itself (<see cref="HandedProgramState"/>), or null when it said
    /// nothing. The title is not here: it is on the screen, which the snapshot carries.
    /// </summary>
    internal LiveUpgrade.HandedProgramState? DescribeProgramState()
    {
        lock (_activityLock)
        {
            var vars = _userVars.Snapshot;
            var records = _programStatus.Count == 0 ? null : _programStatus.RecordsOldestFirst();
            if (_status is null && _progress is null && vars is null && _badges.IsEmpty && records is null && !_programStatus.AliasesMuted
                && !_agentSpoke && _title is null)
                return null;
            return new LiveUpgrade.HandedProgramState
            {
                Status = _status,
                ProgressState = _progress?.State,
                Progress = _progress?.Percent,
                UserVars = vars is null ? null : new Dictionary<string, string>(vars, StringComparer.Ordinal),
                Badges = _badges.IsEmpty ? null : _badges.ToList(),
                StatusRecords = records,
                AliasesMuted = _programStatus.AliasesMuted,
                AgentSpoke = _agentSpoke,
                Title = _title,
            };
        }
    }

    /// <summary>
    /// The adopter's half, after the screen is seeded (a snapshot can carry a reset, which clears the records) and
    /// before the first live byte. The donor's limits are re-applied: it is another build.
    /// </summary>
    internal void RestoreProgramState(LiveUpgrade.HandedProgramState? state)
    {
        if (state is null) return;
        lock (_activityLock)
        {
            _status = string.IsNullOrEmpty(state.Status) ? null : OscSignals.Clean(state.Status, OscSignals.MaxTextChars);
            _progress = string.IsNullOrEmpty(state.ProgressState) ? null
                : (state.ProgressState, state.Progress is { } p ? Math.Clamp(p, 0, 100) : null);
            _userVars.Clear();
            foreach (var (name, value) in state.UserVars ?? [])
                if (!string.IsNullOrEmpty(name) && value is not null) _userVars.Apply(new OscSignals.UserVar(name, value));
            var badges = (state.Badges ?? [])
                .Where(b => b is not null && ProcessBadges.IsName(b.Key, ProcessBadges.MaxKeyChars))
                .Take(ProcessBadges.MaxBadges)
                .Select(b => b with { Value = ProcessBadges.CleanValue(b.Value) });
            _badges = System.Collections.Immutable.ImmutableList.CreateRange(badges);
            _programStatus.Restore(state.StatusRecords ?? [], state.AliasesMuted);
            _agentSpoke = state.AgentSpoke ?? state.AliasesMuted;
            // After the screen seed: the donor's title stands even when its snapshot set none (or reset it).
            if (OscSignals.ParseTitle("2;" + (state.Title ?? "")) is { Length: > 0 } title) _title = title;
        }
    }

    /// <summary>
    /// The donor's half of what the daemon holds about this terminal's activity and that nothing re-derives: the
    /// agent's lifecycle report with how much input has come since it (the mark is a per-process counter, so it moves
    /// as a distance), an RPC report, the background work the agent reported and the hold it is under, the questions
    /// waiting on the user, and when output last came. Null when there is none of it.
    /// </summary>
    internal LiveUpgrade.HandedActivity? DescribeActivity()
    {
        var lastOutput = _pump.LastOutputAt;
        lock (_activityLock)
        {
            var waits = _userWaits.Select(w => new LiveUpgrade.HandedUserWait(w.Thread, w.Evidence))
                .Concat(_handedWaits.Select(h => new LiveUpgrade.HandedUserWait(h.Wait.Thread, h.Wait.Evidence)))
                .ToList();
            var activity = new LiveUpgrade.HandedActivity
            {
                Lifecycle = _lifecycle is { } lc
                    ? new LiveUpgrade.HandedLifecycle(lc.State, lc.Source, lc.Evidence, lc.At, Math.Max(0, InputCount - lc.InputMark), lc.Fired, Math.Max(0, Draft.AnswerSeq - lc.AnswerMark))
                    : null,
                Reported = _reported is { } r ? new LiveUpgrade.HandedReport(r.State, r.Evidence, r.At, _movedAt) : null,
                NeedsAtPrompt = _promptHold.Now is null ? null : _promptHold.All,
                StepRefusedAt = _promptHold.UserPromptAt > _stepRefusedAt ? null : _stepRefusedAt,
                HasReportedBackground = _hasReportedBackground,
                ReportedBackground = _reportedBackground,
                TurnFloor = _turnFloor,
                BackgroundFired = _backgroundFired,
                SubagentSawWorkAt = _subagentSawWorkAt,
                AgentSession = _agentSession,
                AgentSessionSince = _agentSession is null ? null : _agentSessionSince,
                Stop = _stopAccount is { } stop ? new LiveUpgrade.HandedStop(stop.WakeUps, stop.Asked, stop.At, stop.Said) : null,
                TurnOverSinceReport = _turnOverSinceReport,
                HeldFor = _heldFor,
                HeldAt = _heldFor is null ? null : _heldAt,
                UserWaits = waits.Count == 0 ? null : waits,
                LapsedWait = _userWaitLapsed is { } lapsed ? new LiveUpgrade.HandedUserWait(lapsed.Wait.Thread, lapsed.Wait.Evidence, lapsed.At) : null,
                LastOutputAt = lastOutput,
                Tools = _work.ToolsForHandover() is { Count: > 0 } tools ? tools.Select(t => new LiveUpgrade.HandedWork(t.Id, t.What, t.Since)).ToList() : null,
                Subagents = _work.SubagentsForHandover() is { Count: > 0 } subs ? subs.Select(t => new LiveUpgrade.HandedWork(t.Id, t.What, t.Since)).ToList() : null,
                LastHookAt = _work.LastHeardAt,
                TurnEndedAt = _work.FloorsForHandover.TurnEndedAt == DateTime.MinValue ? null : _work.FloorsForHandover.TurnEndedAt,
                SessionEndedAt = _sessionEndedAt,
                Announced = _work.AnnouncedForHandover() is { Count: > 0 } announced ? announced.ToList() : null,
                EndedSubagents = _work.EndedSubagentsForHandover() is { Count: > 0 } over ? over.Select(e => new LiveUpgrade.HandedEnd(e.Id, e.At)).ToList() : null,
                SubagentAccount = _work.AccountForHandover is { } account ? new LiveUpgrade.HandedSubagentAccount(account.At, [.. account.Running]) : null,
                Screen = _lastClassified is { } read ? new LiveUpgrade.HandedReading(read.State, read.Evidence) : null,
                Steps = _steps is { } steps ? new LiveUpgrade.HandedSteps(steps.Done, steps.Total) : null,
                RunningTasks = _runningTaskIds?.ToList(),
                Draft = Draft.ForHandover(),
                Suspended = IsSuspended,
                Unread = _unreadAnswers is { } unread ? new LiveUpgrade.HandedUnread(Math.Max(0, Draft.AnswerSeq - unread.ReadThrough), unread.At) : null,
                Arrow = UnseenArrow is { } arrow ? new LiveUpgrade.HandedArrow(arrow.Fingerprint, arrow.From, arrow.SeenAt) : null,
                Worked = _agentWorked,
                AskedForStatus = _askedForStatus,
                Answer = AnsweredPrompt is { Left: false } answer ? new LiveUpgrade.HandedAnswer(answer.PromptId, answer.Fingerprint, answer.SeenAt) : null,
            };
            return activity.IsEmpty ? null : activity;
        }
    }

    /// <summary>
    /// What an older donor, which names no account of the subagents, still tells: the Stop in force listed nothing that runs. Without
    /// it an agent that rests behind a lost subagent would keep its slot through the upgrade, until somebody prompts it.
    /// </summary>
    private static (DateTime At, IReadOnlyCollection<string> Running)? OlderDonorsAccount(LiveUpgrade.HandedActivity state) =>
        state is { Stop.WakeUps: not null, HasReportedBackground: true, ReportedBackground: null, BackgroundFired: { } at } ? (at, []) : null;

    /// <summary>
    /// The adopter's half, before the first live byte: the agent keeps the verdict it had (working, needs-input, held
    /// for background work) instead of being read from its screen until its next hook. A question that was waiting on
    /// the user still is (see <see cref="HandedUserWaitHold"/>); its answer settles it here as it would have there.
    /// </summary>
    internal void RestoreActivity(LiveUpgrade.HandedActivity? state, DateTime now)
    {
        if (state is null) return;
        _pump.RestoreLastOutputAt(state.LastOutputAt);
        if (state.Arrow is { Fingerprint: not null } arrow) UnseenArrow = new UnseenArrow(arrow.Fingerprint, arrow.From, arrow.OutputAt);
        if (state.Answer is { PromptId: not null, Fingerprint: not null } answer) AnsweredPrompt = new AnsweredPrompt(answer.PromptId, answer.Fingerprint, answer.OutputAt);
        lock (_activityLock)
        {
            if (state.Lifecycle is { } lc && !string.IsNullOrEmpty(lc.State))
                _lifecycle = new LifecycleReport(lc.State, lc.Source ?? "handover", Clip(lc.Evidence), lc.At, InputCount - Math.Max(0, lc.InputSinceMark), lc.Fired,
                    Draft.AnswerSeq - Math.Max(0, lc.AnswersSinceMark ?? lc.InputSinceMark));
            if (_lifecycle is { State: ActivityClassifier.NeedsInput }) _lastAsk = _lifecycle;
            _work.Restore(state.Tools?.Select(t => (t.Id, t.What, t.Since)), state.Subagents?.Select(t => (t.Id, t.What, t.Since)),
                state.LastHookAt, state.TurnEndedAt, state.Announced, state.EndedSubagents?.Select(e => (e.Id, e.At)),
                state.SubagentAccount is { } account ? (account.At, account.Running ?? []) : OlderDonorsAccount(state));
            if (state.SessionEndedAt is { } ended) _sessionEndedAt = ended;
            (_agentWorked, _askedForStatus) = (state.Worked, state.AskedForStatus);
            if (state.Reported is { } r && !string.IsNullOrEmpty(r.State)) (_reported, _movedAt) = ((r.State, Clip(r.Evidence), r.At), r.MovedAt);
            _promptHold.Restore(state.NeedsAtPrompt);
            _stepRefusedAt = state.StepRefusedAt;
            _hasReportedBackground = state.HasReportedBackground;
            _reportedBackground = state.ReportedBackground is { Any: true } work ? work : null;
            _turnOverSinceReport = state.TurnOverSinceReport;
            _stopAccount = state.Stop is { } stop ? new StopAccount(stop.WakeUps, stop.Asked, stop.At, Said: stop.Said) : null;
            // An older donor names neither: its report in force is the only time known, and nothing older than that lands.
            _turnFloor = state.TurnFloor ?? _lifecycle?.Fired;
            _backgroundFired = state.BackgroundFired
                ?? (state.HasReportedBackground && _lifecycle is { Source: StopHookSource } lastStop ? lastStop.Fired : null);
            _subagentSawWorkAt = state.SubagentSawWorkAt;
            if (AgentHook.Id(state.AgentSession) is { } session) (_agentSession, _agentSessionSince) = (session, state.AgentSessionSince ?? DateTime.MinValue);
            else _sessionNotHanded = true;
            if (state.HeldFor is { } held && state.HeldAt is { } heldAt) { _heldFor = held; _heldAt = heldAt; }
            foreach (var w in state.UserWaits ?? [])
                if (!string.IsNullOrEmpty(w.Thread) && !_handedWaits.Any(h => h.Wait.Thread == w.Thread))
                    _handedWaits.Add((new UserWait(w.Thread, Clip(w.Evidence) ?? ""), now + HandedUserWaitHold));
            if (state.LapsedWait is { At: { } at } lapsed && !string.IsNullOrEmpty(lapsed.Thread))
                _userWaitLapsed = (new UserWait(lapsed.Thread, Clip(lapsed.Evidence) ?? ""), at);
            if (state.Screen is { } read && !string.IsNullOrEmpty(read.State))
                _lastClassified = new ActivityClassifier.Verdict(read.State, read.Evidence);
            if (state.Unread is { } unread) _unreadAnswers = (Draft.AnswerSeq - Math.Max(0, unread.Count), unread.At);
            if (UnderJobParent && state.Suspended) Volatile.Write(ref _suspended, 1);
            if (state.RunningTasks is { } running) _runningTaskIds = running.ToHashSet(StringComparer.Ordinal);
        }
        if (state.Steps is { } steps) ReportSteps(steps.Done, steps.Total);
        Draft.Restore(state.Draft);
        RefreshSuspended(); // it may have been resumed while nobody looked
        SignalActivityChange();

        static string? Clip(string? s) => s is null ? null : s.Length > MaxReportedEvidenceChars ? s[..MaxReportedEvidenceChars] : s;
    }

    /// <summary>
    /// A pipes process's line-protocol state for a live upgrade (docs/design/live-upgrade.md §4): its ring — the
    /// retained transcript, every chunk under its sequence — the /claude turn count, the partial line the turn reader
    /// holds, and the claude init reader with the conversation id it found. Taken frozen: the adopter's first read is
    /// the next byte of the same stream.
    /// </summary>
    internal LiveUpgrade.HandedPipeState DescribePipeState()
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has line-protocol state");
        var (ring, lastOutput) = _pump.RingForHandover();
        return PipeStateWith(ring, lastOutput) with { ReadThrough = _readThrough };
    }

    /// <summary>Held by the read loop while it takes one chunk in, and by a crash note while it reads what the chunks left.</summary>
    private readonly object _chunkLock = new();

    /// <summary>
    /// A RUNNING pipes process's state for a crash note, with the offset in the PTY host's stream it is exact for. The ring
    /// goes as its counts only: its chunks are in the transcript, each with the offset it ends at
    /// (<see cref="PtyHost.PipeStreamMark"/>). The file may be behind this offset or ahead of it when the server crashes; the
    /// next one reads the two apart. Null when there is no transcript to come back from, or a secret's possible start is
    /// held back this instant.
    /// </summary>
    internal (LiveUpgrade.HandedPipeState State, long Offset)? CheckpointPipeState()
    {
        if (_pump.HasScreen || _record is not { } record) return null;
        lock (_chunkLock)
        {
            if (_pump.CheckpointPipe() is not { } now) return null;
            if (!_streamMarked.IsCompletedSuccessfully)
            {
                if (_streamMarked.IsFaulted) _streamMarked = record.MarkAsync(now.Offset);
                return null;
            }
            return (PipeStateWith(now.Counts, now.LastOutputAt), Math.Max(now.Offset, _readThrough));
        }
    }

    /// <summary>Whether <paramref name="offset"/> is still where <see cref="CheckpointPipeState"/> would be: nothing was read since.</summary>
    internal bool StandsAt(long offset)
    {
        lock (_chunkLock) return _pump.CheckpointPipe() is { } now && Math.Max(now.Offset, _readThrough) == offset;
    }

    private LiveUpgrade.HandedPipeState PipeStateWith(RingHandover ring, DateTime? lastOutput)
    {
        var assembler = _assembler?.ExportForHandover();
        var watcher = StreamWatcher?.ExportForHandover();
        var secrets = Secrets.SecretLeaseCache.Process.Snapshot().Select(l => l.Name).Concat(_unreadBefore ?? [])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new LiveUpgrade.HandedPipeState
        {
            Ring = ring,
            LastOutputAt = lastOutput,
            Turns = _turns?.ExportForHandover(),
            TurnTrackingRequested = Volatile.Read(ref _turnTrackingRequested) == 1,
            AtLineStart = _atLineStart,
            AssemblerTail = assembler is { } a ? Convert.ToBase64String(a.Tail) : null,
            AssemblerDiscarding = assembler?.Discarding ?? false,
            ClaudeInit = _claudeInit?.ExportForHandover(),
            ClaudeArgv = _claudeArgv,
            ClaudeCwd = _claudeCwd,
            TranscriptBound = _record is not null,
            WatcherTail = watcher is { } w ? Convert.ToBase64String(w.Tail) : null,
            WatcherDiscarding = watcher?.Discarding ?? false,
            Secrets = secrets.Count > 0 ? secrets : null,
        };
    }

    /// <summary>
    /// The adopter's half, before the first read. The ring is refilled under the donor's sequences without touching the
    /// transcript file (it has those bytes); later chunks append to the same file. <paramref name="claudeResume"/> is
    /// the record a /claude chat's conversation id is kept in, as at spawn.
    /// </summary>
    internal void RestorePipeState(LiveUpgrade.HandedPipeState state, TranscriptStore? transcripts, ProgramResumeTracker? claudeResume)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has line-protocol state");
        if (state.Ring is { } ring) _pump.RestoreRingFromHandover(ring, state.LastOutputAt);
        if (state.Turns is { } turns) _turns?.RestoreFromHandover(turns);
        Volatile.Write(ref _turnTrackingRequested, state.TurnTrackingRequested ? 1 : 0);
        _atLineStart = state.AtLineStart;
        if (state.AssemblerTail is { } tail)
            _assembler = ResultLineAssembler.FromHandover(Convert.FromBase64String(tail), state.AssemblerDiscarding);
        if (claudeResume is not null && state.ClaudeArgv is { Length: > 0 } argv)
        {
            BindClaudeResume(claudeResume, argv, state.ClaudeCwd);
            if (state.ClaudeInit is { } init)
            {
                _claudeInit!.RestoreFromHandover(init);
                if (_claudeInit.SessionId is { } id && ClaudeResumeArgv.Build(argv, id, keepPrint: true) is { } resume)
                    claudeResume.Synthesize(new ResumeCommand(resume, state.ClaudeCwd));
            }
        }
        if (state.TranscriptBound && transcripts is not null)
        {
            // Not Begin: that rewrites the file, and the file is this conversation.
            _record = ChatRecord.OfClaude(transcripts, Model.Id);
            _pump.Stored = MirrorToTranscript;
        }
        _unreadBefore = state.Secrets;
        _readThrough = state.ReadThrough;
        _placeLost = state.AtUnknownPlace;
        if (state.Unread is { } first && state.Ring is { } held) _toReaders = held.Chunks[first..];
        if (state.LeftOut > 0) _pump.OutputMissing(state.LeftOut, through: (_connection as PtyHost.HostPtyConnection)?.Consumed);
    }

    /// <summary>
    /// What the transcript holds behind the state this process was restored with goes to its readers: once they are all
    /// wired, and before the first read.
    /// </summary>
    internal void ReadStoredToReaders()
    {
        lock (_chunkLock)
        {
            if (_placeLost) LosePlaceInStream();
            foreach (var chunk in _toReaders ?? [])
            {
                var said = Convert.FromBase64String(chunk.Data);
                // Output the file could not take: what ended there is not known. The line that says so ends the one cut there,
                // so what follows it is read from its start.
                if (PtyHost.PipeStreamMark.IsGap(said)) LosePlaceInStream();
                ReadToReaders(said, chunk.Seq);
            }
            _toReaders = null;
        }
    }

    /// <summary>The cell size the donor's window last reported, without a resize (the PTY already has it).</summary>
    internal void RestoreCellSize(CellPixelSize cell) => _cell = cell;
}
