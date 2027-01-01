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
/// <para>
/// This computer's own session server asks the same way when one of its terminals wants a change. It has the vault, so
/// nothing is hidden from it or narrowed: the dialog shows where each secret would go, and that is what is stored. Only it
/// may ask about its backups, and a host's request is ignored: the command after each one, which runs on this computer
/// (<c>secret.hookRequested</c>), the folder they go to (<c>secret.folderRequested</c>), and restoring one
/// (<c>secret.restoreRequested</c>), which this window does with the backup it takes, as the dialog showed it.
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

    /// <summary>How long an answer waits for the hosts to have what the vault now says.</summary>
    internal static readonly TimeSpan LendBudget = TimeSpan.FromSeconds(5);

    /// <summary>One host's request. <paramref name="Close"/> is cancelled when it ended elsewhere.</summary>
    /// <param name="ForHost">The host whose secrets it may hear about; null for the vault's own computer, which has them all.</param>
    private sealed record Asked(ISessionBridge Bridge, string ConnectionKey, string? ForHost, string StoreId, JsonElement Request, CancellationTokenSource Close)
    {
        /// <summary>The terminal on this computer that asks, if it is still there.</summary>
        public string? ProcessId => Str(Request, "processId");

        /// <summary>The vault was told: from here on a failure may follow a change, and the host is told to check.</summary>
        public bool VaultTold { get; set; }
    }

    /// <summary>
    /// "The window could not do it", or, once the vault was told, the reason a session server words as "check the vault", also an
    /// older one, which takes a reason it does not know for a no.
    /// </summary>
    private static string FailedOf(Asked asked) => asked.VaultTold ? "window-gone" : "failed";

    /// <summary>The vault refused before it changed anything; any other error may come after the change.</summary>
    private static bool IsRefusal(JsonRpcError error) => error.Code is JsonRpcProtocol.InvalidParams or JsonRpcProtocol.MethodNotFound;

    /// <summary>The last request handled (tests).</summary>
    internal Task Last { get; private set; } = Task.CompletedTask;

    /// <summary>A notification from a session server's bridge; anything but the vault requests is ignored.</summary>
    /// <param name="ownVault">It is this computer's own, which has the vault.</param>
    public void OnNotification(ISessionBridge bridge, string connectionKey, string method, JsonElement? @params, bool ownVault = false)
    {
        var forHost = ownVault ? null : connectionKey;
        if (@params is not { ValueKind: JsonValueKind.Object } p) return;
        var id = p.TryGetProperty("storeId", out var s) ? s.GetString() : null;
        if (string.IsNullOrEmpty(id)) return;
        switch (method)
        {
            case "secret.storeRequested":
                Last = HandleAsync(bridge, connectionKey, forHost, id, p.Clone(), StoreAsync);
                break;
            case "secret.deliveryRequested":
                Last = HandleAsync(bridge, connectionKey, forHost, id, p.Clone(), ChangeDeliveryAsync);
                break;
            case "secret.hookRequested" when ownVault:
                Last = HandleAsync(bridge, connectionKey, forHost, id, p.Clone(), SetHookAsync);
                break;
            case "secret.folderRequested" when ownVault:
                Last = HandleAsync(bridge, connectionKey, forHost, id, p.Clone(), SetFolderAsync);
                break;
            case "secret.restoreRequested" when ownVault:
                Last = HandleAsync(bridge, connectionKey, forHost, id, p.Clone(), RestoreAsync);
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

    private async Task HandleAsync(ISessionBridge bridge, string connectionKey, string? forHost, string storeId, JsonElement request,
        Func<Asked, Task> answer)
    {
        using var cts = new CancellationTokenSource();
        if (!_open.TryAdd(storeId, cts)) return;
        var asked = new Asked(bridge, connectionKey, forHost, storeId, request, cts);
        try
        {
            await answer(asked);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never the message: it may quote params. A bridge that went away has no caller left to tell.
            DiagnosticLog.Log($"[SecretStoreRelay] request from {connectionKey} failed: {ex.GetType().Name}");
            try { await AnswerAsync(bridge, new { storeId, reason = FailedOf(asked) }); }
            catch (Exception inner) when (inner is not OutOfMemoryException) { /* nobody left to tell */ }
        }
        finally
        {
            _open.TryRemove(new KeyValuePair<string, CancellationTokenSource>(storeId, cts));
        }
    }

    /// <summary>The command after each backup, which the user reads in full before it is set.</summary>
    private async Task SetHookAsync(Asked asked)
    {
        var (bridge, connectionKey, _, storeId, request, cts) = asked;
        var secrets = Names(request, "secrets");
        if (Str(request, "command") is not { Length: > 0 } command
            || !request.TryGetProperty("timeoutSeconds", out var t) || !t.TryGetInt32(out var timeoutSeconds))
        {
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        var vault = await _vault(cts.Token);
        var answer = await _asker.AskTerminalAsync(
            new SecretTerminalQuestion("hook", asked.ProcessId, secrets, Command: command, TimeoutSeconds: timeoutSeconds), cts.Token);
        DiagnosticLog.Log($"[SecretStoreRelay] a backup command from a terminal: {answer}");
        if (await TakeApprovedAsync(asked, answer, SecretConsentAnswer.Change) is null) return;
        if (await ChangeVaultAsync(asked, vault, "secret.backup.hook.set", new { command, secrets, timeoutSeconds }) is null) return;
        await AnswerAsync(bridge, new { storeId, changed = new[] { "backup-hook" } });
    }

    /// <summary>The folder the backups go to from now on, or none.</summary>
    private async Task SetFolderAsync(Asked asked)
    {
        var (bridge, _, _, storeId, request, cts) = asked;
        var folder = Str(request, "folder");
        var vault = await _vault(cts.Token);
        var answer = await _asker.AskTerminalAsync(
            new SecretTerminalQuestion("folder", asked.ProcessId, [], Folder: folder, CurrentFolder: Str(request, "currentFolder")), cts.Token);
        DiagnosticLog.Log($"[SecretStoreRelay] a backup folder from a terminal: {answer}");
        if (await TakeApprovedAsync(asked, answer, SecretConsentAnswer.Change) is null) return;
        if (await ChangeVaultAsync(asked, vault, "secret.backup.configure", new { folder }) is not { } set) return;
        await AnswerAsync(bridge, new { storeId, changed = new[] { "backup-folder" }, result = Field(set, "result") });
    }

    /// <summary>
    /// Restores a backup a terminal handed over. The dialog shows each secret it would add or replace as it would be stored, and
    /// the restore is of those names with those choices alone: the vault refuses it when it would do anything else by then.
    /// </summary>
    private async Task RestoreAsync(Asked asked)
    {
        var (bridge, _, _, storeId, request, cts) = asked;
        var vault = await _vault(cts.Token);
        var inVault = await HeldAsync(vault, null, cts.Token);
        var (replaced, keptLocal) = (Names(request, "replaced"), Names(request, "keptLocal"));
        // Each of these is a secret of the vault, and has to be the same one when the restore is done.
        var present = replaced.Concat(keptLocal).Concat(Names(request, "same")).ToList();
        var shown = request.TryGetProperty("secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Array ? ToStore(secrets, null) : [];
        var adopts = Field(request, "adoptsRecoveryKey") is { ValueKind: JsonValueKind.True };
        if (inVault is null || present.Any(n => !inVault.ContainsKey(n)) || !shown.All(s => HasWordsFor(s.Delivery)) || (shown.Count == 0 && !adopts))
        {
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        var answer = await _asker.AskTerminalAsync(new SecretTerminalQuestion("restore", asked.ProcessId, shown.Select(s => s.Name).ToList(),
            replaced, shown, AdoptsRecoveryKey: adopts), cts.Token);
        DiagnosticLog.Log($"[SecretStoreRelay] a restore of {shown.Count} secret(s) from a terminal: {answer}");
        if (await TakeApprovedAsync(asked, answer, SecretConsentAnswer.Change) is not { } taken) return;
        if (Str(taken, "content") is not { } content || Str(taken, "recoveryKey") is not { } recoveryKey
            || await HeldAsync(vault, null, CancellationToken.None) is not { } now
            || present.Any(n => !now.TryGetValue(n, out var held) || !held.SameAs(inVault[n])))
        {
            DiagnosticLog.Log("[SecretStoreRelay] the vault changed, or didn't answer, while the question about a restore was open; nothing restored");
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        var choices = replaced.Select(n => (n, "backup")).Concat(keptLocal.Select(n => (n, "local"))).ToDictionary(c => c.n, c => c.Item2);
        var names = shown.Select(s => s.Name).ToList();
        if (await ChangeVaultAsync(asked, vault, "secret.restore", new { content, recoveryKey, onConflict = "ask", choices, names }) is not { } done) return;
        await AnswerAsync(bridge, new
        {
            storeId,
            restored = names,
            added = Field(done, "added"),
            replaced = Field(done, "replaced"),
            keptLocal = Field(done, "keptLocal"),
            same = Field(done, "same"),
            recovery = Field(done, "recovery"),
        });
        await _vaultChanged();
    }

    /// <summary>
    /// What this window took of the request, or null unless the user said <paramref name="yes"/> and it is this window's now. Taken
    /// before anything changes: two windows never both act on it, and a caller that gave up is not answered with a change it no
    /// longer expects.
    /// </summary>
    private static async Task<JsonElement?> TakeApprovedAsync(Asked asked, SecretConsentAnswer answer, SecretConsentAnswer yes)
    {
        if (asked.Close.IsCancellationRequested) return null; // answered in another window
        if (answer != yes)
        {
            await AnswerAsync(asked.Bridge, new { storeId = asked.StoreId, reason = answer == SecretConsentAnswer.Deny ? "declined" : "dismissed" });
            return null;
        }
        var taken = await asked.Bridge.SendRequestAsync("secret.takeStore", new { storeId = asked.StoreId }, CancellationToken.None);
        if (taken.Error is null) return taken.Result ?? default(JsonElement);
        DiagnosticLog.Log($"[SecretStoreRelay] {asked.ConnectionKey} no longer waits for its change; nothing changed");
        return null;
    }

    /// <summary>The change the user approved. Null: the vault did not confirm it, and the caller was told.</summary>
    private static async Task<JsonElement?> ChangeVaultAsync(Asked asked, ISessionBridge vault, string method, object change)
    {
        asked.VaultTold = true;
        var done = await vault.SendRequestAsync(method, change, CancellationToken.None);
        if (done.Error is not { } e) return done.Result ?? default(JsonElement);
        var reason = IsRefusal(e) ? "failed" : FailedOf(asked);
        DiagnosticLog.Log($"[SecretStoreRelay] the vault did not confirm {method} for {asked.ConnectionKey}: {e.Code} {reason}");
        await AnswerAsync(asked.Bridge, new { storeId = asked.StoreId, reason });
        return null;
    }

    private async Task ChangeDeliveryAsync(Asked asked)
    {
        var (bridge, connectionKey, forHost, storeId, request, cts) = asked;
        var names = Names(request, "names");
        var delivery = Str(request, "delivery");
        var vault = await _vault(cts.Token);
        // Only what the dialog has words for is asked, and only of a vault that could be read: for the
        // secrets this host may use.
        if (names.Count == 0 || !HasWordsFor(delivery) || await HeldAsync(vault, forHost, cts.Token) is not { } held)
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
        var toChange = names.Where(n => held[n].Delivery != delivery).ToList();
        if (toChange.Count == 0)
        {
            // Not taken: another computer's window may have something to ask.
            await AnswerAsync(bridge, new { storeId, reason = "unchanged", unchanged = names });
            return;
        }
        var answer = forHost is null
            ? await _asker.AskTerminalAsync(new SecretTerminalQuestion("delivery", asked.ProcessId, toChange, Delivery: delivery), cts.Token)
            : await _asker.AskDeliveryAsync(connectionKey, toChange, delivery, cts.Token);
        DiagnosticLog.Log($"[SecretStoreRelay] {toChange.Count} secret(s) to {delivery} for {connectionKey}: {answer}");
        if (await TakeApprovedAsync(asked, answer, SecretConsentAnswer.Change) is null) return;
        // Exactly the names the user saw, never what the host hands back.
        if (await ChangeVaultAsync(asked, vault, "secret.setDelivery", new { names = toChange, delivery, forHost }) is null) return;
        // Lent before it is reported, so a terminal opened on "changed" has the new answer; a host that does not take it does not hold that up.
        try { await _vaultChanged().WaitAsync(LendBudget); }
        catch (TimeoutException) { DiagnosticLog.Log("[SecretStoreRelay] a host is slow to take its new leases; reporting the change now"); }
        await AnswerAsync(bridge, new { storeId, changed = toChange, unchanged = names.Except(toChange).ToList() });
    }

    private async Task StoreAsync(Asked asked)
    {
        var (bridge, connectionKey, forHost, storeId, request, cts) = asked;
        var names = request.TryGetProperty("secrets", out var secrets) && secrets.ValueKind == JsonValueKind.Array
            ? secrets.EnumerateArray().Select(e => e.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>().ToList()
            : [];
        if (names.Count == 0) return;
        var replace = request.TryGetProperty("replace", out var r) && r.ValueKind == JsonValueKind.True;

        var vault = await _vault(cts.Token);
        var inVault = await HeldAsync(vault, null, cts.Token);
        var existing = Existing(inVault, names);
        if (forHost is null && inVault is null)
        {
            // Nothing to show the user, and no vault to store in.
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        // A host is told only about secrets it may use; the user is shown all that would be replaced.
        var known = forHost is null ? existing : Existing(await HeldAsync(vault, forHost, cts.Token), names);
        if (known.Count > 0 && !replace)
        {
            await AnswerAsync(bridge, new { storeId, reason = "exists", names = known });
            return;
        }

        // For a terminal on this computer: each secret as it would be, which is what the dialog shows and what is stored.
        var shown = forHost is null ? ToStore(secrets, inVault) : null;
        if (shown is not null && !shown.All(s => HasWordsFor(s.Delivery)))
        {
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        var answer = shown is not null
            ? await _asker.AskTerminalAsync(new SecretTerminalQuestion("store", asked.ProcessId, names, existing, shown), cts.Token)
            : await _asker.AskStoreAsync(connectionKey, names, existing, cts.Token);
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
        // go only where the dialog said (a terminal here), or implied: this computer and the host that asked. A wider
        // scope the host requested is dropped (the user can widen it in Settings > Secrets).
        var origin = new[] { "local", "host:" + connectionKey };
        var items = values.EnumerateArray().Select(v => new
        {
            name = Str(v, "name"),
            value = Str(v, "value"),
            // A host from before aliases sends only envName; the vault folds it in as one alias. An older host sends an empty
            // list when the request named none, so an empty one is no request to take the aliases away.
            aliases = v.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array && al.GetArrayLength() > 0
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
        if (shown is null && items.Any(i => i.asked > i.scopes.Length))
            DiagnosticLog.Log($"[SecretStoreRelay] {connectionKey} asked for wider scopes than this computer and itself; narrowed");
        var toStore = items.Select(i => shown?.First(s => s.Name == i.name) is { } s
            ? new { i.name, i.value, aliases = (IReadOnlyList<string>?)s.Aliases, envName = (string?)null, description = s.Description,
                delivery = (string?)s.Delivery, scopes = s.Scopes }
            : new { i.name, i.value, aliases = (IReadOnlyList<string>?)i.aliases, i.envName, i.description, i.delivery,
                scopes = (IReadOnlyList<string>)(i.scopes.Length == 0 ? origin : i.scopes) }).ToList();

        // The user agreed to replace exactly the ones the dialog named, and no other: the vault refuses the store otherwise.
        // An older one doesn't know mayReplace, so the list is read once more here; without a list nothing is stored.
        if (await HeldAsync(vault, null, CancellationToken.None) is not { } now || names.Any(n => now.ContainsKey(n) && !existing.Contains(n))
            // A secret changed in Settings meanwhile is no longer what the dialog showed: the newer choice stays.
            || shown is not null && existing.Any(n => !now.TryGetValue(n, out var held) || !held.SameAs(inVault![n])))
        {
            DiagnosticLog.Log($"[SecretStoreRelay] the vault changed, or didn't answer, while {connectionKey}'s question was open; nothing stored");
            await AnswerAsync(bridge, new { storeId, reason = "failed" });
            return;
        }
        if (await ChangeVaultAsync(asked, vault, "secret.store",
            new { secrets = toStore, replace = existing.Count > 0, mayReplace = existing }) is null) return;
        await AnswerAsync(bridge, new { storeId, stored = takenNames, replaced = known });
        // New policy: the origin host (and any other they are allowed on) gets them now, not at the next renewal.
        await _vaultChanged();
    }

    private static List<string> Existing(Dictionary<string, Held>? have, IReadOnlyList<string> names) =>
        have is null ? [] : names.Where(have.ContainsKey).ToList();

    /// <summary>
    /// The secrets a terminal wants stored, as they would be in the vault: what the request leaves out stays as it is in a secret
    /// it replaces, and a new one is for this computer and every new terminal on it.
    /// </summary>
    private static List<SecretToStore> ToStore(JsonElement secrets, Dictionary<string, Held>? inVault) =>
        secrets.EnumerateArray().Where(s => Str(s, "name") is not null).Select(s =>
        {
            var name = Str(s, "name")!;
            var held = inVault?.GetValueOrDefault(name);
            return new SecretToStore(name, NamesOrNull(s, "aliases") ?? held?.Aliases ?? [], NamesOrNull(s, "scopes") ?? held?.Scopes ?? ["local"],
                Str(s, "delivery") ?? held?.Delivery ?? "auto", Str(s, "description") ?? held?.Description);
        }).ToList();

    /// <summary>What the vault says of a secret it has.</summary>
    private sealed record Held(string? Delivery, IReadOnlyList<string> Scopes, IReadOnlyList<string> Aliases, string? Description, string? UpdatedAt)
    {
        /// <summary>Nothing of it changed, its value included: every change moves <c>updatedAt</c>.</summary>
        public bool SameAs(Held other) => UpdatedAt == other.UpdatedAt && Delivery == other.Delivery && Description == other.Description
            && Scopes.SequenceEqual(other.Scopes) && Aliases.SequenceEqual(other.Aliases);
    }

    /// <summary>Whether the dialog can say what this delivery does.</summary>
    private static bool HasWordsFor(string? delivery) => delivery is "auto" or "auto-agents" or "on-request";

    /// <summary>
    /// The vault's secrets, by name: all, or those <paramref name="forHost"/> may be given. Null when the vault did
    /// not say, or (an older one) answered for all of them.
    /// </summary>
    private static async Task<Dictionary<string, Held>?> HeldAsync(ISessionBridge vault, string? forHost, CancellationToken ct)
    {
        var have = new Dictionary<string, Held>(StringComparer.Ordinal);
        var list = await vault.SendRequestAsync("secret.list", new { forHost }, ct);
        if (list.Error is not null || list.Result is not { } result
            || !result.TryGetProperty("secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Array
            || Str(result, "forHost") != forHost) return null;
        foreach (var secret in secrets.EnumerateArray())
            if (Str(secret, "name") is { } name)
                have[name] = new Held(Str(secret, "delivery"), Names(secret, "scopes"), Names(secret, "aliases"), Str(secret, "description"), Str(secret, "updatedAt"));
        return have;
    }

    private static List<string> Names(JsonElement e, string name) => NamesOrNull(e, name) ?? [];

    /// <summary>Null: the field is not there.</summary>
    private static List<string>? NamesOrNull(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Distinct().ToList() : null;

    private static Task AnswerAsync(ISessionBridge bridge, object answer) =>
        bridge.SendRequestAsync("secret.answerStore", answer, CancellationToken.None);

    private static JsonElement? Field(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
