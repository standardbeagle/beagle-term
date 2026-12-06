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
/// <b>Declared where it is registered.</b> Every method says what it is at its own registration
/// (<see cref="RpcHandlerBase.Register"/>, a required <see cref="RpcWork"/>), so there is no central list of method names or
/// families here: a handler — including one that will move out of core into a plugin — declares its own. A method that
/// creates a process, a session or an agent conversation cannot be added without deciding it. <c>DrainPolicyTests</c> pins
/// the methods that create work today to <see cref="RpcWork.NewWork"/>. The daemon's own handshake methods
/// (<c>health</c>, <c>auth</c>, <c>server.shutdown</c>, …) are plumbing.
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

    /// <summary>
    /// Whether this request would start new work here, given what its method declared at registration
    /// (<paramref name="work"/>; null for a method no handler registered). A
    /// <see cref="RpcWork.NewSessionManager"/> method (<c>sm.connect</c>) counts only when no live session manager is
    /// published under its reattach key (<paramref name="managerIndexed"/>): a reconnecting window, a reload, a restore —
    /// all reattach, and must never wait on a drain.
    /// </summary>
    public static bool IsNewWork(JsonRpcRequest request, RpcWork? work, Func<string, bool> managerIndexed)
    {
        switch (work)
        {
            case RpcWork.NewWork:
                return true;
            case RpcWork.NewSessionManager:
                var key = SessionManagerRegistry.IndexKeyFor(request.GetStringParam("sessionKey"), request.GetStringParam("connectionUri"));
                return !managerIndexed(key);
            default:
                return false;
        }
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

/// <summary>What a registered RPC method does to the daemon's work — declared at its <see cref="RpcHandlerBase.Register"/>.</summary>
internal enum RpcWork
{
    /// <summary>Keeps existing work going or only reads: attach, input, resize, lists, stores, work inside a session.</summary>
    Plumbing,

    /// <summary>Creates a process, a terminal, a pane or an agent conversation: a draining daemon refuses it.</summary>
    NewWork,

    /// <summary>Creates a session manager unless one is already published under the request's reattach key.</summary>
    NewSessionManager,
}
