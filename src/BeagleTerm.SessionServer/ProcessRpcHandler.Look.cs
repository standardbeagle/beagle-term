using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.look {viewer, seq, processIds}</c> — a window says which terminals it is showing the user
/// right now: the foreground pane of its active desktop, while the window has focus (the attention rule's
/// "the user LOOKS"). A fact, never a verdict: <see cref="InboxFollow"/> times the dwell and
/// <see cref="InboxRule"/> decides what that reads. An empty list ends the look; the window repeats a look
/// while it lasts (<see cref="InboxFollow.LookLease"/>). <c>viewer</c> is the page (a backend may serve
/// several over one connection); <c>seq</c> orders one viewer's reports.
///
/// <para>Only a window may report a look: a terminal saying the user read something would be an agent
/// marking the user's Inbox for them.</para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>A window's look (client id, viewer, seq, process ids); set by the daemon to <see cref="InboxFollow.Look"/>.</summary>
    internal Func<string, string, long, IReadOnlyCollection<string>, bool>? Looked { get; set; }

    private void RegisterLookMethods() => Register("process.look", RpcWork.Plumbing, HandleLook);

    private async Task HandleLook(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        client.TryDeclareWindow(request);
        if (!client.IsWindow)
        {
            if (!request.IsNotification)
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the user's window can do that",
                    new { reason = "window-only" }, cancellationToken);
            return;
        }
        var viewer = request.GetStringParam("viewer");
        var seq = request.GetParam("seq") is { ValueKind: JsonValueKind.Number } s && s.TryGetInt64(out var n) ? n : (long?)null;
        var ids = new List<string>();
        var valid = viewer is { Length: > 0 and <= InboxFollow.MaxViewerChars } && !viewer.Any(char.IsControl) && seq is not null;
        if (valid && request.GetParam("processIds") is { ValueKind: JsonValueKind.Array } arr)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (ids.Count >= InboxFollow.MaxProcessesPerLook) break;
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 and <= 64 } id && !ids.Contains(id)) ids.Add(id);
            }
        }
        else valid = false;
        if (!valid)
        {
            if (!request.IsNotification)
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "viewer, seq and processIds are required",
                    new { reason = "bad-request" }, cancellationToken);
            return;
        }
        var accepted = Looked?.Invoke(client.Id, viewer!, seq!.Value, ids) ?? false;
        if (!request.IsNotification) await client.ReplyAsync(request, new { accepted }, cancellationToken);
    }
}
