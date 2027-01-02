using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>When the <see cref="RestartRecord"/> is written, and from what: this server's terminals and chats.</summary>
public sealed partial class SessionServer
{
    /// <summary>A burst of changes (a desktop reopening, a build's terminals) is one write.</summary>
    internal static readonly TimeSpan RestartRecordSettle = TimeSpan.FromSeconds(2);
    /// <summary>What changes without a word (a program started in a shell, a shell that does not report its folder) is caught by this.</summary>
    internal static readonly TimeSpan RestartRecordInterval = TimeSpan.FromMinutes(1);
    /// <summary>What the timer uses. Test seam (<see cref="OnlyWhenSomethingChangesForTests"/>).</summary>
    private TimeSpan _restartRecordInterval = RestartRecordInterval;

    /// <summary>What a stop spends on the screens, at most: whoever stops this server waits only so long. The passes saved the rest within the last minute.</summary>
    internal static readonly TimeSpan ScreensAtStop = TimeSpan.FromSeconds(1);
    /// <summary>What an update spends on them before it ends anything: it can wait, unlike a stop. Less than a caller waits for an answer (<c>AutoLiveUpgrade.PreviewTimeout</c>).</summary>
    internal static readonly TimeSpan ScreensBeforeUpdate = TimeSpan.FromSeconds(10);
    /// <summary>Test seam: a shorter <see cref="ScreensBeforeUpdate"/>.</summary>
    internal TimeSpan? ScreensBeforeUpdateForTests { get; set; }

    private RestartRecord _restartRecord = null!;
    private ShutdownLedger? _restartLedger;
    private RestartScreens _restartScreens = null!;
    private SavedScreensRpcHandler _savedScreensHandler = null!;
    private Timer? _restartRecordTimer;
    private int _restartRecordDue;
    private readonly object _restartRecordPass = new();
    /// <summary>The conversation of an agent typed into a shell: finding it reads the agent's own folder, so not for every change.</summary>
    private readonly ConcurrentDictionary<string, (IReadOnlyList<string>? Argv, long At)> _shellConversations = new(StringComparer.Ordinal);

    /// <summary>
    /// A server going down, or handing its terminals over, ends or lets go of them itself: nothing it sees then is the user's
    /// doing. And the file is the serving server's: a displaced one would write over it.
    /// </summary>
    private bool RestartRecordStands => Displaced || Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver;

    private void WireRestartRecord(ShutdownLedger ledger)
    {
        _restartLedger = ledger;
        _restartRecord = RestartRecord.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, ledgerHas: id => ledger.Peek(id) is { ComputerRestarted: false },
            isLive: id => _processHandler.TryGetLiveProcess(id, out _),
            mayRun: id => LeftRunning is var left && (left.Unnamed || left.StillRunning.Contains(id)));
        _processHandler.RestartRecord = _smHandler.RestartRecord = _restartRecord;
        _processHandler.DescribeForRestart = DescribedOrNull;
        SetRestartScreens(RestartScreens.In(_isolatedStateRoot is { } root ? Path.Combine(root, "screens") : BeagleTermPaths.ScreensDirectory,
            _isolatedStateRoot ?? BeagleTermPaths.DataDirectory, forTests: _isolatedStateRoot is not null));
        _savedScreensHandler = new(() => _restartScreens, TellScreensChoiceAsync);
        _processHandler.RestartFactsChanged = RestartFactsChanged;
        _processHandler.ClosedByUser = ForgetForRestart;
        _desktopHandler.LostClosedByUser = ForgetLostForRestart;
        _acpHandler.ClosedByUser = id => ForgetForRestart(LedgerKinds.ChatId(LedgerKinds.Acp, id));
        _processHandler.Reopened = (lost, by) => _follow?.Reopened(lost, by);
    }

    /// <summary>Also a test's, whose key nothing protects.</summary>
    internal void SetRestartScreens(RestartScreens screens)
    {
        _processHandler.RestartScreens = _restartScreens = screens;
        _toldScreensChoice = screens.Asked.Choice;
    }

    /// <summary>The choice the clients know of, or can ask for since they connected.</summary>
    private SavedScreensChoice? _toldScreensChoice;
    private readonly object _toldScreensGate = new();

    /// <summary>
    /// Every window hears when the switch is another one than before, whoever changed it: a window, another server on the same
    /// data, or the administrator, whose off is found by a pass. Each then tells the hosts it is connected to.
    /// </summary>
    private async Task TellScreensChoiceAsync()
    {
        var asked = _restartScreens.Asked;
        if (asked.Unreadable) return;
        lock (_toldScreensGate)
        {
            if (_toldScreensChoice == asked.Choice) return;
            _toldScreensChoice = asked.Choice;
        }
        await NotifyAllBoundedAsync(_clients.Values.ToArray(), JsonRpcProtocol.SerializeNotification(SavedScreensRpcHandler.ChangedNotification, new { }),
            ShutdownNotifyBound).ConfigureAwait(false);
    }

    /// <summary>The first pass comes after the terminals of a crash or an upgrade were taken over, so they are never taken for lost.</summary>
    private void StartRestartRecord() =>
        _restartRecordTimer ??= new Timer(CallbackGuard.ForTimer("restart record", m => ServerLog.Log(m), WriteRestartRecord), null, RestartRecordSettle, _restartRecordInterval);

    /// <summary>No pass by the clock any more: what is written from here on was asked for by a change.</summary>
    internal void OnlyWhenSomethingChangesForTests()
    {
        _restartRecordInterval = Timeout.InfiniteTimeSpan;
        _restartRecordTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Volatile.Write(ref _restartRecordDue, 0);
    }

    /// <summary>Between reading what runs and writing it. Test seam.</summary>
    internal Action? RestartRecordReadForTests { get; set; }

    /// <summary>On the output path, under its lock: it only moves the next pass up, and a pass already due stays where it is.</summary>
    private void RestartFactsChanged()
    {
        if (_restartRecordTimer is not { } timer || Interlocked.Exchange(ref _restartRecordDue, 1) == 1) return;
        try { timer.Change(RestartRecordSettle, _restartRecordInterval); }
        catch (ObjectDisposedException) { /* going down */ }
    }

    private void ForgetForRestart(string id)
    {
        if (RestartRecordStands) return;
        var screenOf = _restartRecord.Forget(id);
        _restartLedger?.Forget(id);
        ForgetPlacesTaken(id, ProgramResumeStore.Forget);
        _restartScreens.Delete(id);
        if (screenOf is not null) _restartScreens.Delete(screenOf);
    }

    /// <summary>
    /// The user closed something a desktop showed. Only a terminal that is lost, and that nobody is reopening right now, is
    /// forgotten here: once it is reopened, its saved screen stands for the new terminal's (statewalk model restart-screen).
    /// </summary>
    /// <param name="isChat">A chat's row also goes when the window could not reattach it. Its own close says that the user closed it, and drops what resumes it.</param>
    private void ForgetLostForRestart(string id, bool isChat)
    {
        if (RestartRecordStands || _processHandler.TileStarts.IsContinuing(id)) return;
        var lost = _restartRecord.ForgetLost(id);
        foreach (var gone in lost) _restartScreens.Delete(gone);
        // One that an update ended may be in the ledger alone.
        var cutOff = _restartLedger?.Peek(id) is not null;
        if (!_processHandler.TryGetLiveProcess(id, out _) && cutOff) _restartScreens.Delete(id);
        if (isChat || _processHandler.HasProcess(id) || !KnowsWhatRuns) return;
        // Nothing leads to it any more, so nothing may say that it can be resumed. One that is not known as lost may have
        // ended just now, in a stop of the computer: its record has the time every exit gives it.
        _restartLedger?.Forget(id);
        Action<TranscriptStore, string> forget = lost.Count > 0 || cutOff ? ProgramResumeStore.Forget : (store, process) => ProgramResumeStore.ForgetAfterGrace(store, process);
        if (_transcripts is { } records) forget(records, id);
        ForgetPlacesTaken(id, forget);
    }

    /// <summary>The user closed a terminal that took a lost one's place: that one's agent can't be resumed from a panel any more either.</summary>
    private void ForgetPlacesTaken(string id, Action<TranscriptStore, string> forget)
    {
        foreach (var lost in _follow?.Closed(id) ?? [])
            if (_transcripts is { } store && !_processHandler.HasProcess(lost)) forget(store, lost);
    }

    /// <summary>One pass over what runs here. Never throws, and never logs what it read.</summary>
    internal void WriteRestartRecord()
    {
        if (RestartRecordStands) return;
        if (!Monitor.TryEnter(_restartRecordPass))
        {
            RestartFactsChanged();
            return;
        }
        try
        {
            // Before reading: a change from here on asks for another pass.
            Volatile.Write(ref _restartRecordDue, 0);
            var running = new Dictionary<string, RestartEntry>(StringComparer.Ordinal);
            var savesScreens = _restartScreens.Begin();
            _ = TellScreensChoiceAsync();
            var changed = new List<ManagedProcess>();
            foreach (var p in _processHandler.LiveProcesses())
            {
                // Output shown by another program: there is nothing here to open again.
                if (p.IsReadOnly) continue;
                if (DescribedOrNull(p) is not { } entry) continue;
                running[p.Id] = entry;
                if (savesScreens && _restartScreens.Wants(p.Id, p.Pump.ScreenRevision)) changed.Add(p);
            }
            foreach (var chat in _acpHandler.LiveChats())
                if (chat.ConversationKey is { } conversation) running[chat.ProcessId] = RestartEntry.OfChat(conversation);
            foreach (var gone in _shellConversations.Keys.Where(id => !running.ContainsKey(id)).ToList()) _shellConversations.TryRemove(gone, out _);
            RestartRecordReadForTests?.Invoke();
            // A stop that began meanwhile ends terminals while they are being read.
            if (RestartRecordStands) return;
            // Before the record is read: a shell opened again leaves the ledger only once the record names it, so one of the two always shows it here.
            var toOpenAgain = _restartLedger?.ShellsToOpenAgain() ?? [];
            // The record first: it is small, and the screens can take long. Then again if a terminal now has a screen of its own.
            var leadsTo = _restartRecord.Write(running, _restartScreens.Has);
            if (SaveScreens(changed) && !RestartRecordStands) leadsTo = _restartRecord.Write(running, _restartScreens.Has);
            if (leadsTo is not null && !RestartRecordStands)
                _restartScreens.Sweep(leadsTo.Concat(toOpenAgain).ToHashSet(StringComparer.Ordinal), running.Keys);
        }
        catch (Exception ex) { ServerLog.Log($"restart-record: the pass failed ({ex.GetType().Name})"); }
        finally { Monitor.Exit(_restartRecordPass); }
    }

    /// <returns>Whether a terminal has a screen of its own that had none before.</returns>
    private bool SaveScreens(IEnumerable<ManagedProcess> changed)
    {
        var first = false;
        foreach (var p in changed)
        {
            if (RestartRecordStands) break;
            try
            {
                var had = _restartScreens.Has(p.Id);
                // Its lock is held while the lines are read, and not while they are encrypted and written.
                if (p.Pump.TryPastRows(PastText.MaxLines) is { } past) _restartScreens.Save(p.Id, past.Rows, past.Revision, p.ProgramInFront() is not null);
                first |= !had && _restartScreens.Has(p.Id);
            }
            catch (Exception ex) { ServerLog.Log($"restart-record: the screen of {Short(p.Id)} was not read ({ex.GetType().Name})"); }
        }
        return first;
    }

    /// <summary>
    /// This server is about to end its terminals (a stop, an update): what each plain shell shows now is saved for the one that
    /// opens in its place. After the ledger, which says what comes back at all. Bounded, and never throws.
    /// </summary>
    /// <param name="moved">Terminals a live upgrade hands on: nothing ends them.</param>
    private void KeepWhatIsCutOff(IReadOnlySet<string>? moved = null)
    {
        // On a disk that is stuck, a pass or an earlier save holds the files for good: a stop goes on without. Twice the time, so that a
        // write that has begun can end.
        if (!OnItsOwnThread(() => KeepWhatIsCutOff(moved, ScreensAtStop, null)).Wait(ScreensAtStop * 2))
            ServerLog.Log("restart-screens: the disk did not answer at the stop; what the last pass saved stands");
    }

    /// <summary>What may never come back holds no thread the server's requests need, and does not wait for one of those either.</summary>
    private static Task OnItsOwnThread(Action work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// The same for an update, while everything still runs: which of the shells it would end have what they show on disk. One that is
    /// not named does not, whatever the reason (saving is off, no key, no room, a disk that is too slow). Takes at most
    /// <see cref="ScreensBeforeUpdate"/>, and throws only when <paramref name="ct"/> says so.
    /// </summary>
    internal async Task<IReadOnlySet<string>> SaveBeforeUpdateAsync(IReadOnlySet<string>? moved, CancellationToken ct = default)
    {
        var limit = ScreensBeforeUpdateForTests ?? ScreensBeforeUpdate;
        var saved = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        // A write on a stuck disk does not come back: it is left behind, and what was saved until then is the answer.
        try { await OnItsOwnThread(() => KeepWhatIsCutOff(moved, limit, saved)).WaitAsync(limit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { ServerLog.Log($"restart-screens: not every screen was saved within {limit.TotalSeconds:0}s, before an update"); }
        return saved.Keys.ToHashSet(StringComparer.Ordinal);
    }

    /// <param name="saved">Told each terminal whose screen is on disk.</param>
    private void KeepWhatIsCutOff(IReadOnlySet<string>? moved, TimeSpan limit, ConcurrentDictionary<string, bool>? saved)
    {
        if (HandedOver) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Beside a pass, that pass could forget that the user closed a terminal whose screen is in hand here. One that is stuck is not waited for.
        var alone = Monitor.TryEnter(_restartRecordPass, limit / 4);
        try
        {
            if (!_restartScreens.Begin()) return;
            var late = 0;
            foreach (var p in _processHandler.LiveProcesses())
            {
                if (moved?.Contains(p.Id) == true || !SavesTextOf(p)) continue;
                // A stop comes by here more than once.
                if (_restartScreens.IsSaved(p.Id, p.Pump.ScreenRevision)) { saved?.TryAdd(p.Id, true); continue; }
                if (sw.Elapsed > limit) { late++; continue; }
                try
                {
                    if (p.Pump.TryPastRows(PastText.MaxLines) is { } past && _restartScreens.Save(p.Id, past.Rows, past.Revision, p.ProgramInFront() is not null))
                        saved?.TryAdd(p.Id, true);
                }
                catch (Exception ex) { ServerLog.Log($"restart-screens: the screen of {Short(p.Id)} was not read ({ex.GetType().Name})"); }
            }
            if (late > 0) ServerLog.Log($"restart-screens: no time for {late} terminal(s) at the stop; what the last pass saved of them stands");
        }
        catch (Exception ex) { ServerLog.Log($"restart-screens: not saved at the stop ({ex.GetType().Name})"); }
        finally { if (alone) Monitor.Exit(_restartRecordPass); }
    }

    /// <summary>
    /// The terminals whose text is saved before they are cut off: plain shells of this computer. A replace asks about these and no others:
    /// a try to save any other never succeeds.
    /// </summary>
    private bool SavesTextOf(ManagedProcess p) =>
        !p.IsReadOnly && p.HasScreen && PlainShell.Is(p.Model.Command, p.Model.Args) && !IsOnAnotherComputer(p);

    /// <summary>Its shell is on another computer, which this one's restart does not end; and its folder is not one of ours.</summary>
    private bool IsOnAnotherComputer(ManagedProcess p) =>
        BeagleTerm.Sessions.ConnectionKinds.IsOnAnotherComputer(ManagersToHand([p.Model.SessionManagerId]).FirstOrDefault()?.ConnectionKind);

    /// <summary><see cref="RestartEntryOf"/>, which never throws: one terminal that cannot be described costs no other its place, nor its own start.</summary>
    private RestartEntry? DescribedOrNull(ManagedProcess p)
    {
        try { return RestartEntryOf(p); }
        catch (Exception ex)
        {
            ServerLog.Log($"restart-record: {Short(p.Id)} was not described ({ex.GetType().Name})");
            return null;
        }
    }

    private RestartEntry? RestartEntryOf(ManagedProcess p)
    {
        if (IsOnAnotherComputer(p)) return null;
        var (conversation, resume) = ConversationIn(p);
        var front = p.ProgramInFront();
        // Run again as it was typed, an agent starts another conversation: what is offered is the one it had.
        if (resume is not null && front is not null) front = new(resume, Partial: false);
        return RestartEntry.Of(_processHandler.DescribeForHandover(p, -1, -1, screen: null), _processHandler.WorkCwdOf(p),
            _processHandler.NameOf(p.Id), front, conversation) with { Chat = !p.HasScreen };
    }

    /// <summary>The conversation of a <c>/claude</c> chat, or of the Claude a shell runs and the line that resumes it; null for anything else.</summary>
    private (string? Conversation, IReadOnlyList<string>? Resume) ConversationIn(ManagedProcess p)
    {
        if (p.CurrentResume is { } reported && ShellAgentResume.ConversationId(reported.Argv) is { } id) return (LedgerKinds.Conversation("claude", id), reported.Argv);
        if (p.DetectedAgent is not "claude" || p.Model.Pid is not (> 0 and var root)) return (null, null);
        var now = Environment.TickCount64;
        if (!_shellConversations.TryGetValue(p.Id, out var known) || now - known.At >= RestartRecordInterval.TotalMilliseconds)
            _shellConversations[p.Id] = known = (ShellAgentResume.Find(root, p.ProcessTable(), _processHandler.ClaudeProjectsRoot(), p.CwdReader.CwdOf, DateTime.UtcNow).Argv, now);
        return known.Argv is { } argv && ShellAgentResume.ConversationId(argv) is { } found ? (LedgerKinds.Conversation("claude", found), argv) : (null, null);
    }
}
