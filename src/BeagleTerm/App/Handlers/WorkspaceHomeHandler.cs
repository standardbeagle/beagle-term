using System.Text.Json;
using BeagleTerm.Layout;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>home:*</c> — publish this computer's remote desktops to a workspace's home row, and open a
/// workspace from one on another computer.
///
/// <para>
/// The home row lives on a user-chosen host's daemon (<c>workspace.slice.*</c>); this handler only
/// moves the portable half of the catalog (<see cref="WorkspaceHome"/>) to and from it. Opening
/// imports DETACHED desktops and runs nothing: the frontend then reattaches them through the
/// ordinary <c>desktop:reattach</c>, whose restore verifies each recorded session against the daemon
/// that owns it and reattaches by id.
/// </para>
/// </summary>
internal sealed class WorkspaceHomeHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly LayoutService _layout;

    public WorkspaceHomeHandler(MessageSender sender, SessionManagerBridgeResolver routes, LayoutService layout)
    {
        _sender = sender;
        _layout = layout;
        _pipeline = new BridgeRequestPipeline(routes, (_, _) => { }, nameof(WorkspaceHomeHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("home:publish", PublishAsync);
        register("home:open", OpenAsync);
    }

    private ReplyScope ScopeFor(string method, RequestIds ids) =>
        ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", ids.RoutingSessionId);

    private async Task PublishAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ScopeFor("home:publish", ids);
        var workspaceId = GetString(payload, "workspaceId");
        if (!IsValidId(workspaceId)) { scope.Error("Invalid workspaceId"); return; }
        var name = GetString(payload, "name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) { scope.Error("A workspace needs a name of up to 120 characters"); return; }

        var bridge = await _pipeline.AcquireAsync(ids.RoutingSessionId, scope);
        if (bridge is null) return;

        // The version the write is based on: whatever the home row says now. A concurrent publisher
        // landing between this read and the put makes the put a conflict, which is reported — never
        // overwritten.
        var current = await _pipeline.CallAsync(bridge, "workspace.slice.get",
            new { workspaceId, key = "home" }, scope);
        if (current.Answered) return;
        var expected = 0;
        if (current.TryGetResult(out var got) && got.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.True
            && got.TryGetProperty("row", out var row) && row.TryGetProperty("version", out var v) && v.TryGetInt32(out var n))
            expected = n;

        var record = WorkspaceHome.Export(_layout.GetLayout(), name!, exportedFromHostId: null, DateTimeOffset.UtcNow);
        var put = await _pipeline.CallAsync(bridge, "workspace.slice.put",
            new { workspaceId, key = "home", expectedVersion = expected, value = record }, scope);
        if (put.Answered) return;
        if (put.IsRefused)
        {
            scope.Error(put.Refusal!.Message ?? "workspace.slice.put failed");
            return;
        }
        if (!put.TryGetResult(out var result)) { scope.Error(BridgeRefusals.NoResult("workspace.slice.put")); return; }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workspaceId"] = workspaceId,
            ["version"] = result.TryGetProperty("version", out var ver) ? ver.Clone() : null,
            ["skipped"] = record.GetProperty("skipped").Clone(),
            ["desktops"] = record.GetProperty("desktops").GetArrayLength(),
        });
    }

    private async Task OpenAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ScopeFor("home:open", ids);
        var workspaceId = GetString(payload, "workspaceId");
        if (!IsValidId(workspaceId)) { scope.Error("Invalid workspaceId"); return; }

        var reply = await _pipeline.SendAsync(ids.RoutingSessionId, "workspace.slice.get",
            new { workspaceId, key = "home" }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused) { scope.Error(reply.Refusal!.Message ?? "workspace.slice.get failed"); return; }
        if (!reply.TryGetResult(out var result)) { scope.Error(BridgeRefusals.NoResult("workspace.slice.get")); return; }
        if (!result.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True
            || !result.TryGetProperty("row", out var row) || !row.TryGetProperty("value", out var record))
        {
            scope.Error("No such workspace on that host");
            return;
        }

        try
        {
            var imported = WorkspaceHome.Import(_layout, record);
            scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["workspaceId"] = workspaceId,
                ["imported"] = imported.Imported,
                ["alreadyPresent"] = imported.AlreadyPresent,
                // What the Detached list needs to show the new entries without a reload.
                ["desktops"] = _layout.GetLayout().Desktops
                    .Where(d => imported.Imported.Contains(d.Id) && d.DetachedAt is not null)
                    .Select(d => new { id = d.Id, name = d.Name, detachedAt = d.DetachedAt!.Value.ToString("O"), processCount = d.Processes.Count })
                    .ToArray(),
            });
        }
        catch (ArgumentException)
        {
            scope.Error("That workspace was written by a newer version of the app");
        }
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');

    private static string? GetString(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
