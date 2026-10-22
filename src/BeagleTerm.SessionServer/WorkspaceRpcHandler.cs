using BeagleTerm.Terminal;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// workspace.* — this host's slice of the user's workspaces (see <see cref="WorkspaceSliceStore"/>).
/// Reads own no stream. Writes to one workspace are one ordering chain (<c>DispatchOrdering</c>), so
/// two puts for it cannot interleave; the version check is what protects two CLIENTS from each other.
/// </summary>
internal sealed class WorkspaceRpcHandler : RpcHandlerBase
{
    private readonly WorkspaceSliceStore _store;

    public WorkspaceRpcHandler(WorkspaceSliceStore store)
    {
        _store = store;
        Register("workspace.hostId", HandleHostId);
        Register("workspace.list", HandleList);
        Register("workspace.slice.get", HandleGet);
        Register("workspace.slice.list", HandleSliceList);
        Register("workspace.slice.put", HandlePut);
        Register("workspace.slice.delete", HandleDelete);
    }

    private static object Meta(WorkspaceSliceStore.Row r) =>
        new { workspaceId = r.WorkspaceId, key = r.Key, version = r.Version, updatedAt = r.UpdatedAt, bytes = r.Bytes };

    private static object Full(WorkspaceSliceStore.Row r) =>
        new { workspaceId = r.WorkspaceId, key = r.Key, version = r.Version, updatedAt = r.UpdatedAt, bytes = r.Bytes, value = r.Value };

    private Task HandleHostId(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        request.IsNotification ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { hostId = _store.HostId, daemonInstanceId = SessionServer.InstanceId }, ct);

    private Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return Task.CompletedTask;
        var workspaces = _store.Homes().Select(r => new
        {
            workspaceId = r.WorkspaceId,
            name = r.Value.ValueKind == JsonValueKind.Object && r.Value.TryGetProperty("name", out var n)
                   && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
            version = r.Version,
            updatedAt = r.UpdatedAt,
        }).ToArray();
        return client.WriteResponseAsync(request.Id, new { hostId = _store.HostId, workspaces }, ct);
    }

    private async Task<(string Workspace, string Key)?> IdsAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken ct, bool needKey = true)
    {
        var ws = request.GetStringParam("workspaceId");
        var key = request.GetStringParam("key");
        if (WorkspaceSliceStore.IsValidId(ws) && (!needKey || WorkspaceSliceStore.IsValidId(key)))
            return (ws!, key ?? "");
        if (!request.IsNotification)
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Invalid 'workspaceId' or 'key' (letters, digits, . _ - : up to 128)", ct);
        return null;
    }

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await IdsAsync(client, request, ct) is not var (ws, key) || request.IsNotification) return;
        var row = _store.Get(ws, key);
        await client.WriteResponseAsync(request.Id, row is null ? new { found = false } : (object)new { found = true, row = Full(row) }, ct);
    }

    private async Task HandleSliceList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await IdsAsync(client, request, ct, needKey: false) is not var (ws, _) || request.IsNotification) return;
        await client.WriteResponseAsync(request.Id, new { rows = _store.List(ws).Select(Meta).ToArray() }, ct);
    }

    private async Task HandlePut(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await IdsAsync(client, request, ct) is not var (ws, key) || request.IsNotification) return;
        // The version is REQUIRED: a put that does not say what it read would be last-writer-wins,
        // which is the silent overwrite this store exists to prevent.
        if (GetIntParam(request, "expectedVersion") is not int expected || request.GetParam("value") is not { } value)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'expectedVersion' or 'value'", ct);
            return;
        }
        await ReplyAsync(client, request, _store.Put(ws, key, expected, value), ct);
    }

    private async Task HandleDelete(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await IdsAsync(client, request, ct) is not var (ws, key) || request.IsNotification) return;
        if (GetIntParam(request, "expectedVersion") is not int expected)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'expectedVersion'", ct);
            return;
        }
        await ReplyAsync(client, request, _store.Delete(ws, key, expected), ct);
    }

    private static async Task ReplyAsync(ServerClient client, JsonRpcRequest request,
        WorkspaceSliceStore.WriteResult result, CancellationToken ct)
    {
        switch (result.Outcome)
        {
            case WorkspaceSliceStore.Outcome.Ok:
                await client.WriteResponseAsync(request.Id, Meta(result.Row!), ct);
                break;
            case WorkspaceSliceStore.Outcome.Conflict:
                // The current row rides along so the writer can merge and retry without another round trip.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Version conflict",
                    new { reason = "version-conflict", currentVersion = result.CurrentVersion,
                          current = result.Row is null ? null : Full(result.Row) }, ct);
                break;
            case WorkspaceSliceStore.Outcome.TooLarge:
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Value exceeds {WorkspaceSliceStore.MaxValueBytes} bytes", new { reason = "too-large" }, ct);
                break;
            case WorkspaceSliceStore.Outcome.Full:
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Workspace slice limit reached", new { reason = "full" }, ct);
                break;
            default:
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Invalid request", ct);
                break;
        }
    }
}
