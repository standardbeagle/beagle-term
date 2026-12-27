using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>surface:*</c> requests to the owning daemon's <c>surface.*</c> RPCs
/// (docs/features/surfaces.md). A thin forwarder: the store, its bounds and the event queue live on
/// the daemon. The daemon's <c>surface.changed</c> / <c>surface.removed</c> broadcasts reach the
/// frontend through <see cref="SmHandler"/>'s notification router, which stamps the session manager.
///
/// <list type="bullet">
/// <item><c>surface:list</c> → <c>surface.list {subscribe:true}</c>: what the host holds now, and from
/// then on every change. A subscription lasts as long as this window's connection to that host.</item>
/// <item><c>surface:action</c> → <c>surface.action</c>: the user pressed an <c>event</c> action or
/// submitted a form. <c>open</c> and <c>command</c> effects are the frontend's own and never come here.</item>
/// <item><c>page:read</c> → <c>page.read</c>: one part of a large page a surface or notice shows, by its hash.</item>
/// <item><c>surface:dismiss</c> → <c>surface.close {by:"user"}</c>: the user closed it; the emitter is told.</item>
/// <item><c>surface:usePick</c> → <c>surface.usePick</c>: the user pressed "Use ticked rows" in a table a program waits for.</item>
/// </list>
///
/// Every reply is <c>{method}:result</c> / <c>{method}:error</c> carrying the request's ids. A daemon
/// refusal passes on its own allowlisted message and its <c>reason</c>; nothing else from it.
/// </summary>
internal sealed class SurfaceMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 128;
    private const int MaxValuesBytes = 16 * 1024;
    /// <summary>A published table holds no more rows.</summary>
    private const int MaxPickedRows = 500;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public SurfaceMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline,
        Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _pipeline.NamesUnreachable = true;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("surface:list", HandleListAsync);
        register("surface:action", HandleActionAsync);
        register("surface:dismiss", HandleDismissAsync);
        register("surface:usePick", HandleUsePickAsync);
        register("surface:listArchive", HandleListArchiveAsync);
        register("surface:getArchived", HandleGetArchivedAsync);
        register("page:read", HandlePageReadAsync);
    }

    /// <summary><c>surface:listArchive</c> → <c>surface.archiveList</c>: the host's closed reviews, newest first.</summary>
    private async Task HandleListArchiveAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:listArchive", payload);
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.archiveList", new Dictionary<string, object?>(), scope);
        if (Finish(reply, scope, "surface.archiveList") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["entries"] = result.TryGetProperty("entries", out var e) ? e.Clone() : null,
            ["persistent"] = result.TryGetProperty("persistent", out var p) ? p.Clone() : null,
        });
    }

    /// <summary><c>surface:getArchived</c> → <c>surface.archiveGet</c>: one closed review with what it asked.</summary>
    private async Task HandleGetArchivedAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:getArchived", payload);
        if (IdOf(payload, "archiveId") is not { } archiveId)
        {
            scope.Error("Missing 'archiveId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.archiveGet",
            new Dictionary<string, object?> { ["archiveId"] = archiveId }, scope);
        if (Finish(reply, scope, "surface.archiveGet") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["entry"] = result.TryGetProperty("entry", out var e) ? e.Clone() : null,
        });
    }

    private (RequestIds Ids, string? SessionManagerId, ReplyScope Scope) Begin(string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        return (ids, sessionManagerId, scope);
    }

    private static string? IdOf(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 and <= MaxIdChars } s ? s : null;

    private async Task HandleListAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:list", payload);
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.list",
            // window: only a window may answer for the user (surface.action, dismiss, a consent question).
            Window.Into(new Dictionary<string, object?> { ["subscribe"] = true, ["pages"] = true }), scope);
        if (Finish(reply, scope, "surface.list") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["surfaces"] = result.TryGetProperty("surfaces", out var s) ? s.Clone() : null,
            ["daemonInstanceId"] = result.TryGetProperty("daemonInstanceId", out var d) ? d.Clone() : null,
        });
    }

    private async Task HandlePageReadAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("page:read", payload);
        if (IdOf(payload, "hash") is not { Length: 64 } hash)
        {
            scope.Error("Missing 'hash'", "bad-request");
            return;
        }
        var offset = payload.TryGetProperty("offset", out var o) && o.TryGetInt64(out var at) && at >= 0 ? at : 0;
        var reply = await _pipeline.SendAsync(sessionManagerId, "page.read",
            new Dictionary<string, object?> { ["hash"] = hash, ["offset"] = offset }, scope);
        if (Finish(reply, scope, "page.read") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId, ["hash"] = hash, ["offset"] = offset,
            ["bytes"] = result.TryGetProperty("bytes", out var b) ? b.Clone() : null,
            ["data"] = result.TryGetProperty("data", out var d) ? d.Clone() : null,
        });
    }

    private async Task HandleActionAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:action", payload);
        var owner = IdOf(payload, "ownerProcessId");
        var id = IdOf(payload, "id");
        var actionId = IdOf(payload, "actionId");
        if (owner is null || id is null || actionId is null)
        {
            scope.Error("Missing 'ownerProcessId', 'id' or 'actionId'", "bad-request");
            return;
        }
        var rpcParams = new Dictionary<string, object?>
        {
            ["ownerProcessId"] = owner, ["id"] = id, ["actionId"] = actionId,
        };
        if (payload.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object)
        {
            if (values.GetRawText().Length > MaxValuesBytes)
            {
                scope.Error("Values are too large", "too-large");
                return;
            }
            rpcParams["values"] = values.Clone();
        }
        if (payload.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            if (files.GetRawText().Length > MaxValuesBytes)
            {
                scope.Error("Too many files", "too-large");
                return;
            }
            rpcParams["files"] = files.Clone();
        }
        // A part of an answer still coming (an interview sketch's upload): delivered, completes nothing.
        if (payload.TryGetProperty("partial", out var partial) && partial.ValueKind == JsonValueKind.True)
            rpcParams["partial"] = true;
        // The user changes the answer they gave: without this a second press is refused.
        if (payload.TryGetProperty("change", out var change) && change.ValueKind == JsonValueKind.True)
            rpcParams["change"] = true;
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.action", rpcParams, scope);
        if (Finish(reply, scope, "surface.action") is null) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId, ["ownerProcessId"] = owner, ["id"] = id, ["delivered"] = true,
        });
    }

    private async Task HandleDismissAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:dismiss", payload);
        var owner = IdOf(payload, "ownerProcessId");
        var id = IdOf(payload, "id");
        if (owner is null || id is null)
        {
            scope.Error("Missing 'ownerProcessId' or 'id'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.close",
            new Dictionary<string, object?> { ["ownerProcessId"] = owner, ["id"] = id, ["by"] = "user" }, scope);
        if (Finish(reply, scope, "surface.close") is null) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId, ["ownerProcessId"] = owner, ["id"] = id, ["closed"] = true,
        });
    }

    private async Task HandleUsePickAsync(JsonElement payload)
    {
        var (_, sessionManagerId, scope) = Begin("surface:usePick", payload);
        var owner = IdOf(payload, "ownerProcessId");
        var id = IdOf(payload, "id");
        var pickId = IdOf(payload, "pickId");
        if (owner is null || id is null || pickId is null || RowsOf(payload) is not { } rows)
        {
            scope.Error("Missing 'ownerProcessId', 'id', 'pickId' or 'rows'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "surface.usePick",
            new Dictionary<string, object?> { ["ownerProcessId"] = owner, ["id"] = id, ["pickId"] = pickId, ["rows"] = rows }, scope);
        if (Finish(reply, scope, "surface.usePick") is null) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId, ["ownerProcessId"] = owner, ["id"] = id, ["used"] = rows.Length,
        });
    }

    private static string[]? RowsOf(JsonElement payload)
    {
        if (!payload.TryGetProperty("rows", out var el) || el.ValueKind != JsonValueKind.Array
            || el.GetArrayLength() is 0 or > MaxPickedRows) return null;
        var rows = new List<string>(el.GetArrayLength());
        foreach (var r in el.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.String || r.GetString() is not { Length: > 0 and <= MaxIdChars } row) return null;
            rows.Add(row);
        }
        return rows.ToArray();
    }

    /// <summary>The result, or null after answering a refusal or an empty reply on <paramref name="scope"/>.</summary>
    private static JsonElement? Finish(BridgeReply reply, ReplyScope scope, string rpcMethod)
    {
        if (reply.Answered) return null;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            // Method not found: a daemon from before surfaces. Not a failure the user caused.
            if (refusal.Code == -32601)
            {
                scope.Error("This host does not support surfaces yet", "unsupported");
                return null;
            }
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", ReasonOf(refusal));
            return null;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return null;
        }
        return result;
    }

    private static string? ReasonOf(JsonRpcError refusal)
        => refusal.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
            && r.GetString() is { Length: > 0 and <= 32 } reason ? reason : null;
}
