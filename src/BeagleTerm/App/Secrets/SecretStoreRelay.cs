using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Secrets;

/// <summary>
/// A WSL or SSH host asked to add secrets to the user's vault (<c>bctl secret set</c> /
/// <c>import</c> there → the host's daemon <c>secret.storeRequested</c>). The vault is on this
/// computer and the user is in this window, so this is where the question is asked and, on "Store",
/// where the values are carried from that host's daemon to the local one.
/// </summary>
/// <remarks>
/// The host's request only names the secrets; the values are taken (<c>secret.takeStore</c>) after
/// the user says Store, so a declined or ignored request never moves a value. Unless the request named
/// its scopes, a stored secret is allowed on this computer and on the host it came from — the host
/// that was already using it. Whatever happens, the host hears an answer (<c>secret.answerStore</c>)
/// so its caller is not left waiting out the daemon's timeout; another window that answered first
/// takes the question down here (<c>secret.storeClosed</c>).
/// <para>
/// <c>secret.deliveryRequested</c> (<c>bctl secret delivery</c> there) is the same exchange without a value: the
/// user is shown the names that would change, and the window changes the vault (<c>secret.setDelivery</c>).
/// </para>
/// </remarks>
internal sealed class SecretStoreRelay
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _vault;
    private readonly ISecretConsentAsker _asker;
    private readonly Func<Task> _vaultChanged;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _open = new(StringComparer.Ordinal);

    public SecretStoreRelay(Func<CancellationToken, Task<ISessionBridge>> vaultBridge, ISecretConsentAsker asker, Func<Task> vaultChanged)
    {
        _vault = vaultBridge;
        _asker = asker;
        _vaultChanged = vaultChanged;
    }

    /// <summary>The last request handled (tests).</summary>
    internal Task Last { get; private set; } = Task.CompletedTask;

    /// <summary>A notification from a remote host's bridge; anything but the vault requests is ignored.</summary>
    public void OnNotification(ISessionBridge bridge, string connectionKey, string method, JsonElement? @params)
    {
        if (@params is not { ValueKind: JsonValueKind.Object } p) return;
        var id = p.TryGetProperty("storeId", out var s) ? s.GetString() : null;
        if (string.IsNullOrEmpty(id)) return;
        switch (method)
        {
            case "secret.storeRequested":
                Last = HandleAsync(bridge, connectionKey, id, p.Clone(), StoreAsync);
                break;
            case "secret.deliveryRequested":
                Last = HandleAsync(bridge, connectionKey, id, p.Clone(), ChangeDeliveryAsync);
                break;
            case "secret.storeClosed":
                if (_open.TryRemove(id, out var cts))
                {
                    try { cts.Cancel(); }
                    catch (ObjectDisposedException) { /* the request finished as it was closed */ }
                }
                break;
        }
    }

    private async Task HandleAsync(ISessionBridge bridge, string connectionKey, string storeId, JsonElement request,
        Func<ISessionBridge, string, string, JsonElement, CancellationTokenSource, Task> answer)
    {
        using var cts = new CancellationTokenSource();
        if (!_open.TryAdd(storeId, cts)) return;
        try
        {
            await answer(bridge, connectionKey, storeId, request, cts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never the message: it may quote params. A bridge that went away has no caller left to tell.
            DiagnosticLog.Log($"[SecretStoreRelay] request from {connectionKey} failed: {ex.GetType().Name}");
            try { await AnswerAsync(bridge, new { storeId, reason = "failed" }); }
            catch (Exception inner) when (inner is not OutOfMemoryException) { /* nobody left to tell */ }
        }
        finally
        {
            _open.TryRemove(new KeyValuePair<string, CancellationTokenSource>(storeId, cts));
        }
    }

    private async Task ChangeDeliveryAsync(ISessionBridge bridge, string connectionKey, string storeId, JsonElement request, CancellationTokenSource cts)
    {
        var names = Names(request, "names");
        var delivery = Str(request, "delivery");
        var vault = await _vault(cts.Token);
        // Only what the dialog has words for is asked, and only of a vault that could be read.
        if (names.Count == 0 || delivery is not ("auto" or "on-request") || await DeliveriesAsync(vault, cts.Token) is not { } held)
        {
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        var missing = names.Where(n => !held.ContainsKey(n)).ToList();
        if (missing.Count > 0)
        {
            await AnswerAsync(bridge, new { storeId, reason = "not-found", names = missing });
            return;
        }
        // Asked only about what would change: a name that has this delivery already is no decision.
        var toChange = names.Where(n => held[n] != delivery).ToList();
        if (toChange.Count > 0)
        {
            var answer = await _asker.AskDeliveryAsync(connectionKey, toChange, delivery, cts.Token);
            DiagnosticLog.Log($"[SecretStoreRelay] {toChange.Count} secret(s) to {delivery} for {connectionKey}: {answer}");
            if (cts.IsCancellationRequested) return; // answered in another window
            if (answer != SecretConsentAnswer.Change)
            {
                await AnswerAsync(bridge, new { storeId, reason = answer == SecretConsentAnswer.Deny ? "declined" : "dismissed" });
                return;
            }
        }

        // Taken before anything changes: two windows never both act on it, and a caller that gave up is not
        // answered with a change it no longer expects.
        var taken = await bridge.SendRequestAsync("secret.takeStore", new { storeId }, CancellationToken.None);
        if (taken.Error is not null)
        {
            DiagnosticLog.Log($"[SecretStoreRelay] {connectionKey} no longer waits for its delivery change; nothing changed");
            return;
        }
        if (toChange.Count > 0)
        {
            // Exactly the names the user saw, never what the host hands back.
            var done = await vault.SendRequestAsync("secret.setDelivery", new { names = toChange, delivery }, CancellationToken.None);
            if (done.Error is { } e)
            {
                DiagnosticLog.Log($"[SecretStoreRelay] the vault refused a delivery change for {connectionKey}: {e.Code}");
                await AnswerAsync(bridge, new { storeId, reason = "failed" });
                return;
            }
        }
        await AnswerAsync(bridge, new { storeId, changed = toChange, unchanged = names.Except(toChange).ToList() });
        if (toChange.Count > 0) await _vaultChanged();
    }

    private async Task StoreAsync(ISessionBridge bridge, string connectionKey, string storeId, JsonElement request, CancellationTokenSource cts)
    {
        var names = request.TryGetProperty("secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Array
            ? secrets.EnumerateArray().Select(e => e.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>().ToList()
            : [];
        if (names.Count == 0) return;
        var replace = request.TryGetProperty("replace", out var r) && r.ValueKind == JsonValueKind.True;

        var vault = await _vault(cts.Token);
        var existing = await ExistingAsync(vault, names, cts.Token);
        if (existing.Count > 0 && !replace)
        {
            await AnswerAsync(bridge, new { storeId, reason = "exists", names = existing });
            return;
        }

        var answer = await _asker.AskStoreAsync(connectionKey, names, existing, cts.Token);
        DiagnosticLog.Log($"[SecretStoreRelay] {names.Count} secret(s) from {connectionKey}: {answer}");
        if (cts.IsCancellationRequested) return; // answered in another window
        if (answer != SecretConsentAnswer.Store)
        {
            await AnswerAsync(bridge, new { storeId, reason = answer == SecretConsentAnswer.Deny ? "declined" : "dismissed" });
            return;
        }

        var taken = await bridge.SendRequestAsync("secret.takeStore", new { storeId }, CancellationToken.None);
        if (taken.Error is not null || taken.Result is not { } t
            || !t.TryGetProperty("secrets", out var values) || values.ValueKind != JsonValueKind.Array)
        {
            // Taken or not, this window is the one that must answer: silence would leave the
            // caller waiting out the whole answer timeout after the user pressed Store.
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }

        // The host is not trusted to change the question after the user answered it. What is
        // stored is exactly what was shown — the same names, no more and no fewer — and each may
        // go only where the dialog implied: this computer and the host that asked. A wider scope
        // the host requested is dropped (the user can widen it in Settings > Secrets).
        var origin = new[] { "local", "host:" + connectionKey };
        var items = values.EnumerateArray().Select(v => new
        {
            name = Str(v, "name"),
            value = Str(v, "value"),
            // A host from before aliases sends only envName; the vault folds it in as one alias.
            aliases = v.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array
                ? al.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                : null,
            envName = Str(v, "envName"),
            description = Str(v, "description"),
            delivery = Str(v, "delivery"),
            scopes = v.TryGetProperty("scopes", out var sc) && sc.ValueKind == JsonValueKind.Array
                ? sc.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(origin.Contains).Distinct().ToArray()
                : origin,
            asked = v.TryGetProperty("scopes", out var sc2) && sc2.ValueKind == JsonValueKind.Array ? sc2.GetArrayLength() : 0,
        }).ToList();
        var takenNames = items.Select(i => i.name).ToList();
        if (takenNames.Count != names.Count || takenNames.Any(n => n is null) || !new HashSet<string>(takenNames!, StringComparer.Ordinal).SetEquals(names))
        {
            DiagnosticLog.Log($"[SecretStoreRelay] {connectionKey} handed back other secrets than the user approved; nothing stored");
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        if (items.Any(i => i.asked > i.scopes.Length))
            DiagnosticLog.Log($"[SecretStoreRelay] {connectionKey} asked for wider scopes than this computer and itself; narrowed");
        var toStore = items.Select(i => new { i.name, i.value, i.aliases, i.envName, i.description, i.delivery,
            scopes = i.scopes.Length == 0 ? origin : i.scopes }).ToList();

        var stored = await vault.SendRequestAsync("secret.store", new { secrets = toStore, replace }, CancellationToken.None);
        if (stored.Error is { } e)
        {
            var reason = e.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var rs) && rs.GetString() == "exists"
                ? "exists" : "failed";
            DiagnosticLog.Log($"[SecretStoreRelay] the vault refused secrets from {connectionKey}: {e.Code} {reason}");
            await AnswerAsync(bridge, new { storeId, reason, names = existing });
            return;
        }
        await AnswerAsync(bridge, new { storeId, stored = takenNames, replaced = existing });
        // New policy: the origin host (and any other they are allowed on) gets them now, not at the next renewal.
        await _vaultChanged();
    }

    private static async Task<List<string>> ExistingAsync(ISessionBridge vault, IReadOnlyList<string> names, CancellationToken ct)
    {
        var have = await DeliveriesAsync(vault, ct);
        return have is null ? [] : names.Where(have.ContainsKey).ToList();
    }

    /// <summary>Every secret in the vault, by name, with its delivery; null when the vault did not say.</summary>
    private static async Task<Dictionary<string, string?>?> DeliveriesAsync(ISessionBridge vault, CancellationToken ct)
    {
        var have = new Dictionary<string, string?>(StringComparer.Ordinal);
        var list = await vault.SendRequestAsync("secret.list", new { }, ct);
        if (list.Error is not null || list.Result is not { } result
            || !result.TryGetProperty("secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Array) return null;
        foreach (var secret in secrets.EnumerateArray())
            if (Str(secret, "name") is { } name) have[name] = Str(secret, "delivery");
        return have;
    }

    private static List<string> Names(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Distinct().ToList() : [];

    private static Task AnswerAsync(ISessionBridge bridge, object answer) =>
        bridge.SendRequestAsync("secret.answerStore", answer, CancellationToken.None);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
