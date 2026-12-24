using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Secrets;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>fleet:*</c> from the dock and the Fleet panel (docs/features/fleet-leases.md,
/// docs/features/fleet-allocation.md), relayed to the LOCAL session server as the user's window
/// (<c>window: true</c>). Leases: read the table, release one as the user. Allocation: read the
/// snapshot (<c>fleet:allocation</c> answers the snapshot itself), cancel any allocation as the user,
/// retry a terminal's agent-slot wait (<c>fleet:retry</c>), and reserve / unreserve. A reservation the window makes is owned by the window's connection to the
/// daemon and ends when that connection does (FleetRpcHandler.WindowHolder); the window never takes a
/// lease — a lease is held by a terminal. The page never subscribes: the backend does, once
/// (DaemonDesktopBackend.SubscribeFleetAllocationAsync), and pushes <c>fleet:allocationChanged</c>.
/// </summary>
internal sealed class FleetMessageHandler : IMessageHandler
{
    /// <summary>Daemon reasons whose message is written for the user (FleetRpcHandler.Reasons).</summary>
    private static readonly HashSet<string> UserFacingReasons = ["not-found", "bad-request", "no-identity", "not-yours", "force-required", "no-tman", "not-here", "refused",
         "cancelled", "unknown", "unreachable", "busy", "invalid", "not-waiting", "would-delay", "failed"];

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _local;
    private readonly SessionManagerBridgeResolver? _routes;

    /// <param name="routes">
    /// Where a <c>fleet:cancel</c> naming a <c>sessionManagerId</c> goes: the daemon that owns that
    /// session manager. A terminal waiting for an agent slot holds its hold on ITS host's daemon (a WSL
    /// tab's on the WSL daemon), and only that daemon can end the wait; everything else is the local
    /// daemon's.
    /// </param>
    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    /// <summary>
    /// The daemon that owns the lease table (DaemonDesktopBackend.FleetHomeAsync): the dock's lease list
    /// and its release go there — the inventory's hub when it names one. Null: the local daemon.
    /// </summary>
    public Func<CancellationToken, Task<ISessionBridge>>? Home { get; init; }

    /// <summary>
    /// Signs the user's own requests (<see cref="WindowGrantKey"/>); null in a backend that does not sign
    /// (<see cref="MessageRouterOptions.SignsWindowGrants"/>). Without it a start-now is asked for like any other caller's.
    /// </summary>
    public WindowGrantKey? Grants { get; init; }

    internal const string CouldNotSign = "This window could not sign your request, so it counted as anyone's.";

    private int _keyPublished;

    public FleetMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge,
        SessionManagerBridgeResolver? routes = null)
    {
        _sender = sender;
        _local = localBridge;
        _routes = routes;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("fleet:status", payload => RelayAsync("fleet:status", "fleet.status", new Dictionary<string, object?>(), payload, toHome: true));
        register("fleet:release", payload =>
        {
            var leaseId = JsonPayload.String(payload, "leaseId");
            return RelayAsync("fleet:release", "fleet.release",
                new Dictionary<string, object?> { ["leaseId"] = leaseId, ["force"] = "user" }, payload, toHome: true);
        });
        register("fleet:allocation", payload =>
        {
            PublishKey();
            return RelayAsync("fleet:allocation", "fleet.allocation", Pick(payload, "since", "instanceId", "watching", "looking"), payload);
        });
        // The efficiency view (run history per host per day): computed by the aggregating daemon, drawn by the panel.
        register("fleet:stats", payload => RelayAsync("fleet:stats", "fleet.stats", Pick(payload, "days"), payload));
        register("fleet:cancel", payload => RelayAsync("fleet:cancel", "fleet.cancel", new Dictionary<string, object?>
        {
            ["allocationId"] = JsonPayload.String(payload, "allocationId") ?? JsonPayload.String(payload, "id"),
            ["machine"] = JsonPayload.String(payload, "machine"),
            ["force"] = "user",
        }, payload, JsonPayload.String(payload, "sessionManagerId")));
        // "Retry now" on a terminal's agent-slot wait: to the daemon that holds the hold, as the window.
        register("fleet:retry", payload => RelayAsync("fleet:retry", "fleet.retry", new Dictionary<string, object?>
        {
            ["allocationId"] = JsonPayload.String(payload, "allocationId") ?? JsonPayload.String(payload, "id"),
        }, payload, JsonPayload.String(payload, "sessionManagerId")));
        register("fleet:reserve", payload => RelayAsync("fleet:reserve", "fleet.reserve", Pick(payload,
            "machine", "kind", "queue", "cores", "memMb", "slots", "reason", "ttlMs"), payload));
        // The queue controls (tman 0.24): start a waiting run now, change a run's or a project's place in line — as the user,
        // after the panel explained and asked. The aggregator runs the tman command on the run's machine.
        register("fleet:startNow", payload => RelayAsync("fleet:startNow", "fleet.startNow", WithForce(Pick(payload,
            "machine", "allocationId", "reason")), payload));
        register("fleet:prio", payload => RelayAsync("fleet:prio", "fleet.prio", WithForce(Pick(payload,
            "machine", "allocationId", "repo", "priority")), payload));
        register("fleet:unreserve", payload => RelayAsync("fleet:unreserve", "fleet.unreserve", new Dictionary<string, object?>
        {
            ["allocationId"] = JsonPayload.String(payload, "allocationId") ?? JsonPayload.String(payload, "id"),
            ["force"] = "user",
        }, payload));
    }

    private static Dictionary<string, object?> WithForce(Dictionary<string, object?> args)
    {
        args["force"] = "user";
        return args;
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

    /// <summary>
    /// The named session manager's daemon when this backend knows it and it has one; the local daemon
    /// otherwise (the only one that holds the snapshot, the lease table and window reservations).
    /// </summary>
    private async Task<ISessionBridge> BridgeForAsync(string? sessionManagerId)
    {
        if (_routes is not null && !string.IsNullOrEmpty(sessionManagerId))
        {
            var route = _routes.RouteFor(sessionManagerId);
            if (route.IsKnown && route.HasBridgeManager)
                return await route.Manager.GetOrCreateBridgeAsync(route.Config, CancellationToken.None);
        }
        return await _local(CancellationToken.None);
    }

    /// <summary>
    /// The machines get this window's public key from the file the key lies beside, so it has to exist before the first click: made
    /// when the fleet is first shown, in the background.
    /// </summary>
    private void PublishKey()
    {
        if (Grants is not { } grants || Interlocked.Exchange(ref _keyPublished, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try { grants.PublicKey(); }
            catch (Exception ex)
            {
                // a key store that was locked may open later: the next look at the fleet tries again
                Volatile.Write(ref _keyPublished, 0);
                DiagnosticLog.Log($"[FleetMessageHandler] this window has no signing key: {ex.GetType().Name}");
            }
        });
    }

    /// <summary>
    /// The request, and once more with this window's grant when the daemon says the run's machine wants one. The grant names the run
    /// the PAGE named, never one the answer did.
    /// </summary>
    private async Task<JsonRpcResponse> SendAsync(ISessionBridge bridge, string method, Dictionary<string, object?> args)
    {
        // The page's fields are relayed as the JSON they came in (Pick).
        var run = args.GetValueOrDefault("allocationId") switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => null,
        };
        if (method != "fleet.startNow" || Grants is not { } grants || run is null)
            return await bridge.SendRequestAsync(method, args);
        var response = await bridge.SendRequestAsync(method, new Dictionary<string, object?>(args) { ["signsGrants"] = true });
        if (response.Error?.Data is not { ValueKind: JsonValueKind.Object } data || JsonPayload.String(data, "reason") != "grant-needed"
            || JsonPayload.String(data, "host") is not { Length: > 0 } host) return response;
        var signed = new Dictionary<string, object?>(args);
        try { signed["grant"] = grants.Sign("start-now", run, host); }
        catch (Exception ex)
        {
            // Asked for unsigned: it still starts unless it would delay a protected run, and then the answer says which.
            DiagnosticLog.Log($"[FleetMessageHandler] the start-now could not be signed: {ex.GetType().Name}");
            var unsigned = await bridge.SendRequestAsync(method, args);
            if (unsigned is { Error: null, Result: { ValueKind: JsonValueKind.Object } done })
            {
                var said = done.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
                said["unproven"] = CouldNotSign;
                return unsigned with { Result = JsonSerializer.SerializeToElement(said) };
            }
            return unsigned.Error is { Data: { ValueKind: JsonValueKind.Object } why } refused && JsonPayload.String(why, "reason") == "would-delay"
                ? unsigned with { Error = refused with { Message = refused.Message.TrimEnd('.') + ". " + CouldNotSign } }
                : unsigned;
        }
        return await bridge.SendRequestAsync(method, signed);
    }

    private async Task RelayAsync(string type, string method, Dictionary<string, object?> args, JsonElement payload,
        string? sessionManagerId = null, bool toHome = false)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            Window.Into(args);
            var bridge = toHome && Home is not null ? await Home(CancellationToken.None) : await BridgeForAsync(sessionManagerId);
            var response = await SendAsync(bridge, method, args);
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
