using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The old transcripts and temporary folders each connected host's session server cleans up (docs/features/disk-cleanup.md), for the
/// Fleet panel. <c>cleanup:list</c> asks every host and answers <c>{hosts: [...]}</c>;
/// <c>cleanup:setting {hostKey, mode?, limit?}</c>, <c>cleanup:run {hostKey}</c> and <c>cleanup:undo {hostKey, name}</c> are for one.
/// </summary>
internal sealed class CleanupMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    : HostDutyMessageHandler(sender, localBridge, routes)
{
    protected override string TooOld => "This host's session server is too old to clean up its disk";
    protected override string NoList => "The host could not say what it cleans up";

    public override void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("cleanup:list", p => ListAsync("cleanup:list", "cleanup.list", p));
        register("cleanup:setting", p => ActAsync("cleanup:setting", "cleanup.setting", p, "mode", "limit"));
        register("cleanup:run", p => ActAsync("cleanup:run", "cleanup.run", p));
        register("cleanup:undo", p => ActAsync("cleanup:undo", "cleanup.undo", p, "name"));
    }
}
