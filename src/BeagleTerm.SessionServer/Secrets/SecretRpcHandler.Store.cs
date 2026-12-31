using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// <c>secret.store</c> — a program on this host (<c>bctl secret set</c> / <c>import</c>) adds
/// secrets to the user's vault, with the value read on the host and never put on a command line.
/// </summary>
/// <remarks>
/// <para>
/// With a vault (the local daemon) it stores at once for the window and for a program that shows no process token: the
/// daemon socket is owner-only, so the caller is a process of this user on this computer. For a terminal it is a request
/// to the user, by the same exchange as below; what the vault would refuse is refused before anybody is asked.
/// </para>
/// <para>
/// Without one (a WSL or SSH host) it is always a REQUEST to the user, never a write: such a host is
/// exactly what SPEC §3 assumes may be compromised, and a silent write from it would let any
/// process there plant or overwrite a key in the vault. The daemon holds the values in memory and
/// tells every attached window <c>secret.storeRequested</c> — names and metadata, no values. The
/// window that the user answers in takes the values (<c>secret.takeStore</c>, once, by one client)
/// and reports what it stored (<c>secret.answerStore</c>); the caller's reply waits for that, and
/// <c>secret.storeClosed</c> takes the question down in every other window. No answer in
/// <see cref="StoreAnswerTimeout"/> is an error the caller sees, and the values are dropped. Taking,
/// declining and running out of time each settle the request, and only the first of them counts: "nothing
/// was stored" is said only where no window has the values (tests/Statewalk/models/secret-store-race.kdl).
/// </para>
/// </remarks>
internal sealed partial class SecretRpcHandler
{
    /// <summary>How long a request waits for the user to answer in the window.</summary>
    internal static TimeSpan StoreAnswerTimeout = TimeSpan.FromMinutes(4);

    /// <summary>
    /// How much longer it waits when a window took the values and has not said what became of them. The user
    /// has answered by then; what is left is one write to the vault.
    /// </summary>
    internal static readonly TimeSpan TakenAnswerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Most secrets one store carries; a migration, not a bulk channel.</summary>
    internal const int MaxStoreItems = 64;

    private readonly ConcurrentDictionary<string, ServerClient>? _clients;
    private readonly ConcurrentDictionary<string, PendingStore> _pendingStores = new(StringComparer.Ordinal);

    /// <param name="Aliases">Normalised, the legacy <c>envName</c> folded in (<see cref="SecretVariables"/>); null when the request names none, which keeps those of a replaced secret.</param>
    private sealed record StoreItem(string Name, string Value, IReadOnlyList<string>? Aliases, string? Description, string? Delivery,
        IReadOnlyList<string>? Scopes);

    /// <summary>One request that waits for the user: a store (this file), a delivery change (<c>.Delivery.cs</c>) or a backup hook (<c>.Backup.cs</c>).</summary>
    /// <param name="taken">What <c>secret.takeStore</c> hands the window the user approved in.</param>
    /// <param name="doneKey">The answer's field that says it was done: <c>stored</c> or <c>changed</c>.</param>
    /// <param name="oneVault">The windows all look in this computer's vault, so what one says without its user holds for all.</param>
    private sealed class PendingStore(object taken, string doneKey, string callerId, bool oneVault)
    {
        public object Taken { get; } = taken;
        public string DoneKey { get; } = doneKey;
        public string CallerId { get; } = callerId;
        /// <summary>
        /// Who settled the request: the client that took it or declined it, <see cref="Expired"/>, or <see cref="AllPassed"/>.
        /// Set once (<see cref="TryClaim"/>); only that client may answer.
        /// </summary>
        public string? TakenBy;
        /// <summary>The caller was told that nobody answered. Not a client id.</summary>
        public const string Expired = "";
        /// <summary>No window has anything to ask its user. Not a client id.</summary>
        public const string AllPassed = "all-passed";
        public bool TryClaim(string by) => Interlocked.CompareExchange(ref TakenBy, by, null) is null;
        public TaskCompletionSource<JsonElement?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Answers a window gives without its user, least telling first. Each window looks in the vault of its own computer, so
        /// one of these says nothing about the others: the request ends with the most telling one when every window gave one.
        /// With <c>oneVault</c> the first one ends it.
        /// </summary>
        private static readonly string[] Unasked = ["not-found", "unchanged", "exists", "failed"];

        private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
        private int _best = -1;
        private JsonElement? _bestAnswer;

        public static bool IsUnasked(string? reason) => Array.IndexOf(Unasked, reason) >= 0;

        public void Asking(IEnumerable<ServerClient> windows)
        {
            lock (_asked) _asked.UnionWith(windows.Select(w => w.Id));
        }

        /// <summary>A window has nothing to ask its user.</summary>
        public void Pass(string windowId, string reason, JsonElement answer)
        {
            lock (_asked)
            {
                if (!_asked.Remove(windowId)) return;
                if (oneVault) _asked.Clear();
                if (Array.IndexOf(Unasked, reason) is var rank && rank > _best) (_best, _bestAnswer) = (rank, answer);
                EndIfAllPassed();
            }
        }

        /// <summary>A window went away, or was not reached.</summary>
        public void Left(string windowId)
        {
            lock (_asked)
            {
                if (_asked.Remove(windowId)) EndIfAllPassed();
            }
        }

        private void EndIfAllPassed()
        {
            if (_asked.Count == 0 && _bestAnswer is { } answer && TryClaim(AllPassed))
                Answer.TrySetResult(answer);
        }
    }

    /// <summary>Open questions (tests).</summary>
    internal int PendingStoreCount => _pendingStores.Count;
    internal IEnumerable<string> PendingStoreIds => _pendingStores.Keys;

    private void RegisterStore()
    {
        Register("secret.store", RpcWork.Plumbing, HandleStore);
        Register("secret.takeStore", RpcWork.Plumbing, HandleTakeStore);
        Register("secret.answerStore", RpcWork.Plumbing, HandleAnswerStore);
        Register("secret.setDelivery", RpcWork.Plumbing, HandleSetDelivery);
    }

    private async Task HandleStore(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (ParseStoreItems(request, out var problem) is not { } items)
        {
            await BadAsync(client, request, problem!, ct);
            return;
        }
        var replace = request.GetParam("replace") is { ValueKind: JsonValueKind.True };
        var asks = AsksUser(client, request);

        if (_vault is { } vault)
        {
            var existing = items.Where(i => vault.Get(i.Name) is not null).Select(i => i.Name).ToList();
            // `mayReplace`: the ones the user was shown (SecretStoreRelay); without it, replace means all of them.
            IReadOnlyCollection<string>? mayReplace = !replace ? [] : request.GetParam("mayReplace") is { ValueKind: JsonValueKind.Array } shown
                ? shown.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).ToList() : null;
            try
            {
                // All or nothing: a refusal on the third item must not leave the first two stored
                // behind an error that says nothing was.
                vault.PutAll(items.Select(i => new SecretVault.PutItem(i.Name, i.Value, i.Aliases, i.Description,
                    i.Delivery, i.Scopes)).ToList(), mayReplace, checkOnly: asks);
            }
            catch (SecretVault.SecretsExistException ex)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "Already in the vault (pass replace to overwrite)", new { reason = "exists", names = ex.Names }, ct);
                return;
            }
            catch (ArgumentException ex)
            {
                // Validated per item above, so this is a rule the parse does not repeat (a scope's shape).
                await BadAsync(client, request, ex.Message, ct);
                return;
            }
            if (!asks)
            {
                VaultChanged();
                await client.ReplyAsync(request, new { stored = items.Select(i => i.Name), replaced = existing, via = "vault" }, ct);
                return;
            }
        }

        await AskWindowToStoreAsync(client, request, items, replace, ct);
    }

    /// <summary>
    /// Where there is no vault, and for a terminal, these ask the user in the window, and the answer is this connection's.
    /// Otherwise they are changes to the vault.
    /// </summary>
    internal override LiveUpgrade.HandoverRule? HandoverRuleOf(JsonRpcRequest request)
    {
        var asks = request.Method switch
        {
            "secret.restore" => _vault is null,
            "secret.store" or "secret.setDelivery" or "secret.backup.hook.set" =>
                _vault is null || request.GetStringParam(ProcessTokens.Param) is { Length: > 0 },
            _ => false,
        };
        return asks ? LiveUpgrade.HandoverRule.AskAgain : null;
    }

    private Task AskWindowToStoreAsync(ServerClient client, JsonRpcRequest request, IReadOnlyList<StoreItem> items,
        bool replace, CancellationToken ct) =>
        AskWindowsAsync(client, request, new PendingStore(new
        {
            replace,
            // `envName` for a GUI from before aliases, which relays only that.
            secrets = items.Select(i => new { name = i.Name, value = i.Value, aliases = i.Aliases,
                envName = i.Aliases is { Count: > 0 } a ? a[0] : null, description = i.Description,
                delivery = i.Delivery, scopes = i.Scopes }),
        }, "stored", client.Id, _vault is not null), "secret.storeRequested", id => new
        {
            storeId = id,
            processId = CallerIdentity.Of(client, request).ProcessId,
            replace,
            secrets = items.Select(i => new { name = i.Name, aliases = i.Aliases, description = i.Description,
                delivery = i.Delivery, scopes = i.Scopes }),
        }, new AskWords("approve storing secrets", "store the secrets", "nothing was stored"),
        (done, answer) => new { stored = done, replaced = answer.TryGetProperty("replaced", out var r) ? r : default(JsonElement?), via = "window" }, ct);

    private const string TakerSilent =
        "The BeagleTerm window that took the request did not say whether it was done; check the vault before retrying";

    /// <param name="Approve">"No window is attached to this host to …".</param>
    /// <param name="Do">"The window could not …".</param>
    /// <param name="Nothing">What a request that was not granted left behind.</param>
    private sealed record AskWords(string Approve, string Do, string Nothing);

    private async Task AskWindowsAsync(ServerClient client, JsonRpcRequest request, PendingStore pending, string method,
        Func<string, object> question, AskWords words, Func<JsonElement, JsonElement, object> granted, CancellationToken ct)
    {
        // Only a LOCAL window may be asked: it is where the user sees the question. Any other client of
        // this daemon (an events watcher, another agent) would make "delivered" non-zero with nobody
        // to answer, or could take the values itself. A remote window (a phone through the web host) is
        // never asked, never takes the values and never answers: a secret is approved at the computer.
        var windows = _clients?.Values.Where(c => c.Id != client.Id && c.IsLocalWindow).ToArray() ?? [];
        var id = "store-" + Guid.NewGuid().ToString("N");
        pending.Asking(windows);
        _pendingStores[id] = pending;
        try
        {
            var asked = JsonRpcProtocol.SerializeNotification(method, question(id));
            var delivered = await TellAsync(windows, asked, ct, (w, ex) =>
            {
                ServerLog.Log($"[secrets] could not ask client {w.Id} ({method}): {ex.GetType().Name}");
                pending.Left(w.Id);
            });
            if (delivered == 0)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"No BeagleTerm window is attached to this host to {words.Approve}", new { reason = "no-window" }, ct);
                return;
            }

            JsonElement? answer;
            try
            {
                answer = await pending.Answer.Task.WaitAsync(StoreAnswerTimeout, _time, ct);
            }
            catch (TimeoutException) when (!pending.TryClaim(PendingStore.Expired))
            {
                // A window has the request, or its "no" is on the way: the caller hears that, never "nothing was stored".
                try { answer = await pending.Answer.Task.WaitAsync(TakenAnswerTimeout, _time, ct); }
                catch (TimeoutException) { answer = JsonSerializer.SerializeToElement(new { reason = "unconfirmed" }); }
            }
            catch (TimeoutException)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"Nobody answered in the BeagleTerm window; {words.Nothing}", new { reason = "unanswered" }, ct);
                return;
            }

            if (answer is { } a && a.TryGetProperty(pending.DoneKey, out var done) && done.ValueKind == JsonValueKind.Array)
            {
                await client.ReplyAsync(request, granted(done, a), ct);
                return;
            }
            var reason = answer is { } d && d.TryGetProperty("reason", out var rs) && rs.GetString() is { } s ? s : "declined";
            if (reason == "unchanged")
            {
                await client.ReplyAsync(request, granted(JsonSerializer.SerializeToElement(Array.Empty<string>()), answer!.Value), ct);
                return;
            }
            var message = reason switch
            {
                "exists" => "Already in the vault (pass replace to overwrite)",
                "not-found" => _vault is null ? $"Not in the vault, or not allowed on this host; {words.Nothing}" : $"Not in the vault; {words.Nothing}",
                "failed" => $"The window could not {words.Do}",
                "window-gone" or "unconfirmed" => TakerSilent,
                _ => $"Declined in the BeagleTerm window; {words.Nothing}",
            };
            var names = answer is { } n && n.TryGetProperty("names", out var ns) ? ns : default(JsonElement?);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason, names }, ct);
        }
        finally
        {
            _pendingStores.TryRemove(id, out _);
            var closed = JsonRpcProtocol.SerializeNotification("secret.storeClosed", new { storeId = id });
            await TellAsync(windows, closed, CancellationToken.None); // a window that went away has nothing to take down
        }
    }

    /// <summary>Writes to the windows side by side, so one that reads nothing holds up no other. Returns how many were reached.</summary>
    private static async Task<int> TellAsync(IReadOnlyList<ServerClient> windows, string line, CancellationToken ct,
        Action<ServerClient, Exception>? missed = null)
    {
        var reached = await Task.WhenAll(windows.Select(async w =>
        {
            try
            {
                await w.WriteLineAsync(line, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                missed?.Invoke(w, ex);
                return false;
            }
        }));
        return reached.Count(r => r);
    }

    /// <summary>
    /// A client went away. A request it TOOK can now never be answered, and its caller used to wait
    /// out <see cref="StoreAnswerTimeout"/> (minutes) for a window that was gone; it is told at once.
    /// The window may have stored some or all of it before it went, so the answer says to check
    /// rather than claiming nothing was stored. A request that nobody took stays open for the other
    /// windows, and ends when all of those have passed.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        foreach (var pending in _pendingStores.Values)
        {
            if (Volatile.Read(ref pending.TakenBy) != clientId)
            {
                pending.Left(clientId);
                continue;
            }
            pending.Answer.TrySetResult(JsonSerializer.SerializeToElement(new { reason = "window-gone" }));
        }
    }

    /// <summary>The window the user approved in takes the values — once, and only that window, never a terminal.</summary>
    private async Task HandleTakeStore(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedTerminalAsync(client, request, ct)) return;
        var id = request.GetStringParam("storeId");
        if (id is null || !client.IsLocalWindow || !_pendingStores.TryGetValue(id, out var pending) || pending.CallerId == client.Id
            || !pending.TryClaim(client.Id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such store request", new { reason = "not-found" }, ct);
            return;
        }
        await client.ReplyAsync(request, pending.Taken, ct);
    }

    /// <summary>
    /// What became of a request: <c>{stored, replaced}</c> or <c>{changed, unchanged}</c> from the window
    /// that took it, or <c>{reason}</c>. Before one took it, a user's refusal in any window ends it, and closes it to the others in the
    /// same step; what a window says without its user (not-found / unchanged / exists / failed) ends it only when all of them did.
    /// Once taken, only the taker answers.
    /// </summary>
    private async Task HandleAnswerStore(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("storeId");
        if (id is null || !client.IsLocalWindow || !_pendingStores.TryGetValue(id, out var pending) || pending.CallerId == client.Id
            || (Volatile.Read(ref pending.TakenBy) is { } taker && taker != client.Id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such store request", new { reason = "not-found" }, ct);
            return;
        }
        var done = request.GetParam(pending.DoneKey) is { ValueKind: JsonValueKind.Array };
        if (done && pending.TakenBy is null)
        {
            await BadAsync(client, request, $"take the request before reporting it {pending.DoneKey}", ct);
            return;
        }
#if STATEWALK_SEAMS
        StatewalkSeams.At("secret.store.declining");
#endif
        var answer = request.Params is { } p ? p.Clone() : default(JsonElement?);
        if (Volatile.Read(ref pending.TakenBy) is null && answer is { } a
            && request.GetStringParam("reason") is { } reason && PendingStore.IsUnasked(reason))
        {
            pending.Pass(client.Id, reason, a);
            await client.ReplyAsync(request, new { ok = true }, ct);
            return;
        }
        // A decline settles the request, unless a window took it since the look above: then this window's "no" came
        // too late, and the caller must not be told that nothing was stored.
        if ((!pending.TryClaim(client.Id) && pending.TakenBy != client.Id) || !pending.Answer.TrySetResult(answer))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such store request", new { reason = "not-found" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { ok = true }, ct);
    }

    private static IReadOnlyList<StoreItem>? ParseStoreItems(JsonRpcRequest request, out string? problem)
    {
        problem = null;
        if (request.GetParam("secrets") is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() == 0)
        {
            problem = "secrets is required";
            return null;
        }
        if (array.GetArrayLength() > MaxStoreItems)
        {
            problem = $"at most {MaxStoreItems} secrets at once";
            return null;
        }
        var items = new List<StoreItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in array.EnumerateArray())
        {
            string? Str(string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var name = Str("name");
            if (!SecretRules.IsValidName(name))
            {
                problem = "each secret needs a name that is a valid environment variable name";
                return null;
            }
            if (!seen.Add(name!))
            {
                problem = "a secret is named twice";
                return null;
            }
            var value = Str("value");
            if (SecretRules.ValueProblem(value) is { } vp)
            {
                problem = $"{name}: {vp}";
                return null;
            }
            var envName = Str("envName");
            if (envName is not null && !SecretRules.IsValidName(envName))
            {
                problem = $"{name}: envName must be a valid environment variable name";
                return null;
            }
            // `aliases`, plus an older bctl's single `envName` (`--env VAR`).
            IReadOnlyList<string>? aliases;
            try
            {
                var given = el.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array
                    ? al.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null).ToList()
                    : null;
                aliases = given is null && envName is null ? null
                    : SecretVariables.Normalize(name!, [.. given ?? [], .. SecretVariables.FromLegacyEnvName(name!, envName)]);
            }
            catch (ArgumentException ex)
            {
                problem = $"{name}: {ex.Message}";
                return null;
            }
            var description = Str("description");
            if (description is { Length: > SecretRules.MaxDescriptionChars })
            {
                problem = $"{name}: description is longer than {SecretRules.MaxDescriptionChars} characters";
                return null;
            }
            IReadOnlyList<string>? scopes = null;
            if (el.TryGetProperty("scopes", out var sc) && sc.ValueKind == JsonValueKind.Array)
            {
                scopes = sc.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).ToList();
                if (scopes.Count > SecretRules.MaxScopes)
                {
                    problem = $"{name}: more than {SecretRules.MaxScopes} scopes";
                    return null;
                }
            }
            items.Add(new StoreItem(name!, value!, aliases, description, Str("delivery"), scopes));
        }
        return items;
    }
}
