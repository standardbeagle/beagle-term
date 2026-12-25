using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// A table whose rows the user ticks for the program that waits (<see cref="SurfacePick"/>, docs/features/tbl.md).
/// <c>surface.publish {pick: true}</c> starts the wait, for a table whose rows all have ids and only while the user has a
/// window. Only row ids travel back: what they stand for stays in the program.
/// </summary>
internal sealed partial class SurfaceRpcHandler
{
    private void RegisterPicks()
    {
        Store.HasWindow = () => HasWindow;
        Register("surface.waitPick", RpcWork.Plumbing, HandleWaitPick);
        Register("surface.usePick", RpcWork.Plumbing, HandleUsePick);
        Register("surface.cancelPick", RpcWork.Plumbing, HandleCancelPick);
    }

    /// <summary>Whether the user has a window that shows this daemon's tables (a phone shows none).</summary>
    private bool HasWindow => _subscribers.Values.Any(c => c.IsLocalWindow);

    /// <summary>Why this record cannot wait for ticks, or null.</summary>
    private Refusal? PickRefusal(SurfaceRecord record)
    {
        if (record.Kind != "table") return new("Only a table has rows to tick", new { reason = "pick-needs-table" });
        var rows = record.Data.GetProperty("rows").GetArrayLength();
        if (rows == 0 || SurfaceStore.RowIds(record.Data).Count() != rows)
            return new("Ticking needs rows, each with an 'id'", new { reason = "pick-needs-ids" });
        return HasWindow ? null : new("No BeagleTerm window is open for ticking rows; open BeagleTerm and run the command again", new { reason = "no-window" });
    }

    /// <summary>
    /// <c>surface.waitPick {name, pickId, window?, waitMs?}</c>: how the owner's wait stands,
    /// <c>{state: waiting|returned|cancelled|closed|unknown, rows?, reason?, window}</c>. Answers as soon as it is over or
    /// <c>window</c> (what the caller was last told) is no longer true; the caller asks again while it stands.
    /// <c>unknown</c>: this session server never held it, so the one that did is gone.
    /// </summary>
    private async Task HandleWaitPick(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await PickAsync(client, request, ct) is not var (owner, name, pickId)) return;
        bool? window = request.GetParam("window") switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => null,
        };
        var wait = TimeSpan.FromMilliseconds(Math.Clamp(GetIntParam(request, "waitMs") ?? 0, 0, (int)MaxWait.TotalMilliseconds));
        var (pick, now) = await Store.WaitPickAsync(owner, name, pickId, window, wait, ct);
        await client.ReplyAsync(request, new { state = pick.State, rows = pick.Rows, reason = pick.Reason, window = now }, ct);
    }

    /// <summary><c>surface.cancelPick {name, pickId}</c>: the program gave up. Not an error when it had ended already.</summary>
    private async Task HandleCancelPick(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await PickAsync(client, request, ct) is not var (owner, name, pickId)) return;
        await client.ReplyAsync(request, new { cancelled = Store.CancelPick(owner, name, pickId) }, ct);
    }

    /// <summary><c>surface.usePick {ownerProcessId, id, pickId, rows}</c>: the user pressed "Use ticked rows" in a window.</summary>
    private async Task HandleUsePick(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.IsLocalWindow) { await WindowOnlyAsync(client, request, ct); return; }
        var owner = request.GetStringParam("ownerProcessId");
        var id = request.GetStringParam("id");
        var pickId = request.GetStringParam("pickId");
        if (owner is null || !IsCleanId(id) || !IsCleanId(pickId)) { await NoSurfaceAsync(client, request, ct); return; }
        var rows = request.GetParam("rows") is { ValueKind: JsonValueKind.Array } el && el.GetArrayLength() <= PublishedWidget.MaxRows
            && el.EnumerateArray().All(r => r.ValueKind == JsonValueKind.String)
            ? el.EnumerateArray().Select(r => r.GetString()!).ToArray() : [];
        var refusal = Store.UsePick(owner, id!, pickId!, rows) switch
        {
            SurfaceStore.PickUse.Done => null,
            SurfaceStore.PickUse.NoSurface => new Refusal("No such surface", new { reason = "no-surface" }),
            SurfaceStore.PickUse.BadRows => new Refusal("'rows' must name rows of the table, each once", new { reason = "bad-rows" }),
            _ => new Refusal("The command is no longer waiting for rows", new { reason = "pick-ended" }),
        };
        if (refusal is not null) { await RefuseAsync(client, request, refusal, ct); return; }
        await client.ReplyAsync(request, new { used = rows.Length }, ct);
    }

    private async Task<(string Owner, string Name, string PickId)?> PickAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerAsync(client, request, ct) is not { } owner) return null;
        if (request.GetStringParam("name") is { } name && IsCleanId(name) && request.GetStringParam("pickId") is { } pickId && IsCleanId(pickId))
            return (owner.Id, name, pickId);
        await RefuseAsync(client, request, new("Missing or invalid 'name' or 'pickId'", new { reason = "bad-id" }), ct);
        return null;
    }
}
