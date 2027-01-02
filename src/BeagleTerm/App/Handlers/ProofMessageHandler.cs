using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// What finished backlog items of each connected host show for themselves (docs/features/proof.md), for the window and the phone.
/// <c>proof:list</c> asks every host and answers <c>{hosts: [...]}</c>; <c>proof:read {hostKey, id, kind, offset}</c> brings one part of a
/// file, <c>proof:accept {hostKey, id, seen}</c> and <c>proof:sendBack {hostKey, id, seen, comment}</c> are the user's word on it.
/// </summary>
internal sealed class ProofMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    : HostDutyMessageHandler(sender, localBridge, routes)
{
    protected override string TooOld => "This host's session server is too old to keep proof of finished work";
    protected override string NoList => "The host could not say what its finished work shows";

    public override void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("proof:list", p => ListAsync("proof:list", "proof.list", p));
        register("proof:read", p => ActAsync("proof:read", "proof.read", p, "id", "kind", "offset"));
        register("proof:accept", p => ActAsync("proof:accept", "proof.accept", p, "id", "seen"));
        register("proof:sendBack", p => ActAsync("proof:sendBack", "proof.sendBack", p, "id", "seen", "comment"));
    }
}
