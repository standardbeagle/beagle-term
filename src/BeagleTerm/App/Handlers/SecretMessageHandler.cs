using System.Text.Json;
using BeagleTerm.App.Secrets;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>secret:*</c> from the frontend (docs/design/secrets/SPEC.md §8.2), relayed to the vault in the
/// LOCAL session server. The frontend sends a value exactly once, in <c>secret:put</c>; no reply it
/// receives ever carries one, and <c>secret.leasesFor</c> — the method that does — is not reachable
/// from here.
/// </summary>
/// <remarks>
/// After a change the broker re-lends to every connected host, so a new secret, a narrowed scope or a
/// delete reaches remote terminals without a reconnect (new terminals; a running shell keeps the
/// environment it started with).
/// </remarks>
internal sealed class SecretMessageHandler : IMessageHandler
{
    /// <summary>Frontend type → daemon method. Only these; the value-bearing method is absent by design.</summary>
    private static readonly Dictionary<string, (string Method, bool Mutates)> Routes = new()
    {
        ["secret:list"] = ("secret.list", false),
        ["secret:status"] = ("secret.status", false),
        ["secret:put"] = ("secret.put", true),
        ["secret:update"] = ("secret.update", true),
        ["secret:delete"] = ("secret.delete", true),
    };

    /// <summary>The request fields each method takes. Anything else in the payload stays here.</summary>
    private static readonly string[] Fields = ["name", "value", "envName", "description", "delivery", "scopes"];

    /// <summary>Daemon error reasons whose message is written for the user (SecretRpcHandler); others are not shown.</summary>
    private static readonly HashSet<string> UserFacingReasons = ["bad-request", "not-found", "no-vault"];

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _vault;
    private readonly SecretBroker _broker;

    public SecretMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> vaultBridge, SecretBroker broker)
    {
        _sender = sender;
        _vault = vaultBridge;
        _broker = broker;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        foreach (var (type, route) in Routes)
            register(type, payload => RelayAsync(type, route.Method, route.Mutates, payload));
    }

    private async Task RelayAsync(string type, string method, bool mutates, JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            var args = new Dictionary<string, object?>();
            if (payload.ValueKind == JsonValueKind.Object)
                foreach (var field in Fields)
                    if (payload.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null)
                        args[field] = v;

            var bridge = await _vault(CancellationToken.None);
            var response = await bridge.SendRequestAsync(method, args);
            if (response.Error is { } error)
            {
                var reason = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                    ? r.GetString() : null;
                _sender.ReplyError(type, ids, reason is not null && UserFacingReasons.Contains(reason)
                    ? error.Message
                    : "The secrets vault could not complete that request");
                return;
            }

            _sender.Reply(type, ids, MessageSenderReplyExtensions.Flatten(response.Result));
            if (mutates) _ = _broker.RefreshAllAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SecretMessageHandler] {type} failed: {ex.GetType().Name}");
            _sender.ReplyError(type, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
