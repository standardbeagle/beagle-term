using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The containers each connected host's session server stops when nobody uses them (docs/features/container-idle-stop.md), for the
/// Fleet panel. <c>container:list</c> asks every host and answers <c>{hosts: [...]}</c>;
/// <c>container:setting {hostKey, mode?, limit?}</c>, <c>container:stopIdle {hostKey}</c> and <c>container:start {hostKey, name}</c>
/// are for one.
/// </summary>
internal sealed class ContainerMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    : HostDutyMessageHandler(sender, localBridge, routes)
{
    protected override string TooOld => "This host's session server is too old to look after containers";
    protected override string NoList => "The host could not list its containers";

    public override void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("container:list", p => ListAsync("container:list", "container.list", p));
        register("container:setting", p => ActAsync("container:setting", "container.setting", p, "mode", "limit"));
        register("container:stopIdle", p => ActAsync("container:stopIdle", "container.stopIdle", p));
        register("container:start", p => ActAsync("container:start", "container.start", p, "name"));
    }
}
