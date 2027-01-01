using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Command approval on each connected host (docs/features/command-approval.md), for Settings > General. It is asked and changed the way a
/// host duty is. <c>commandPolicy:list</c> asks every host and answers <c>{hosts: [...]}</c>; <c>commandPolicy:set {hostKey, on?, own?}</c>
/// is for one.
/// </summary>
internal sealed class CommandPolicyMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    : HostDutyMessageHandler(sender, localBridge, routes)
{
    protected override string TooOld => "This host's session server is too old for command approval";
    protected override string NoList => "The host could not say which commands it approves";

    public override void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("commandPolicy:list", p => ListAsync("commandPolicy:list", "commandPolicy.get", p));
        register("commandPolicy:set", p => ActAsync("commandPolicy:set", "commandPolicy.set", p, "on", "own"));
    }
}
