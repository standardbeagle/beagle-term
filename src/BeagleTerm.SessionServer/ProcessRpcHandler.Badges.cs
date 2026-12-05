using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Status badges (<see cref="ProcessBadges"/>): a terminal sets its own with <c>process.reportActivity
/// {badges, clearBadges}</c> (proven by its token, in <see cref="HandleReportActivity"/>), the window shows
/// them on the process's dock card and desktop row, and a press on one that carries an action comes
/// back here as <c>process.pressBadge</c>, which emits <c>process.badgeClicked</c> about the process for
/// it to wait on (<c>beaglectl events watch</c>, <c>events_watch</c>).
///
/// <para>
/// Only the user's window may press a badge: a terminal pressing another's (or its own) would be an agent
/// speaking for the user. Badges live in the process and go with it.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private async Task HandlePressBadge(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        // The GUI's first word on a host may be this press; it declares itself the way it does on
        // surface.list (refused once the connection presented a terminal's token).
        if (request.GetParam("window") is { ValueKind: JsonValueKind.True }) client.TryDeclareWindow();
        if (!client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the user's window can do that",
                new { reason = "window-only" }, cancellationToken);
            return;
        }
        var processId = request.GetStringParam("processId");
        var key = request.GetStringParam("key");
        if (string.IsNullOrEmpty(processId) || !ProcessBadges.IsName(key, ProcessBadges.MaxKeyChars))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing 'processId' or 'key'",
                new { reason = "bad-request" }, cancellationToken);
            return;
        }
        if (!_processIndex.TryGetValue(processId, out var managed) || managed.Model.State == ProcessModelState.Exited)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"Process '{processId}' not found",
                ProcessNotFoundData(processId), cancellationToken);
            return;
        }
        if (managed.BadgeOf(key!) is not { } badge)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such badge",
                new { reason = "no-badge" }, cancellationToken);
            return;
        }
        if (badge.Action is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That badge has no action",
                new { reason = "no-action" }, cancellationToken);
            return;
        }
        Bus?.Emit(Events.EventTypes.ProcessBadgeClicked, EventSubjectOf(managed),
            new { key = badge.Key, action = badge.Action, value = badge.Value });
        ServerLog.Log($"process.pressBadge: {processId} key={badge.Key} action={badge.Action}");
        await client.ReplyAsync(request, new { processId, key = badge.Key, action = badge.Action, delivered = Bus is not null },
            cancellationToken);
    }
}
