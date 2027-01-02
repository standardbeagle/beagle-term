using BeagleTerm.Layout;
using BeagleTerm.Store;

namespace BeagleTerm.SessionServer;

/// <summary>One record a shutdown could not end. <c>Reason</c> is fixed text, safe to show.</summary>
internal sealed record DesktopStopFailure(string Id, string Kind, string Reason)
{
    /// <summary>Not shown to be this host's, so only something that reaches the recorded host can end it.</summary>
    public bool Elsewhere { get; init; }
}

/// <summary>
/// What <see cref="DesktopWorkStop.StopAsync"/> did with a desktop's recorded work: which records
/// ended (or were proven gone), which processes and shells the stop rule kept because something
/// this desktop does not show still uses them, which records the caller said it had stopped on
/// another host, and what could not be ended. Any failure keeps the desktop. <c>Abandoned</c> is what
/// could not be ended and the user had agreed to leave: named records only, never a blanket pass.
/// </summary>
internal sealed record DesktopStopVerdict(
    IReadOnlyList<string> Stopped,
    IReadOnlyList<string> KeptForOtherDesktops,
    IReadOnlyList<string> StoppedElsewhere,
    IReadOnlyList<DesktopStopFailure> Failures,
    IReadOnlyList<string> Abandoned)
{
    public bool Complete => Failures.Count == 0;
}

/// <summary>
/// The work half of <c>desktop.shutdown</c>: ends what a desktop's rows record on THIS host,
/// through the same code the stop RPCs run (<see cref="SmRpcHandler.StopAsync"/> for terminals
/// and shells, <c>acp.close</c>'s teardown for chats), never a copy.
///
/// <para>
/// <b>What it names</b> is <see cref="DesktopStopNames"/>, the rule the GUI's shutdown shares: the
/// desktop's daemon processes and the shells its own tabs own. A manager that also runs terminals
/// another desktop shows is kept for them by <see cref="SessionManagerStopRule"/>; that is the rule
/// working, reported as kept, and it does not stop this desktop's rows from being forgotten.
/// </para>
///
/// <para>
/// <b>What is this host's.</b> A desktop's rows can name work on another host (a tab connected to
/// WSL on a desktop the Windows daemon owns). This daemon ends a record only when it can show the
/// record is its own: the work is live here, <see cref="OwnHostProof"/> proves it, or —
/// on the local daemon — the record names no remote host. Anything else is ended only if the
/// caller says it ended it (<c>stopped</c>: the GUI, which reaches every host through its bridges,
/// passes what it stopped there); otherwise it is a failure and the desktop is kept. A record this
/// daemon cannot place is never forgotten on a guess: forgetting it would leave its work running
/// with nothing on any desktop pointing at it.
/// </para>
///
/// <para>
/// <b>Ownership.</b> The per-client <see cref="OwnershipGuard"/> is not asked. It stops one window
/// ending another's terminal by id alone; here nothing is addressed by a bare id — the daemon's
/// own record of the desktop names the work, and the windows showing that desktop are told it is
/// gone (<c>desktop.changed</c>). Requiring the caller to hold every terminal would make
/// <c>bctl desktop shutdown</c> fail whenever the window is open.
/// </para>
/// </summary>
internal sealed class DesktopWorkStop(SmRpcHandler sm, AcpRpcHandler? acp, bool localHost,
    TranscriptStore? resumeStore = null, OwnHostProof? own = null,
    Func<string, (string? ProcessId, bool UnderWay)>? startOf = null, Func<string, string?>? tileOf = null,
    Func<string, (string? ProcessId, bool UnderWay)>? continuedBy = null, Func<string, string, bool>? onAnother = null,
    Func<string, (IReadOnlyList<string> ProcessIds, bool UnderWay)>? inlineOf = null)
{
    /// <summary>
    /// The process <paramref name="tile"/> runs. Its row is written by a window, which hears of a start after it was made:
    /// after a restart the row names the process before, and a stop that went by it left the new one running on no desktop.
    /// A process that another tile's row names is that tile's, whatever this one's session says.
    /// </summary>
    private string? ProcessOf(ProcessSnapshot tile) => tile.Type != "pty" ? null
        : startOf?.Invoke(tile.Id).ProcessId is { Length: > 0 } started && !IsOfAnotherTile(started, tile) ? started
        : tile.DaemonProcessId is { Length: > 0 } recorded ? recorded : null;

    private bool IsOfAnotherTile(string processId, ProcessSnapshot tile) => tileOf?.Invoke(processId) is { } other && other != tile.Id;

    /// <summary>
    /// What an inline terminal of <paramref name="desktop"/> was restarted as, when its record still names the one that was
    /// cut off. One that another desktop records is that one's.
    /// </summary>
    private string? ContinuationOf(AttachmentSnapshot a, DesktopSnapshot desktop) => !DesktopStopNames.IsProcessAttachment(a) ? null
        : continuedBy?.Invoke(a.Id).ProcessId is { } now && onAnother?.Invoke(now, desktop.Id) != true ? now : null;

    /// <summary>
    /// The inline terminals that were started here for a console of <paramref name="desktop"/> and that its rows do not name: a
    /// window records one only after it has heard of its start. One that another desktop records is that one's.
    /// </summary>
    private List<string> Unrecorded(DesktopSnapshot desktop)
    {
        if (inlineOf is null) return [];
        var recorded = DesktopStopNames.Processes(desktop).ToHashSet(StringComparer.Ordinal);
        return [.. desktop.Processes.SelectMany(p => inlineOf(p.Id).ProcessIds)
            .Where(id => !recorded.Contains(id) && sm.Holds(SmStopSelector.Process(id)) && onAnother?.Invoke(id, desktop.Id) != true)];
    }

    /// <summary>
    /// Whether a terminal of <paramref name="desktop"/> runs here, or is being started in a session that stays. Asked after
    /// the stop and again just before the rows go: a tile can be started again after its own stop, while others are still
    /// being stopped, and nothing would point at it any more.
    /// </summary>
    public bool StillRuns(DesktopSnapshot desktop, IReadOnlySet<string> abandoned)
        => desktop.Processes.Any(p => !abandoned.Contains(p.Id) && StillRuns(p))
            || (desktop.Attachments ?? []).Any(a => !abandoned.Contains(a.Id) && StillRuns(a, desktop))
            || Unrecorded(desktop).Any(id => !abandoned.Contains(id) && sm.Runs(id));

    private bool StillRuns(AttachmentSnapshot a, DesktopSnapshot desktop) => DesktopStopNames.IsProcessAttachment(a)
        && ((ContinuationOf(a, desktop) is { } process && sm.Runs(process))
            || (continuedBy?.Invoke(a.Id).UnderWay == true && desktop.Processes.FirstOrDefault(p => p.Id == a.OwnerProcessId) is { } owner
                && sm.Holds(SmStopSelector.Key(DesktopStopNames.ShellKey(owner)))));

    private bool StillRuns(ProcessSnapshot p) => (p.Type == "pty" && ProcessOf(p) is { } process && sm.Runs(process))
        || (((p.Type == "pty" && startOf?.Invoke(p.Id).UnderWay == true) || inlineOf?.Invoke(p.Id).UnderWay == true)
            && sm.Holds(SmStopSelector.Key(DesktopStopNames.ShellKey(p))));

    private readonly OwnHostProof _own = own ?? new OwnHostProof(null, resumeStore, byAddress: false);

    /// <summary>Told of every terminal and chat this ended or let go of, a lost one included.</summary>
    internal Action<string>? Ended { get; init; }

    /// <summary>
    /// Shutting a desktop down is the user ending its work, so the resume records of what it stopped go
    /// with it (<see cref="ProgramResumeStore"/>) — including a casualty of an earlier daemon, whose
    /// record no live process would ever forget.
    /// </summary>
    private void ForgetResume(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (resumeStore is not null) ProgramResumeStore.Forget(resumeStore, id);
        Ended?.Invoke(id);
    }

    private static readonly Func<string?, bool> AnyHolder = _ => true;

    /// <param name="onOwnerHost">
    /// Records the caller routed to THIS daemon's host (the GUI, which owns the transport decision:
    /// a remote daemon cannot tell its own URI from another host's of the same kind). A record so
    /// placed whose work is not live here is gone — this daemon holds all of its host's work — so it
    /// is stopped by its key here (which answers found:false) instead of counted as unplaceable.
    /// </param>
    /// <param name="abandoned">
    /// Records the user confirmed leaving behind (their host cannot be reached). Each is still tried — anything
    /// live here is ended here — but one that cannot be ended does not keep the desktop.
    /// </param>
    public async Task<DesktopStopVerdict> StopAsync(DesktopSnapshot desktop, IReadOnlySet<string> stoppedElsewhere,
        CancellationToken ct, IReadOnlySet<string>? onOwnerHost = null, IReadOnlySet<string>? abandoned = null)
    {
        onOwnerHost ??= new HashSet<string>();
        var stopped = new List<string>();
        var kept = new List<string>();
        var elsewhere = new List<string>();
        var failures = new List<DesktopStopFailure>();
        var running = desktop.Processes.ToDictionary(p => p, ProcessOf, ReferenceEqualityComparer.Instance);
        var continued = (desktop.Attachments ?? []).ToDictionary(a => a, a => ContinuationOf(a, desktop), ReferenceEqualityComparer.Instance);
        var unrecorded = Unrecorded(desktop).Except(continued.Values.OfType<string>()).ToList();
        var started = running.Values.Concat(continued.Values).OfType<string>().Concat(unrecorded).ToList();
        var stop = StopRequest.Naming(DesktopStopNames.Named(desktop).Concat(started));
        // One of them may end with another before its own stop, in whichever session it runs.
        using var closing = sm.MarkClosing(DesktopStopNames.Processes(desktop).Concat(started));

        // Attachments first, as the GUI does: an inline terminal or chat ends by its own id before
        // its owner's manager is asked to stop.
        foreach (var a in desktop.Attachments ?? [])
        {
            if (!DesktopAttachmentKinds.IsSession(a.Kind)) continue;
            try
            {
                var owner = desktop.Processes.FirstOrDefault(p => p.Id == a.OwnerProcessId);
                var (kind, uri) = a.SourceKind is not null || a.SourceUri is not null ? (a.SourceKind, a.SourceUri)
                    : owner is not null ? (owner.SourceKind, owner.SourceUri) : ("?", null);
                // A Copilot SDK chat (legacy) has nothing running anywhere since the SDK was removed: the record is
                // all there is, so it ends here without a stop. Its transcript stays on disk (core data).
                if (a.Kind == DesktopAttachmentKinds.Copilot)
                {
                    ForgetResume(a.Id);
                    stopped.Add(a.Id);
                    continue;
                }
                var live = DesktopStopNames.IsProcessAttachment(a)
                    ? sm.Holds(SmStopSelector.Process(a.Id)) || (continued[a] is { } restarted && sm.Holds(SmStopSelector.Process(restarted)))
                    : acp?.Holds(a.Id) == true;
                if (!live && !onOwnerHost.Contains(a.Id) && !IsLocalTab(kind, uri) && !_own.Proves(a, owner))
                {
                    Place(a.Id, a.Kind, stoppedElsewhere, elsewhere, failures);
                    continue;
                }
                if (DesktopStopNames.IsProcessAttachment(a))
                {
                    await sm.StopAsync(SmStopSelector.Process(a.Id), stop, AnyHolder, ct);
                    if (continued[a] is { } now)
                    {
                        await sm.StopAsync(SmStopSelector.Process(now), stop, AnyHolder, ct);
                        ForgetResume(now);
                    }
                }
                else
                {
                    if (acp is null) throw new InvalidOperationException();
                    await acp.CloseIfHeldAsync(a.Id, ct);
                }
                ForgetResume(a.Id);
                stopped.Add(a.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                RpcErrorScrub.LogFault("desktop shutdown: attachment", ex);
                failures.Add(new DesktopStopFailure(a.Id, a.Kind, "It could not be stopped"));
            }
        }

        foreach (var id in unrecorded)
        {
            try
            {
                await sm.StopAsync(SmStopSelector.Process(id), stop, AnyHolder, ct);
                ForgetResume(id);
                stopped.Add(id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                RpcErrorScrub.LogFault("desktop shutdown: inline terminal", ex);
                failures.Add(new DesktopStopFailure(id, DesktopAttachmentKinds.Pty, "It could not be stopped"));
            }
        }

        foreach (var p in desktop.Processes)
        {
            try
            {
                // A browser, viewer or panel tile is a view in the window: nothing on any host to stop.
                if (DesktopStopNames.IsWindowView(p)) continue;
                if (p.Type is not ("powershell" or "pty"))
                {
                    if (p.State != "exited")
                        failures.Add(new DesktopStopFailure(p.Id, p.Type, "Unknown kind of desktop process"));
                    continue;
                }
                var key = DesktopStopNames.ShellKey(p);
                var process = running[p];
                var live = sm.Holds(SmStopSelector.Key(key))
                    || (process is not null && sm.Holds(SmStopSelector.Process(process)));
                if (!live && !onOwnerHost.Contains(p.Id) && !IsLocalTab(p.SourceKind, p.SourceUri) && !_own.Proves(p))
                {
                    Place(p.Id, p.Type, stoppedElsewhere, elsewhere, failures);
                    continue;
                }

                // A desktop PTY tile names the exact daemon process it runs: stopped by id first, so
                // ending it never depends on which manager the key resolves to today.
                if (process is not null)
                    await sm.StopAsync(SmStopSelector.Process(process), stop, AnyHolder, ct);
                var result = await sm.StopAsync(SmStopSelector.Key(key), stop, AnyHolder, ct);
                if (result.Retained)
                {
                    // A process that is still starting has no id to be ended by, and one that started since the stop
                    // began was not named: either would run on with no desktop. Trying again ends it.
                    if ((DesktopStopNames.OwnsItsShell(p) && result.Starting) || StillRuns(p))
                    {
                        failures.Add(new DesktopStopFailure(p.Id, p.Type,
                            "A terminal was just started in its session, or is about to start; try again when it runs"));
                        continue;
                    }
                    // The rule kept the manager for terminals this desktop does not show — unless
                    // this tile's own work is among them: a PTY tile with no recorded daemon process
                    // could not be named, so a kept process nobody knows the tile of may be its own, still running.
                    if (p.Type == "pty" && process is null
                        && result.KeptProcessIds.Any(id => !IsOfAnotherTile(id, p) && onAnother?.Invoke(id, desktop.Id) != true))
                    {
                        failures.Add(new DesktopStopFailure(p.Id, p.Type,
                            "Its session holds other terminals and its own process could not be identified"));
                        continue;
                    }
                    kept.AddRange(result.KeptProcessIds);
                }
                // An old URI-keyed manager cannot be attributed to a key that is not indexed. The
                // GUI resolves that with the live binding it holds and says so in `stopped`.
                if (!result.Found && result.KeylessSessionsPresent && !stoppedElsewhere.Contains(p.Id))
                {
                    failures.Add(new DesktopStopFailure(p.Id, p.Type,
                        "A legacy session on this host cannot be attributed to it"));
                    continue;
                }
                ForgetResume(process);
                if (p.Type == "pty" && p.DaemonProcessId != process) ForgetResume(p.DaemonProcessId);
                stopped.Add(p.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                RpcErrorScrub.LogFault("desktop shutdown: process", ex);
                failures.Add(new DesktopStopFailure(p.Id, p.Type, "It could not be stopped"));
            }
        }

        var left = abandoned is null ? [] : failures.Where(f => abandoned.Contains(f.Id)).Select(f => f.Id).ToList();
        return new DesktopStopVerdict(stopped, kept.Distinct(StringComparer.Ordinal).ToList(), elsewhere,
            failures.Where(f => !left.Contains(f.Id)).ToList(), left);
    }

    /// <summary>A record this daemon cannot show is its own: ended by the caller, or a failure.</summary>
    private static void Place(string id, string kind, IReadOnlySet<string> stoppedElsewhere,
        List<string> elsewhere, List<DesktopStopFailure> failures)
    {
        if (stoppedElsewhere.Contains(id)) elsewhere.Add(id);
        else failures.Add(new DesktopStopFailure(id, kind,
            "It runs on another host, or on one this host cannot verify, and only a BeagleTerm window can reach it") { Elsewhere = true });
    }

    /// <summary>
    /// On the local daemon, a record naming no remote host is a local tab. Every other record needs
    /// proof (<see cref="OwnHostProof"/>).
    /// </summary>
    /// <summary>Whether a tile's row is this host's own, whatever address it names (<see cref="OwnHostProof"/>).</summary>
    internal bool ProvesOwn(ProcessSnapshot p) => _own.Proves(p);

    /// <summary>Whether this daemon is the one on the window's own computer, whose rows name no host.</summary>
    internal bool OnWindowsComputer => localHost;

    private bool IsLocalTab(string? kind, string? uri) => localHost && kind is (null or "local") && string.IsNullOrEmpty(uri);
}
