using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.spawn {autoContinue: {text, cut}}</c>: a resume of an agent whose turn a daemon restart cut
/// (<see cref="AutoContinue"/>). The evidence is read before the spawn, the coordinator is armed once the
/// process runs, and what it did is told on the terminal: a daemon-owned pinned note with
/// [Turn off for this agent], and <c>process.notify {reason:"auto-continued"}</c> to the holder.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The note's id prefix, reserved through <see cref="SurfaceRpcHandler.RegisterDaemonQuestions"/>.</summary>
    internal const string AutoContinueNotePrefix = "beagle-autocontinue-";
    internal const string AutoContinueTurnOffAction = "turn-off";

    /// <summary>The coordinator, once wired; null spawns ignore <c>autoContinue</c>.</summary>
    internal AutoContinue? AutoContinue { get; set; }

    /// <summary>Where Claude Code keeps its conversations on this host. Test seam.</summary>
    internal Func<string> ClaudeProjectsRoot { get; set; } = ClaudeSessionDirectory.DefaultProjectsRoot;

    private SurfaceStore? _autoContinueNotes;
    private long _autoContinueNoteSeq;

    /// <summary>The spawn's request and its evidence, read before the program runs; null when not asked or off.</summary>
    private (AutoContinueRequest Request, CutEvidence Evidence)? AutoContinueBeforeSpawn(JsonRpcRequest request,
        string command, string[]? args, string? cwd)
    {
        if (AutoContinue is not { Enabled: true } || AutoContinue.Parse(request.GetParam("autoContinue")) is not { } ask)
            return null;
        try { return (ask, AutoContinue.Evidence(ClaudeProjectsRoot(), command, args, cwd, DateTime.UtcNow)); }
        catch (Exception ex)
        {
            ServerLog.Log($"autoContinue: evidence not read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// What a stop or replace cut off, as the daemon that went recorded it (<see cref="Shutdown.ShutdownLedger"/>):
    /// a restart naming a record (<c>process.spawn {continueOf}</c>) takes it. Null when not wired.
    /// </summary>
    internal Shutdown.ShutdownLedger? Ledger { get; set; }

    /// <summary>What ran when a daemon went without a word (<see cref="Shutdown.RestartRecord"/>). The ledger's word comes first.</summary>
    internal Shutdown.RestartRecord? RestartRecord { get; set; }

    /// <summary>What the restart record is to say of a terminal that runs here; null for one on another computer, or that could not be described.</summary>
    internal Func<ManagedProcess, Shutdown.RestartEntry?>? DescribeForRestart { get; set; }

    /// <summary>What lost terminals showed last (<see cref="Shutdown.RestartScreens"/>). Null when not wired.</summary>
    internal Shutdown.RestartScreens? RestartScreens { get; set; }

    /// <summary>
    /// The saved lines of the terminal this one reopens, in front of everything it will print. Before anything can find or read
    /// it, so no pass saves its screen without them. The terminal whose file they came from; null when nothing is shown.
    /// After an announced stop or an update the ledger answers, and only for what opens again as a shell.
    /// </summary>
    internal string? ShowPastOf(string? continueOf, ManagedProcess managed, int rows)
    {
        if (continueOf is null || !managed.HasScreen || RestartScreens is not { } screens) return null;
        var lost = RestartRecord?.Peek(continueOf);
        var cut = lost is null && Ledger?.Peek(continueOf) is { Back: Shutdown.ComesBack.Shell } decision ? decision : null;
        if (lost is null && cut is null) return null;
        // An agent that is resumed in the shell is typed in again: that command is not "not run again".
        var showsCommand = cut is null ? lost!.Entry is { Shell: true, Conversation: null } : cut.ShellResume is not { Count: > 0 };
        var now = DateTimeOffset.UtcNow;
        foreach (var from in new[] { continueOf, RestartRecord?.ScreenOf(continueOf) })
        {
            if (from is null || screens.Read(from) is not { Rows.Length: > 0 } past) continue;
            var said = cut is null ? ReopenedLine(lost!, now) : ReopenedLine(cut, now);
            if (showsCommand && past.Command is { } command) said += "\nLast command, not run again: " + command;
            // Only a Windows console clears the screen before its first line.
            return managed.Pump.SeedPast(Shutdown.PastText.AsSeed(past.Rows, said, rows, intoScrollback: OperatingSystem.IsWindows())) ? from : null;
        }
        return null;
    }

    /// <summary>The same line for a terminal that a stop or an update of BeagleTerm ended.</summary>
    internal static string ReopenedLine(Shutdown.LedgerDecision cut, DateTimeOffset now) =>
        $"Reopened after {(cut.Action == Shutdown.ShutdownPlanner.ActionReplace ? "an update" : "a stop")} of BeagleTerm at {ViewerFormatsBook.Here.Clock(cut.At, now)}";

    /// <summary>The line under what the terminal showed before: when the computer restarted, if it is proven that it did.</summary>
    internal static string ReopenedLine(Shutdown.LostWork lost, DateTimeOffset now)
    {
        var what = lost.Entry.Shell ? "Reopened" : "Run again";
        return lost.RestartedAt is { } at
            ? $"{what} after a restart at {ViewerFormatsBook.Here.Clock(at, now)}"
            : $"{what} at {ViewerFormatsBook.Here.Clock(now, now)}. The lines above are from before.";
    }

    /// <summary>A terminal opened, went or moved to another folder. Called on the output path: it only sets a write going.</summary>
    internal Action? RestartFactsChanged { get; set; }

    /// <summary>The user closed this terminal or chat, running or lost: nothing is kept of it.</summary>
    internal Action<string>? ClosedByUser { get; set; }

    /// <summary>The words typed into an agent a replace (or a stop) cut off, once it is back at its prompt.</summary>
    internal static string ContinueText(string action) => action switch
    {
        Shutdown.ShutdownPlanner.ActionReplace => "BeagleTerm's session server was replaced by a newer build and is back. Continue what you were doing.",
        Shutdown.ShutdownLedger.ActionCancelled => "BeagleTerm's session server update was called off; nothing was stopped. Continue what you were doing.",
        _ => "BeagleTerm's session server was restarted and is back. Continue what you were doing.",
    };

    /// <summary>The spawn's <c>continueOf</c>: the lost terminal's id on the daemon that went, when this restarts one.</summary>
    internal static string? ContinueOf(JsonRpcRequest request) =>
        request.GetStringParam("continueOf") is { Length: > 0 and <= 64 } id && !id.Any(char.IsControl) ? id : null;

    /// <summary>The same request, for a client that may not go on as what it named.</summary>
    private static JsonRpcRequest WithoutContinueOf(JsonRpcRequest request) =>
        request.Params is { ValueKind: JsonValueKind.Object } p
            ? request with { Params = JsonSerializer.SerializeToElement(p.EnumerateObject().Where(x => x.Name != "continueOf").DistinctBy(x => x.Name).ToDictionary(x => x.Name, x => x.Value)) }
            : request;

    /// <summary>A lost terminal or chat was started again: its id, and the new one's.</summary>
    internal Action<string, string>? Reopened { get; set; }

    /// <summary>
    /// The record a restart names (<c>process.spawn {continueOf}</c>), taken as soon as the program runs — once: a second
    /// spawn naming it finds nothing. Taken before the spawn's reply, which tells a pipes chat (<c>/claude</c>) what to
    /// send to continue: a pipe has no prompt for the daemon to type at, so its window sends it (<see cref="ContinueFor"/>).
    /// A line that resumes an agent in the shell stays recorded, under <paramref name="heldBy"/>, until it is typed.
    /// </summary>
    internal Shutdown.LedgerDecision? TakeContinuation(string? continueOf, bool autoContinueOff = false, string? heldBy = null, bool heldByShell = false, string? pastOf = null)
    {
        if (continueOf is null) return null;
        if (heldBy is not null && !_processIndex.ContainsKey(continueOf)) Reopened?.Invoke(continueOf, heldBy);
        // After a restart of the computer the record says what a shell was running, and offers it: a line held here too
        // would offer it twice.
        var told = RestartRecord?.Peek(continueOf) is { EndedEverything: true };
        // Whichever of the two answers, the terminal is back: the other must not answer for it later. The record is written before the
        // ledger lets go: were the power to fail between them the other way round, nothing on disk would lead to the saved lines.
        if (heldBy is null) RestartRecord?.Forget(continueOf);
        else RestartRecord?.MoveTo(continueOf, heldBy, pastOf,
            pastOf is not null && _processIndex.TryGetValue(heldBy, out var managed) ? DescribeForRestart?.Invoke(managed) : null);
        var decision = Ledger?.Take(continueOf, told ? null : heldBy, autoContinueOff, heldByShell);
        if (told && decision is not null) decision = decision with { ShellResume = null, Then = null };
        return WithholdWhenOff(decision, autoContinueOff);
    }

    /// <summary>
    /// What the first start of a cut-off terminal asked for, on the run that takes its place, whoever starts it: that it may be
    /// run again, that it may not (<c>--once</c>, bound to its parent), and who hears how it ends. A window's press sends none of it.
    /// </summary>
    private void KeepWhatItsStartAskedFor(ManagedProcess managed, Shutdown.LedgerDecision cut, JsonRpcRequest request)
    {
        if (cut.Back == Shutdown.ComesBack.Asked) managed.Rerun = true;
        if (cut.RunOnce) managed.RunOnce = true;
        // Its parent is gone, so nothing ends it now; it still must not be started by itself after the next stop.
        if (cut.EndsWithParent) managed.EndsWithParent = true;
        if (cut.Relaunch is not null) managed.RelaunchSpec ??= Shutdown.OperationRelaunch.SpecOf(request.Params);
        if (cut.ReportTo is { } parent)
            _reportTo.TryAdd(managed.Id, (SuccessorOf(parent) ?? parent, Bounded(managed.Model.Args.Count > 0 ? managed.Model.Command + " " + string.Join(' ', managed.Model.Args) : managed.Model.Command)));
        CameBackAs(cut.ProcessId, managed.Id);
    }

    /// <summary>
    /// A cut-off operation that runs again, whoever started it again (this daemon, a window): it counts on from the run
    /// before, and the ids of the earlier runs answer with it, so a waiter on the old id gets this run's result.
    /// </summary>
    private void ContinueOperation(ManagedProcess managed, Shutdown.LedgerDecision cut)
    {
        var prior = cut.PriorOperationIds.Append(OperationStore.IdForProcess(cut.ProcessId))
            .TakeLast(Shutdown.ShutdownLedger.MaxPriorOperationIds).ToList();
        managed.RelaunchAttempt = cut.NextAttempt;
        managed.PriorOperationIds = prior;
        _operations?.Redirect(prior, OperationStore.IdForProcess(managed.Id), cut.NextAttempt);
    }

    /// <summary>
    /// The user's setting (<c>process.spawn {autoContinue: false}</c>) applied to a taken record: it is still this
    /// restart's — a claude in a shell is still resumed — but nothing is typed or sent to continue it.
    /// </summary>
    internal static Shutdown.LedgerDecision? WithholdWhenOff(Shutdown.LedgerDecision? decision, bool autoContinueOff) =>
        !autoContinueOff || decision is null ? decision
            : (decision.Continue ? decision with { Continue = false, Why = "auto-continue is off for this window" } : decision) with { Then = decision.Then?.NotContinued() };

    /// <summary>The spawn's <c>autoContinue: false</c>: the user turned auto-continue off.</summary>
    internal static bool AutoContinueOff(JsonRpcRequest request) =>
        request.GetParam("autoContinue") is { ValueKind: JsonValueKind.False };

    /// <summary>The <c>continue</c> a spawn's reply carries for a pipes chat its window must continue; null otherwise.</summary>
    internal static object? ContinueFor(Shutdown.LedgerDecision? decision, bool usePty) =>
        !usePty && decision is { Continue: true } ? new { text = ContinueText(decision.Action), cut = decision.Cut } : null;

    /// <summary>
    /// Arms auto-continue for a spawn that just started. A restart that named a recorded casualty took its record
    /// (<paramref name="taken"/>), and the record decides — it was taken at the announcement, before the shutdown note
    /// made the agent park, which the conversation's own tail cannot tell. A shell that had a Claude inside gets that
    /// Claude resumed in it first (<see cref="Shutdown.ShellAgentResume"/>). Otherwise the spawn's own
    /// <c>autoContinue</c> request, on the conversation's evidence.
    /// </summary>
    internal void ArmAutoContinue(ManagedProcess managed, (AutoContinueRequest Request, CutEvidence Evidence)? armed,
        string? continueOf = null, Shutdown.LedgerDecision? taken = null)
    {
        if (continueOf is not null && taken is { } decision)
        {
            // Spawned AS the agent: it is the agent, nothing to type into a shell.
            var spawnedClaude = ClaudeResumeArgv.IsClaude(managed.Model.Command)
                || (decision.Agent is { } recorded && ActivityClassifier.ProgramName(managed.Model.Command)?.ToLowerInvariant() == recorded);
            if (decision.ShellResume is { Count: > 0 } resume && managed.HasScreen && !spawnedClaude)
            {
                _ = ResumeAgentInShellAsync(managed, new HeldShellResume(decision, resume));
                return;
            }
            // What ran in the shell last can't be typed back in, but a conversation was waiting behind it.
            if (HeldShellResume.From(decision.Then?.Waiting()) is not { } waiting) Ledger?.Release(managed.Id);
            else if (managed.HasScreen && !spawnedClaude) _ = ResumeAgentInShellAsync(managed, waiting);
            else GiveUpResume(managed, waiting, "This terminal runs an agent directly now, so there is no shell to type the command into.");
            if (decision.Agent is "claude" or "agy" && decision.ShellResumeWhy is { } why && !spawnedClaude)
                ServerLog.Log($"autoContinue: {managed.Id} (restart of {continueOf}) comes back as a shell: its {decision.Agent} could not be resumed ({why})");
            if (!decision.Continue)
            {
                ServerLog.Log($"autoContinue: {managed.Id} (restart of {continueOf}) not armed: {decision.Why}");
                return;
            }
            if (!managed.HasScreen)
            {
                ServerLog.Log($"autoContinue: {managed.Id} (restart of {continueOf}) is a pipe: its window sends the continuation ({decision.Why})");
                return;
            }
            ArmFromLedger(managed, decision);
            return;
        }
        if (armed is not { } a || AutoContinue is not { } coordinator || !managed.HasScreen) return;
        _ = coordinator.Arm(new ManagedProcessTarget(this, managed), a.Request, a.Evidence);
    }

    /// <summary>
    /// Arms the continuation the ledger decided on: the turn counts as open (the agent was working, waiting on the
    /// user, or nobody could tell), once per (recorded terminal, cut). The coordinator's guards all still apply:
    /// it types only at an idle prompt, never over the user's draft, and stands down on anyone's input.
    /// </summary>
    internal void ArmFromLedger(ManagedProcess managed, Shutdown.LedgerDecision decision)
    {
        if (AutoContinue is not { } coordinator)
        {
            ServerLog.Log($"autoContinue: {managed.Id} not armed: no coordinator");
            return;
        }
        if (!managed.HasScreen)
        {
            ServerLog.Log($"autoContinue: {managed.Id} not armed: no screen");
            return;
        }
        var (request, evidence) = LedgerContinuation(decision);
        ServerLog.Log($"autoContinue: {managed.Id} continues {decision.ProcessId} ({decision.Why})");
        _ = coordinator.Arm(new ManagedProcessTarget(this, managed), request, evidence);
    }

    /// <summary>The request and evidence a ledger decision arms: the turn counts as open, once per (recorded terminal, cut).</summary>
    internal static (AutoContinueRequest Request, CutEvidence Evidence) LedgerContinuation(Shutdown.LedgerDecision decision) =>
        (new AutoContinueRequest(ContinueText(decision.Action), decision.Cut),
         new CutEvidence(TurnAtCut.Open, "ledger:" + decision.ProcessId, "shutdown-ledger:" + decision.Why));

    /// <summary>
    /// Wires the coordinator's reports to the terminal: the pinned note (in <paramref name="surfaces"/>, whose
    /// action is answered here) and the holder's <c>process.notify</c>. Returns the registration to dispose.
    /// </summary>
    internal IDisposable WireAutoContinue(AutoContinue coordinator, SurfaceRpcHandler surfaces)
    {
        AutoContinue = coordinator;
        _autoContinueNotes = surfaces.Store;
        coordinator.Reported = OnAutoContinued;
        return surfaces.RegisterDaemonQuestions(AutoContinueNotePrefix, AnswerAutoContinueNote);
    }

    private void OnAutoContinued(AutoContinue.Report report)
    {
        var submitted = report.Outcome == AutoContinue.Outcome.Fired;
        var shown = report.Text.Length > 60 ? report.Text[..60] + "…" : report.Text;
        var markdown = submitted
            ? $"BeagleTerm typed **{Escape(shown)}** because this agent's work was cut off by a restart."
            : $"BeagleTerm typed **{Escape(shown)}** because this agent's work was cut off by a restart, " +
              "but it may **not have been submitted** — check the agent's input box.";
        PostAutoContinueNote(report.ProcessId, "Auto-continued", markdown, withTurnOff: true);
        Notify(report.ProcessId, "Auto-continued", submitted ? "Typed \"" + shown + "\" after a restart" : "Typed \"" + shown + "\" after a restart (not submitted)",
            "auto-continued");
    }

    /// <summary>The note's [Turn off for this agent] (or the window's dismiss, which only removes it).</summary>
    private bool AnswerAutoContinueNote(string ownerProcessId, string id, string? actionId)
    {
        if (_autoContinueNotes is not { } store || store.Get(ownerProcessId, id) is null) return false;
        if (id == ShellResumeNoteId) return AnswerResumeNote(store, ownerProcessId, actionId);
        if (actionId is null)
        {
            store.Remove(ownerProcessId, id, "dismissed");
            return true;
        }
        if (actionId != AutoContinueTurnOffAction) return false;
        AutoContinue?.TurnOff(ownerProcessId);
        store.Remove(ownerProcessId, id, "answered");
        PostAutoContinueNote(ownerProcessId, "Auto-continue off",
            "Auto-continue is off for this agent. Turn it back on in Settings.", withTurnOff: false);
        // The window keeps the per-pane setting: it hears this and records it.
        Notify(ownerProcessId, "Auto-continue off", "Auto-continue is off for this agent", "auto-continue-off");
        return true;
    }

    /// <summary>Test seam: the note's action, as the window's press reaches it.</summary>
    internal bool AnswerAutoContinueNoteForTest(string ownerProcessId, string id, string? actionId) =>
        AnswerAutoContinueNote(ownerProcessId, id, actionId);

    private void PostAutoContinueNote(string processId, string title, string markdown, bool withTurnOff) =>
        PutAutoContinueNote(AutoContinueNotePrefix + Interlocked.Increment(ref _autoContinueNoteSeq), processId, title, markdown, withTurnOff
            ? [new SurfaceAction(AutoContinueTurnOffAction, "Turn off for this agent", null, new SurfaceEffect("event", null, null), null)]
            : []);

    /// <summary>False when the store took no more notes; true without a store, where nobody reads any.</summary>
    private bool PutAutoContinueNote(string id, string processId, string title, string markdown, List<SurfaceAction> actions)
    {
        if (_autoContinueNotes is not { } store) return true;
        var data = JsonSerializer.SerializeToElement(new { markdown });
        // The consent carrier: the daemon's own, which no emitter may update or close.
        var record = new SurfaceRecord(id, processId, new SurfaceEmitter(UserConsent.Carrier, "BeagleTerm", null),
            UserConsent.Carrier, "markdown", title, "pinned", data, actions, "fresh", store.NextSeq(), DateTime.UtcNow,
            markdown.Length + 256);
        if (store.Put(record, byUser: true) == SurfaceStore.PutResult.Ok) return true;
        ServerLog.Log($"autoContinue: note on {processId} not posted");
        return false;
    }

    /// <param name="eventBody">What the event says instead: events are kept in a log file, where a command line may not go.</param>
    private void Notify(string processId, string title, string body, string reason, string? eventBody = null)
    {
        if (!_processIndex.TryGetValue(processId, out var managed)) return;
        if (TryGetOwnerClient(processId, out var owner))
            _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.notify", new
            {
                processId,
                sessionManagerId = managed.Model.SessionManagerId,
                title,
                body,
                reason,
            }), CancellationToken.None);
        Bus?.Emit(Events.EventTypes.ProcessNotify, EventSubjectOf(managed),
            new { title = Events.EventTypes.Bound(title, 256), body = Events.EventTypes.Bound(eventBody ?? body), reason });
    }

    private static string Escape(string s) =>
        string.Concat(s.Select(c => c is '*' or '_' or '`' or '[' or ']' or '\\' or '<' or '>' ? "\\" + c : c.ToString()));
}
