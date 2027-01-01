using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The worktrees and branches each connected host's session server removes once their work is merged (docs/features/merged-cleanup.md),
/// for the Fleet panel. <c>mergedCleanup:list</c> asks every host and answers <c>{hosts: [...]}</c>;
/// <c>mergedCleanup:setting {hostKey, mode?, limit?, keepFiles?}</c> and <c>mergedCleanup:undo {hostKey, id}</c> are for one.
/// </summary>
internal sealed class MergedCleanupMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    : HostDutyMessageHandler(sender, localBridge, routes)
{
    protected override string TooOld => "This host's session server is too old to say what it removes after a merge";
    protected override string NoList => "The host could not say what it removes after a merge";

    public override void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("mergedCleanup:list", p => ListAsync("mergedCleanup:list", "mergedCleanup.list", p));
        register("mergedCleanup:setting", p => ActAsync("mergedCleanup:setting", "mergedCleanup.setting", p, "mode", "limit", "keepFiles"));
        register("mergedCleanup:undo", p => ActAsync("mergedCleanup:undo", "mergedCleanup.undo", p, "id"));
    }
}
