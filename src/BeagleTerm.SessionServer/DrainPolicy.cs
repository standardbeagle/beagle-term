using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which requests START NEW WORK on this daemon — the ones a draining daemon does not take.
///
/// <para>
/// <b>Why it exists.</b> A "Replace when idle" (an until-idle replace plan, <see cref="Shutdown.ShutdownPlanner"/>) proceeds
/// only once no terminal is working or waiting for input. While it waits, a new terminal started here is one more thing
/// to wait for, and on a busy host the replace never comes. So once such a plan is pending the daemon DRAINS: a request
/// that would start new work is answered with a structured <see cref="DrainingCode"/> refusal carrying the plan id, and
/// the window's backend holds it and starts it on the replacement daemon (or here, if the replace is cancelled or the
/// user says "start now on the current server", which it sends as <see cref="OverrideParam"/>).
/// </para>
/// <para>
/// <b>What is not new work.</b> Everything that keeps existing work going or only reads: attach, input, resize, list,
/// health, transcripts, desktop and layout writes, file and git reads, messages, operations, events. And work INSIDE an
/// existing terminal or session: <c>sm.exec</c> (a shell running its next command), <c>acp.input</c> /
/// <c>copilot.send</c> (an agent's next turn) — running terminals continue normally while the server drains.
/// </para>
/// <para>
/// <b>One place.</b> Every method the daemon serves is classified here, next to <see cref="DispatchOrdering"/>:
/// a method in a family that holds any new-work method (<see cref="MixedFamilies"/>) is named one by one, and every other
/// family is plumbing as a whole (<see cref="PlumbingFamilies"/>). <c>DrainPolicyTests</c> fails on a registered method
/// that is neither, so a new method — or a new family — has to say which it is before it ships. A plumbing family that
/// gains a method creating work moves to <see cref="MixedFamilies"/> with its members listed.
/// </para>
/// </summary>
internal static class DrainPolicy
{
    /// <summary>The refusal's JSON-RPC error code: new work refused because this daemon is draining for a replace.</summary>
    public const int DrainingCode = -32050;

    /// <summary>The refusal's <c>data.reason</c>.</summary>
    public const string DrainingReason = "draining";

    /// <summary>
    /// The request parameter that starts new work while draining: the pending plan's id, exactly ("start now on the
    /// current server", decided per request by the user). An override naming another plan is not one — a stale override
    /// must never bypass a newer drain.
    /// </summary>
    public const string OverrideParam = "drainOverride";

    /// <summary>Requests that create a terminal, a process, a pane or an agent conversation.</summary>
    private static readonly HashSet<string> NewWork = new(StringComparer.Ordinal)
    {
        "process.spawn",
        // A one-shot child run to completion is still a new process working on this host.
        "process.run",
        "session.create",
        // tmux split-window / new-window / respawn-pane: each starts a new program in a new or reused pane.
        "pane.split", "pane.newWindow", "pane.respawn",
        "acp.create", "ai.create", "copilot.create",
        // Only when it would build a NEW session manager (see IsNewWork); a reattach to a live one is plumbing.
        "sm.connect",
    };

    /// <summary>
    /// Members of the families that hold new work, which are NOT new work, named one by one: a new method in one of these
    /// families fails <c>DrainPolicyTests</c> until it is placed here or in <see cref="NewWork"/>.
    /// </summary>
    private static readonly HashSet<string> PlumbingInMixedFamilies = new(StringComparer.Ordinal)
    {
        // process.*: the stream of a terminal that already exists, its labels, and reads.
        "process.list", "process.createReadonly", "process.feed", "process.transcript", "process.kill", "process.input",
        "process.resize", "process.background", "process.foreground", "process.detach", "process.attach",
        "process.resume", "process.reportActivity", "process.listActivity", "process.preview", "process.settleOutcome",
        "process.look", "process.pressBadge", "process.watch", "process.unwatch", "process.unplaced",
        "process.resolvePath", "process.tag", "process.waitActivity", "process.openUrl", "process.ackOutput",
        // pane.*: reads and changes to panes that exist.
        "pane.list", "pane.windows", "pane.kill", "pane.setTitle", "pane.break", "pane.join", "pane.layout",
        "pane.renameWindow",
        // session.*: the legacy PTY id-space's stream and reads.
        "session.attach", "session.detach", "session.close", "session.list", "session.rename", "session.resize",
        "session.input",
        // sm.*: work INSIDE an existing session (exec is the shell's next command), its reads and its end.
        "sm.stop", "sm.attach", "sm.reconcile", "sm.exec", "sm.execRouted", "sm.cancel", "sm.getHistory",
        "sm.clearHistory", "sm.listProcesses", "sm.get-env", "sm.disconnect", "sm.getCompletions", "sm.getChildren",
        "sm.commandHelp", "sm.jobs.list", "sm.jobs.output", "sm.jobs.stop", "sm.jobs.remove", "sm.variable.get",
        "sm.widget.get", "sm.status", "sm.modules.list", "sm.modules.installed", "sm.modules.import",
        "sm.modules.remove", "sm.modules.addPath", "sm.modules.install", "sm.remoteSessions",
        // Agent conversations that exist: the next turn, answers, and their end.
        "acp.input", "acp.close", "acp.abort", "acp.permissionResponse", "acp.setConfigOption", "acp.list",
        "acp.attach", "acp.detach",
        "ai.input", "ai.close", "ai.list", "ai.attach", "ai.detach",
        "copilot.send", "copilot.abort", "copilot.kill", "copilot.listModels", "copilot.authStatus", "copilot.list",
        "copilot.attach", "copilot.detach", "copilot.permissionResponse",
    };

    /// <summary>The families that hold a new-work method: every member is named in one of the two sets above.</summary>
    internal static readonly string[] MixedFamilies = ["process.", "pane.", "session.", "sm.", "acp.", "ai.", "copilot."];

    /// <summary>
    /// Families none of whose methods starts work: reads, the daemon's own control, stores, and work inside an existing
    /// session (<c>ps.*</c> drives a session's runspace the way <c>sm.exec</c> does).
    /// </summary>
    internal static readonly string[] PlumbingFamilies =
    [
        "server.", "client.", "ps.", "template.", "events.", "fleet.", "operation.", "desktop.", "window.", "browser.",
        "msg.", "surface.", "check.", "project.", "notice.", "post.", "file.", "filetree.", "db.", "net.", "secret.",
        "git.", "capabilities.", "procinfo.", "code.", "paste.", "http.",
    ];

    /// <summary>Methods with no family that are plumbing: the handshake and liveness.</summary>
    private static readonly HashSet<string> PlumbingSingles = new(StringComparer.Ordinal) { "health", "auth" };

    /// <summary>Whether <paramref name="method"/> is classified at all (the invariant test).</summary>
    internal static bool IsClassified(string method)
    {
        if (NewWork.Contains(method) || PlumbingInMixedFamilies.Contains(method) || PlumbingSingles.Contains(method)) return true;
        if (MixedFamilies.Any(f => method.StartsWith(f, StringComparison.Ordinal))) return false;
        return PlumbingFamilies.Any(f => method.StartsWith(f, StringComparison.Ordinal));
    }

    /// <summary>Whether the method is in the new-work list (whatever its parameters say).</summary>
    internal static bool IsNewWorkMethod(string method) => NewWork.Contains(method);

    /// <summary>The new-work methods, for the invariant test.</summary>
    internal static IEnumerable<string> NewWorkMethods => NewWork;

    /// <summary>
    /// Whether this request would start new work here. <c>sm.connect</c> counts only when no live session manager is
    /// published under its reattach key (<paramref name="managerIndexed"/>): a reconnecting window, a reload, a restore —
    /// all reattach, and must never wait on a drain.
    /// </summary>
    public static bool IsNewWork(JsonRpcRequest request, Func<string, bool> managerIndexed)
    {
        if (!NewWork.Contains(request.Method)) return false;
        if (request.Method != "sm.connect") return true;
        var key = SessionManagerRegistry.IndexKeyFor(request.GetStringParam("sessionKey"), request.GetStringParam("connectionUri"));
        return !managerIndexed(key);
    }

    /// <summary>Whether the request carries the user's one-off "start now on the current server" for this plan.</summary>
    public static bool Overrides(JsonRpcRequest request, string planId)
        => string.Equals(request.GetStringParam(OverrideParam), planId, StringComparison.Ordinal);

    /// <summary>
    /// The words of the refusal: for a caller that cannot hold (an agent in one of this host's terminals running tmux
    /// split-window or beaglectl run) — it must not wait, or the terminal it runs in never goes idle and the drain never
    /// ends — so it says what is happening and what to do.
    /// </summary>
    public static string Message(int working, int needsInput)
    {
        var busy = working + needsInput;
        var what = busy == 1 ? "1 terminal finishes" : $"{busy} terminals finish";
        return $"This BeagleTerm session server is draining for an update: new terminals wait and start on the new server once {what} " +
            "(running ones continue). Try again after the update (beaglectl events watch --type 'server.*'), or ask the user to start it now.";
    }
}
