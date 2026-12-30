using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The containers each connected host's session server stops when nobody uses them (docs/features/container-idle-stop.md), for the
/// Fleet panel. <c>container:list</c> asks every host (<see cref="ConnectedHosts"/>) and answers <c>{hosts: [...]}</c>;
/// <c>container:setting {hostKey, mode?, limit?}</c>, <c>container:stopIdle {hostKey}</c> and <c>container:start {hostKey, name}</c>
/// are for one. The daemon decides everything; its answer is carried as it came.
/// </summary>
internal sealed class ContainerMessageHandler : IMessageHandler
{
    /// <summary>Longer than a start waits for its health check on the host.</summary>
    internal static readonly TimeSpan ActBudget = TimeSpan.FromSeconds(55);

    /// <summary>Daemon reasons whose message is written for the user.</summary>
    private static readonly HashSet<string> UserFacingReasons = ["bad-request", "not-found", "failed", "pinned", "terminal-refused", "unsupported"];

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    public ContainerMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, nameof(ContainerMessageHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("container:list", ListAsync);
        register("container:setting", p => ActAsync("container:setting", "container.setting", p, "mode", "limit"));
        register("container:stopIdle", p => ActAsync("container:stopIdle", "container.stopIdle", p));
        register("container:start", p => ActAsync("container:start", "container.start", p, "name"));
    }

    private async Task ListAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, "container:list", RequestIds.From(payload));
        try
        {
            var hosts = await _hosts.AskAsync(null, (bridge, ct) => new ContainerProxy(bridge).ListAsync(ct)).ConfigureAwait(false);
            scope.Result(new Dictionary<string, object?> { ["hosts"] = hosts });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ContainerMessageHandler] container:list failed: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task ActAsync(string method, string rpc, JsonElement payload, params string[] fields)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, method, RequestIds.From(payload));
        if (JsonPayload.String(payload, "hostKey") is not { Length: > 0 and <= ConnectedHosts.MaxHostKeyChars } hostKey)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        using var cts = new CancellationTokenSource(ActBudget);
        try
        {
            if (await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false) is not { } bridge)
            {
                scope.Error(ConnectedHosts.NotConnected, "not-connected");
                return;
            }
            var args = fields.Where(f => payload.TryGetProperty(f, out var v) && v.ValueKind != JsonValueKind.Null)
                .ToDictionary(f => f, f => (object?)payload.GetProperty(f).Clone());
            var response = await new ContainerProxy(bridge).ActAsync(rpc, args, cts.Token).ConfigureAwait(false);
            if (response.Error is { } refusal)
            {
                var reason = RefusalReason.Of(refusal);
                scope.Error(refusal.Code == JsonRpcProtocol.MethodNotFound ? ContainerProxy.TooOld
                    : reason is not null && UserFacingReasons.Contains(reason) ? refusal.Message : "The host could not do that", reason);
                return;
            }
            scope.Result(new Dictionary<string, object?> { ["hostKey"] = hostKey, ["result"] = response.Result });
        }
        catch (OperationCanceledException)
        {
            // It was asked: no word is not a refusal.
            scope.Error("The host did not say in time whether it was done", "no-word");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ContainerMessageHandler] {method} on {hostKey}: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }
}
