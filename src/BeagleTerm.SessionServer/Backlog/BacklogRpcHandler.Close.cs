using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What a client may say about the close of a finished item's session (docs/design/backlog/DESIGN.md §5.4).</summary>
internal sealed partial class BacklogRpcHandler
{
    private async Task HandleStayOpen(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        var most = (int)BacklogStayOpen.Most.TotalMinutes;
        if (request.GetParam("minutes") is not { ValueKind: JsonValueKind.Number } told || !told.TryGetInt32(out var minutes) || minutes < 0 || minutes > most)
        {
            await RefuseAsync(client, request, $"Say for how many minutes it stays open: 1 to {most}, or 0 to take that back", "bad-request", ct);
            return;
        }
        var outcome = Service.StayOpen(id, TimeSpan.FromMinutes(minutes));
        if (outcome == BacklogService.Outcome.NotQueued) await RefuseAsync(client, request, "Its session is closing or has ended, so there is no terminal to keep open", "not-running", ct);
        else await AnswerAsync(client, request, () => (outcome, Service.Store.Get(id), null), ct);
    }

    private async Task HandleReopen(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        client.TryDeclareWindow(request);
        // The pause and the limit are the user's, who passes them in a window; an agent does not.
        var (outcome, item, why) = await Service.ReopenAsync(id, ct, client.IsWindow).ConfigureAwait(false);
        if (outcome == BacklogService.Outcome.Refused) await RefuseAsync(client, request, why!, "not-reopened", ct);
        else if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { item = Wire(item!) }, ct);
    }
}
