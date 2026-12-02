using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>fleet:*</c> from the dock and the Fleet panel (docs/features/fleet-leases.md,
/// docs/features/fleet-allocation.md), relayed to the LOCAL session server as the user's window
/// (<c>window: true</c>). Leases: read the table, release one as the user. Allocation: read the
/// snapshot (<c>fleet:allocation</c> answers the snapshot itself), cancel any allocation as the user,
/// and reserve / unreserve. A reservation the window makes is owned by the window's connection to the
/// daemon and ends when that connection does (FleetRpcHandler.WindowHolder); the window never takes a
/// lease — a lease is held by a terminal. The page never subscribes: the backend does, once
/// (DaemonDesktopBackend.SubscribeFleetAllocationAsync), and pushes <c>fleet:allocationChanged</c>.
/// </summary>
internal sealed class FleetMessageHandler : IMessageHandler
{
    /// <summary>Daemon reasons whose message is written for the user (FleetRpcHandler.Reasons).</summary>
    private static readonly HashSet<string> UserFacingReasons = ["not-found", "bad-request", "no-identity", "not-yours", "force-required", "no-tman", "not-here", "refused",
         "cancelled", "unknown", "unreachable", "busy", "invalid"];

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _local;

    public FleetMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge)
    {
        _sender = sender;
        _local = localBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("fleet:status", payload => RelayAsync("fleet:status", "fleet.status", new Dictionary<string, object?>(), payload));
        register("fleet:release", payload =>
        {
            var leaseId = JsonPayload.String(payload, "leaseId");
            return RelayAsync("fleet:release", "fleet.release",
                new Dictionary<string, object?> { ["leaseId"] = leaseId, ["force"] = "user" }, payload);
        });
        register("fleet:allocation", payload => RelayAsync("fleet:allocation", "fleet.allocation", new Dictionary<string, object?>(), payload));
        register("fleet:cancel", payload => RelayAsync("fleet:cancel", "fleet.cancel", new Dictionary<string, object?>
        {
            ["allocationId"] = JsonPayload.String(payload, "allocationId") ?? JsonPayload.String(payload, "id"),
            ["machine"] = JsonPayload.String(payload, "machine"),
            ["force"] = "user",
        }, payload));
        register("fleet:reserve", payload => RelayAsync("fleet:reserve", "fleet.reserve", Pick(payload,
            "machine", "kind", "queue", "cores", "memMb", "slots", "reason", "ttlMs"), payload));
        register("fleet:unreserve", payload => RelayAsync("fleet:unreserve", "fleet.unreserve", new Dictionary<string, object?>
        {
            ["allocationId"] = JsonPayload.String(payload, "allocationId") ?? JsonPayload.String(payload, "id"),
            ["force"] = "user",
        }, payload));
    }

    /// <summary>The named fields the page sent, as they are; the daemon validates them.</summary>
    private static Dictionary<string, object?> Pick(JsonElement payload, params string[] names)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (payload.ValueKind != JsonValueKind.Object) return args;
        foreach (var n in names)
            if (payload.TryGetProperty(n, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                args[n] = v.Clone();
        return args;
    }

    private async Task RelayAsync(string type, string method, Dictionary<string, object?> args, JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            args["window"] = true;
            var bridge = await _local(CancellationToken.None);
            var response = await bridge.SendRequestAsync(method, args);
            if (response.Error is { } error)
            {
                var reason = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                    && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                _sender.ReplyError(type, ids, reason is not null && UserFacingReasons.Contains(reason)
                    ? error.Message
                    : "The fleet could not complete that request");
                return;
            }
            _sender.Reply(type, ids, MessageSenderReplyExtensions.Flatten(response.Result));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FleetMessageHandler] {type} failed: {ex.GetType().Name}");
            _sender.ReplyError(type, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
