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

    /// <summary>
    /// Arms auto-continue for a spawn that just started. A restart that names a recorded casualty
    /// (<paramref name="continueOf"/>) takes the record, and the record decides — it was taken at the announcement,
    /// before the shutdown note made the agent park, which the conversation's own tail cannot tell. Otherwise the
    /// spawn's own <c>autoContinue</c> request, on the conversation's evidence.
    /// </summary>
    private void ArmAutoContinue(ManagedProcess managed, (AutoContinueRequest Request, CutEvidence Evidence)? armed, string? continueOf = null)
    {
        if (continueOf is not null && Ledger?.Take(continueOf) is { } decision)
        {
            if (!decision.Continue)
            {
                ServerLog.Log($"autoContinue: {managed.Id} (restart of {continueOf}) not armed: {decision.Why}");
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

    private void PostAutoContinueNote(string processId, string title, string markdown, bool withTurnOff)
    {
        if (_autoContinueNotes is not { } store) return;
        var id = AutoContinueNotePrefix + Interlocked.Increment(ref _autoContinueNoteSeq);
        var data = JsonSerializer.SerializeToElement(new { markdown });
        List<SurfaceAction> actions = withTurnOff
            ? [new SurfaceAction(AutoContinueTurnOffAction, "Turn off for this agent", null, new SurfaceEffect("event", null, null), null)]
            : [];
        // The consent carrier: the daemon's own, which no emitter may update or close.
        var record = new SurfaceRecord(id, processId, new SurfaceEmitter(UserConsent.Carrier, "BeagleTerm", null),
            UserConsent.Carrier, "markdown", title, "pinned", data, actions, "fresh", store.NextSeq(), DateTime.UtcNow,
            markdown.Length + 256);
        if (store.Put(record, byUser: true) != SurfaceStore.PutResult.Ok)
            ServerLog.Log($"autoContinue: note on {processId} not posted");
    }

    private void Notify(string processId, string title, string body, string reason)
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
            new { title = Events.EventTypes.Bound(title, 256), body = Events.EventTypes.Bound(body), reason });
    }

    private static string Escape(string s) =>
        string.Concat(s.Select(c => c is '*' or '_' or '`' or '[' or ']' or '\\' or '<' or '>' ? "\\" + c : c.ToString()));
}
