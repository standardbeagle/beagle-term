using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>fleet:*</c> from the dock (docs/features/fleet-leases.md), relayed to the lease table in the
/// LOCAL session server as the user's window (<c>window: true</c>). Two things only: read the table,
/// and release a lease as the user — the page asks the user to confirm first. The window never takes
/// a lease: a lease is held by a terminal.
/// </summary>
internal sealed class FleetMessageHandler : IMessageHandler
{
    /// <summary>Daemon reasons whose message is written for the user (FleetRpcHandler.Reasons).</summary>
    private static readonly HashSet<string> UserFacingReasons = ["not-found", "bad-request", "no-identity"];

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
                    : "The lease table could not complete that request");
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
