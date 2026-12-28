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
    /// <remarks><c>envName</c> stays for a page from before aliases; the daemon reads it as one alias.</remarks>
    private static readonly string[] Fields = ["name", "value", "aliases", "envName", "description", "delivery", "scopes"];

    /// <summary>
    /// The recovery key, backups, the hook and restore (SPEC §4.4, §4.5): frontend type → daemon method,
    /// whether it changes the vault (the broker then re-lends), and the fields it takes. The recovery key
    /// crosses this layer in two of them (out once in <c>secret:recoveryCreate</c>'s reply, in with a
    /// restore); like a value in <c>secret:put</c>, no payload here is ever logged.
    /// </summary>
    private static readonly Dictionary<string, (string Method, bool Mutates, string[] Fields)> BackupRoutes = new()
    {
        ["secret:backupStatus"] = ("secret.backup.status", false, []),
        ["secret:backupConfigure"] = ("secret.backup.configure", false, ["folder"]),
        ["secret:backupNow"] = ("secret.backup.now", false, []),
        ["secret:backupHookSet"] = ("secret.backup.hook.set", false, ["command", "secrets", "timeoutSeconds"]),
        ["secret:backupHookClear"] = ("secret.backup.hook.clear", false, []),
        ["secret:backupHookTest"] = ("secret.backup.hook.test", false, []),
        ["secret:backupHookLog"] = ("secret.backup.hook.log", false, []),
        ["secret:recoveryCreate"] = ("secret.recovery.create", false, []),
        ["secret:recoveryConfirm"] = ("secret.recovery.confirm", false, ["pendingId", "lastGroup"]),
        ["secret:recoveryCancel"] = ("secret.recovery.cancel", false, ["pendingId"]),
        ["secret:restoreInspect"] = ("secret.restore.inspect", false, ["path", "recoveryKey"]),
        ["secret:restore"] = ("secret.restore", true, ["path", "recoveryKey", "onConflict", "choices"]),
    };

    /// <summary>Daemon error reasons whose message is written for the user (SecretRpcHandler); others are not shown.</summary>
    private static readonly HashSet<string> UserFacingReasons = ["bad-request", "not-found", "no-vault", "not-here", "bad-backup",
        "bad-recovery-key", "wrong-recovery-key", "no-recovery-key", "conflicts", "save-failed"];

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _vault;
    private readonly SecretBroker _broker;
    private readonly SecretConsentService? _consent;

    public SecretMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> vaultBridge, SecretBroker broker,
        SecretConsentService? consent = null)
    {
        _sender = sender;
        _vault = vaultBridge;
        _broker = broker;
        _consent = consent;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        foreach (var (type, route) in Routes)
            register(type, payload => RelayAsync(type, route.Method, route.Mutates, Fields, payload));
        foreach (var (type, route) in BackupRoutes)
            register(type, payload => RelayAsync(type, route.Method, route.Mutates, route.Fields, payload));
        register("secret:usage", UsageAsync);
        register("secret:resolveHost", payload => { ResolveHost(payload); return Task.CompletedTask; });
        // The consent dialog (SPEC §6.2): its answer, and a mounting page asking for open questions.
        register("secret:consent", payload => { _consent?.HandleAnswer(payload); return Task.CompletedTask; });
        register("secret:consentPending", _ => { _consent?.ReplayPending(); _broker.AnnounceWaiting(); return Task.CompletedTask; });
        register("secret:askAgain", AskAgainAsync);
    }

    /// <summary>Puts the consent question for a host back on screen; the answer still comes from its dialog.</summary>
    private async Task AskAgainAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        if (JsonPayload.String(payload, "connectionKey") is not { Length: > 0 } key
            || !await _broker.AskAgainAsync(key, JsonPayload.String(payload, "name")))
        {
            _sender.ReplyError("secret:askAgain", ids, "BeagleTerm could not ask right now. It asks again when that host next connects.");
            return;
        }
        _sender.Reply("secret:askAgain", ids, new Dictionary<string, object?>());
    }

    /// <summary>
    /// The connection key a typed host names (<see cref="SecretHostKey"/>), for a <c>host:</c> scope.
    /// Answered here, not derived in the page, because the key is what the connect resolves —
    /// SSH config alias, port and user included.
    /// </summary>
    private void ResolveHost(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var answer = SecretHostKey.Resolve(JsonPayload.String(payload, "host"));
        if (answer.Error is { } error)
        {
            _sender.ReplyError("secret:resolveHost", ids, error);
            return;
        }
        _sender.Reply("secret:resolveHost", ids, new Dictionary<string, object?>
        {
            ["connectionKey"] = answer.ConnectionKey,
            ["note"] = answer.Note,
        });
    }

    /// <summary>
    /// Which running processes started with which secrets, on this computer and every connected host
    /// (SPEC §5.5) — names, process ids and start times. A host that cannot answer (an older build,
    /// a dropped bridge) is left out rather than failing the whole list.
    /// </summary>
    private async Task UsageAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var hosts = new List<(ISessionBridge Bridge, string Key)>();
        try { hosts.Add((await _vault(CancellationToken.None), "local")); }
        catch (Exception ex) { DiagnosticLog.Log($"[SecretMessageHandler] secret:usage local failed: {ex.GetType().Name}"); }
        hosts.AddRange(_broker.Hosts);

        var answers = await Task.WhenAll(hosts.Select(async h =>
        {
            try
            {
                var reply = await h.Bridge.SendRequestAsync("secret.usage", new { }, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                return reply.Error is null && reply.Result is { } r && r.TryGetProperty("usage", out var u)
                    && u.ValueKind == JsonValueKind.Array
                    ? u.EnumerateArray().Select(e => (h.Key, e.Clone())).ToList()
                    : [];
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[SecretMessageHandler] secret:usage from a host failed: {ex.GetType().Name}");
                return new List<(string, JsonElement)>();
            }
        }));

        var usage = answers.SelectMany(a => a).Select(a => new
        {
            connectionKey = a.Item1,
            name = a.Item2.TryGetProperty("name", out var n) ? n.GetString() : null,
            processes = a.Item2.TryGetProperty("processes", out var p) ? p : default(JsonElement?),
        }).Where(u => u.name is not null);
        _sender.Reply("secret:usage", ids, new Dictionary<string, object?> { ["usage"] = usage.ToList() });
    }

    private async Task RelayAsync(string type, string method, bool mutates, string[] fields, JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            var args = new Dictionary<string, object?>();
            if (payload.ValueKind == JsonValueKind.Object)
                foreach (var field in fields)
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
