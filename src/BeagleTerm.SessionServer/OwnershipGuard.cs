using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Refuses a DESTRUCTIVE method issued by a client that does not hold the thing it names.
///
/// <para>
/// <see cref="AttachTakeover"/> already protects <c>attach</c> from a second GUI silently stealing
/// a terminal, but <c>close</c>, <c>kill</c> and <c>abort</c> had no such protection: they acted on
/// any id from any authenticated client. On the shared <c>default</c> instance — which the dev
/// backend, an installed app and every other checkout join by default — one window could destroy
/// another window's chat or terminal by id alone. The threat model here is an authenticated
/// client, so this is a two-window robustness gap rather than a privilege boundary; the point is
/// that a mistake cannot silently end someone else's work.
/// </para>
/// <para>
/// A thing with NO holder is fair game. That is not a hole, it is the tmux contract: a detached
/// session belongs to whoever reclaims it, and requiring ownership to close one would leave
/// abandoned sessions permanently unkillable. Only a live foreign holder refuses.
/// </para>
/// <para>
/// Who holds it decides what overrides the refusal. Another agent's (non-window) client: naming its
/// id in <c>force</c>, as before — agent to agent, the refusal only stops a mistake, and the refusal
/// carries the id. The user's WINDOW: nothing the caller can type. The refusal names no id
/// (<c>heldBy:"user"</c>), and <c>force:"user"</c> asks the user in the window, proceeding only on
/// Allow (<see cref="UserConsent"/>). A refusal that printed the window's id was a paste-ready way
/// for an agent to kill the terminal the user was typing in.
/// </para>
/// </summary>
internal static class OwnershipGuard
{
    /// <summary>Fixed public text; the holder id travels in <c>data</c>.</summary>
    public const string RefusedMessage = "Refused: another client holds this session";

    /// <summary>Fixed public text for a thing the user's window holds; no holder id travels with it.</summary>
    public const string UserHeldMessage = "Refused: the user's window holds this; ask the user";

    /// <summary>
    /// The <c>force</c> value that names the user's window as the holder to override. The window's
    /// client id is never given to a non-window caller, so this is the way to ask, and asking is all
    /// it does: the user answers in the window.
    /// </summary>
    public const string ForceUser = "user";

    /// <summary>
    /// The holder of a terminal that came over in a live upgrade and is kept for the user's window until that has attached again
    /// (<see cref="PtyOutputPump.KeepForWindow"/>). No client has this id; <see cref="CallerDirectory.IsWindow"/> knows it as a
    /// window, the local window may act on what it holds, and a remote one names it as it names any holder.
    /// </summary>
    public const string ReturningWindow = "returning-window";

    /// <summary>
    /// Whether the user's window holds what <paramref name="holder"/> names and the caller is not a
    /// window. Then a holder id is not enough: only the user's consent overrides.
    /// </summary>
    public static bool IsUserHeld(string? holder, ServerClient caller) =>
        !string.IsNullOrEmpty(holder) && holder != caller.Id && !caller.IsWindow
        && !(holder == ReturningWindow && caller.IsReturningWindow)
        && caller.Callers?.IsWindow(holder) == true;

    /// <summary>
    /// Whether the caller may act destructively on something held by <paramref name="holder"/>, with
    /// no question asked. True when nobody holds it, when the caller holds it, or when the caller named
    /// the holder it means to override via <c>force</c> — except that a thing the user's window holds
    /// is never overridden by an id: that takes the user's consent (<see cref="RefuseIfForeignAsync"/>).
    /// </summary>
    public static bool MayAct(string? holder, ServerClient caller, JsonRpcRequest request)
    {
        if (string.IsNullOrEmpty(holder)) return true;
        if (holder == ReturningWindow && caller.IsLocalWindow) return true;
        if (holder == ReturningWindow && caller.IsReturningWindow) return true;
        if (string.Equals(holder, caller.Id, StringComparison.Ordinal)) return true;
        if (IsUserHeld(holder, caller)) return false;
        return string.Equals(ParseForce(request), holder, StringComparison.Ordinal);
    }

    /// <summary>
    /// The holder the caller declares it means to override. A string, like <c>takeover</c>, and
    /// for the same reason: a bare boolean is set unconditionally by every caller that has one,
    /// which turns the check off everywhere at once. A non-string (including <c>true</c>) is
    /// treated as absent so an older client degrades to the refusal rather than an InvalidParams.
    /// </summary>
    public static string? ParseForce(JsonRpcRequest request)
    {
        if (request.GetParam("force") is not { } el) return null;
        if (el.ValueKind != JsonValueKind.String) return null;
        var value = el.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>Whether <paramref name="forced"/> asks to override the user's window <paramref name="holder"/>.</summary>
    public static bool AsksUser(string? forced, string? holder) =>
        forced is not null && (forced == ForceUser || forced == holder);

    /// <summary>
    /// What a refusal tells the caller about the holder: its id when that is something the caller may
    /// name in <c>force</c>, and <c>heldBy</c>. A non-window caller refused for a window-held thing gets
    /// <c>heldBy:"user"</c> and no id.
    /// </summary>
    public static object HolderData(string? holder, ServerClient caller, string? reason = null) =>
        IsUserHeld(holder, caller)
            ? new { holderClientId = (string?)null, heldBy = "user", reason = reason ?? "user-held" }
            : new { holderClientId = holder, heldBy = "client", reason = reason ?? "held" };

    /// <summary>The thing a consent question is about: a terminal the user can see the question on.</summary>
    internal sealed record Subject(string ProcessId, string Name);

    /// <summary>
    /// Writes the standard refusal. Returns true if it wrote one (i.e. the caller must stop);
    /// false when the caller may proceed. A window-held thing with <c>force:"user"</c> and a
    /// <paramref name="subject"/> to show the question on is put to the user first; without a subject
    /// (a chat, a session) there is nothing to show it on, and it is refused.
    /// </summary>
    public static async Task<bool> RefuseIfForeignAsync(ServerClient client, JsonRpcRequest request,
        string? holder, CancellationToken ct, Subject? subject = null)
    {
        if (MayAct(holder, client, request)) return false;

        if (IsUserHeld(holder, client) && AsksUser(ParseForce(request), holder))
        {
            var outcome = await AskUserAsync(client, request, holder!, subject, ct).ConfigureAwait(false);
            if (outcome == UserConsent.Outcome.Allowed) return false;
            await WriteRefusalAsync(client, request, holder, UserConsent.ReasonOf(outcome), ct).ConfigureAwait(false);
            return true;
        }

        await WriteRefusalAsync(client, request, holder, IsUserHeld(holder, client) ? "user-held" : "held", ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The same for a terminal. Its holder's connection may have ended without the daemon having noticed: <c>bctl op start</c>
    /// followed at once by <c>op cancel</c> was refused for the first bctl, which had gone. So before it refuses, it waits for
    /// what that connection still has unread, and reads the holder again: another window may have it by then.
    /// </summary>
    public static async Task<bool> RefuseIfForeignAsync(ServerClient client, JsonRpcRequest request,
        ManagedProcess terminal, CancellationToken ct)
    {
        if (MayAct(terminal.GuardedBy, client, request)) return false;
        if (client.Callers is { } callers)
            await callers.SettleIfClosedAsync(terminal.LiveGuardedBy, client, request, ct).ConfigureAwait(false);
        return await RefuseIfForeignAsync(client, request, terminal.LiveGuardedBy, ct,
            new Subject(terminal.Id, client.Callers?.NameOf?.Invoke(terminal.Id) ?? terminal.Id)).ConfigureAwait(false);
    }

    /// <summary>
    /// The standard refusal for <paramref name="reason"/> — <c>held</c>, <c>user-held</c>,
    /// <c>user-declined</c>, <c>user-no-answer</c>, <c>user-no-window</c> or <c>user-not-asked</c> — as <see cref="RefuseIfForeignAsync"/> writes it.
    /// Nothing for a notification.
    /// </summary>
    public static Task WriteRefusalAsync(ServerClient client, JsonRpcRequest request, string? holder, string reason,
        CancellationToken ct)
    {
        if (request.IsNotification) return Task.CompletedTask;
        return reason switch
        {
            "user-declined" => client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DeclinedMessage(UserConsent.Outcome.Declined), HolderData(holder, client, reason), ct),
            "user-no-answer" => client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DeclinedMessage(UserConsent.Outcome.NoAnswer), HolderData(holder, client, reason), ct),
            "user-no-window" => client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DeclinedMessage(UserConsent.Outcome.NoWindow), HolderData(holder, client, reason), ct),
            "user-not-asked" => client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DeclinedMessage(UserConsent.Outcome.NotAsked), HolderData(holder, client, reason), ct),
            _ => client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                IsUserHeld(holder, client) ? UserHeldMessage : RefusedMessage, HolderData(holder, client), ct),
        };
    }

    /// <summary>
    /// Asks the user whether <paramref name="client"/> may act on <paramref name="subject"/>, which the
    /// window <paramref name="holder"/> holds. No subject, or no way to ask: the answer is no.
    /// </summary>
    internal static async Task<UserConsent.Outcome> AskUserAsync(ServerClient client, JsonRpcRequest request,
        string holder, Subject? subject, CancellationToken ct)
    {
        if (subject is null || client.Callers?.Consent is not { } consent) return UserConsent.Outcome.NoAnswer;
        var caller = CallerIdentity.Of(client, request);
        var who = caller.ProcessId is { } pid && client.Callers.NameOf?.Invoke(pid) is { } name
            ? $"The terminal \"{name}\""
            : "A client outside BeagleTerm's terminals";
        return await consent.AskAsync(client.Id, holder, subject.ProcessId, who, VerbOf(request.Method), subject.Name, ct,
            // A message waits for its terminal, and for the user, after its sender has gone.
            outlivesCaller: request.Method == "msg.send")
            .ConfigureAwait(false);
    }

    internal static string DeclinedMessage(UserConsent.Outcome outcome) => "Refused: " + UserConsent.Why(outcome);

    private static string VerbOf(string method) => method switch
    {
        "process.kill" or "pane.kill" or BeagleTerm.Capabilities.GitCapabilityMethods.WorktreeRemove => "end",
        "process.input" => "type into",
        "msg.send" => "type a message into",
        "process.resize" => "resize",
        "pane.respawn" => "restart",
        "pane.join" => "move",
        "operation.cancel" => "stop",
        "process.background" or "process.foreground" or "process.resume" or "process.detach" => "take over",
        _ => "act on",
    };
}
