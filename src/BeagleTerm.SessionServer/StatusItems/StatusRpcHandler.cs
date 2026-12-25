using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.StatusItems;

/// <summary>
/// <c>status.*</c> (docs/features/status-items.md): the items this host puts on the window's status bar.
///
/// <list type="bullet">
/// <item><c>status.set {key, text, title?, tone?, click?, icon?, short?, long?, meter?, segments?, tooltip?}</c> — a terminal puts (or replaces in place) its item
/// <c>key</c>. The terminal is the one its <c>callerToken</c> proves (AGENTS.md security item 6); the item is its own and
/// goes when it ends. The rich parts are <see cref="StatusItemRich"/>'s, advertised as <c>status.items.rich</c>.</item>
/// <item><c>status.clear {key}</c> — a terminal removes its own item.</item>
/// <item><c>status.list {subscribe?, window?}</c> — every item; <c>subscribe</c> also sends this client each change as
/// <c>status.changed {daemonInstanceId, items}</c> (the whole list: it is small and bounded).</item>
/// <item><c>status.configure {items: [{id, label, command, intervalSeconds?, timeoutSeconds?}]}</c> — the desktop window's
/// configured commands for this host (<see cref="StatusCommandRunner"/>).</item>
/// <item><c>status.run {id}</c> — a window clicked a configured item: run it again now.</item>
/// </list>
/// </summary>
internal sealed class StatusRpcHandler : RpcHandlerBase, IDisposable
{
    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();

    public StatusRpcHandler(StatusItemStore? store = null, StatusCommandRunner? runner = null)
    {
        Store = store ?? new StatusItemStore();
        Runner = runner ?? new StatusCommandRunner(Store);
        Store.Changed = () => Announcements.Say(Broadcast);
        Register("status.set", RpcWork.Plumbing, HandleSet);
        Feature("status.items.rich"); // StatusItemRich.FeatureName, spelled out for the capabilities check
        Register("status.clear", RpcWork.Plumbing, HandleClear);
        Register("status.list", RpcWork.Plumbing, HandleList);
        Register("status.configure", RpcWork.Plumbing, HandleConfigure);
        Register("status.run", RpcWork.NewWork, HandleRun);
    }

    public StatusItemStore Store { get; }
    public StatusCommandRunner Runner { get; }

    internal int SubscriberCountForTest => _subscribers.Count;

    /// <summary>One list at a time: two read together could reach a window with the older one last.</summary>
    internal Announcements Announcements { get; } = new("status items");

    /// <summary>A client left: it hears nothing more, and the commands only it configured stop.</summary>
    public void CleanupClient(string clientId)
    {
        _subscribers.TryRemove(clientId, out _);
        Runner.Release(clientId);
    }

    /// <summary>A terminal left the daemon's index: its items go with it. Wired from <see cref="ProcessRpcHandler.ProcessGone"/>.</summary>
    public void OnProcessGone(string processId) => Store.OwnerGone(processId);

    private void Broadcast()
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification("status.changed", ListPayload());
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    private object ListPayload() => new
    {
        daemonInstanceId = SessionServer.InstanceId,
        items = Store.List().Select(i => i.Wire()).ToArray(),
    };

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct,
        string? field = null)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message,
            field is null ? new { reason } : new { reason, field }, ct);

    /// <summary>The terminal a request is from, or null after refusing it.</summary>
    private static async Task<string?> OwnerOf(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is { } owner) return owner;
        await Refuse(client, request, CallerIdentity.NoIdentity.Message, CallerIdentity.NoIdentity.Reason, ct);
        return null;
    }

    private async Task HandleSet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerOf(client, request, ct) is not { } owner) return;
        var key = request.GetStringParam("key");
        if (!StatusItemText.IsValidKey(key))
        {
            await Refuse(client, request, "key must be 1-64 letters, digits or . _ : - (starting with a letter or digit)", "bad-key", ct, "key");
            return;
        }
        if (request.GetParam("text") is not { ValueKind: JsonValueKind.String } rawText)
        {
            await Refuse(client, request, "text is required", "bad-text", ct, "text");
            return;
        }
        var raw = rawText.GetString()!;
        var text = StatusItemText.OneLine(raw);
        if (text.Length == 0)
        {
            await Refuse(client, request, "text is empty (use status clear to remove an item)", "bad-text", ct, "text");
            return;
        }
        var tone = request.GetStringParam("tone");
        if (tone is { Length: > 0 } && !StatusItemText.Tones.Contains(tone))
        {
            await Refuse(client, request, "tone must be ok, warn, bad or info", "bad-tone", ct, "tone");
            return;
        }
        var click = request.GetStringParam("click");
        if (click is { Length: > 0 } && (click.Length > StatusItemText.MaxClickChars || click.Any(c => c is '\0' or '\n' or '\r')))
        {
            await Refuse(client, request, $"click must be one command line of at most {StatusItemText.MaxClickChars} characters", "bad-click", ct, "click");
            return;
        }
        var title = StatusItemText.Title(request.GetStringParam("title"));
        if (StatusItemRich.Parse(request.GetParam, out var rich) is { } badRich)
        {
            await Refuse(client, request, badRich.Message, "bad-rich", ct, badRich.Field);
            return;
        }
        var refused = Store.SetPushed(owner, key!, text, title, string.IsNullOrEmpty(tone) ? null : tone,
            string.IsNullOrEmpty(click) ? null : click, out var item, rich);
        if (refused is not null)
        {
            await Refuse(client, request,
                $"Too many status items: a terminal holds at most {StatusItemStore.MaxPerProcess}, a host {StatusItemStore.MaxPushed}",
                refused, ct);
            return;
        }
        if (request.IsNotification) return;
        await client.ReplyAsync(request, new
        {
            id = item!.Id,
            key,
            text = item.Text,
            truncated = StatusItemText.OneLine(raw, int.MaxValue) != text,
            clickAction = item.ClickAction,
        }, ct);
    }

    private async Task HandleClear(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerOf(client, request, ct) is not { } owner) return;
        var key = request.GetStringParam("key");
        if (!StatusItemText.IsValidKey(key))
        {
            await Refuse(client, request, "key must be 1-64 letters, digits or . _ : -", "bad-key", ct, "key");
            return;
        }
        var cleared = Store.ClearPushed(owner, key!);
        if (!request.IsNotification) await client.ReplyAsync(request, new { key, cleared }, ct);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _subscribers[client.Id] = client;
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
        }
        if (request.IsNotification) return;
        await client.ReplyAsync(request, ListPayload(), ct);
    }

    private async Task HandleConfigure(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // Only the user's own window on this computer chooses commands this host runs on its own.
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            await Refuse(client, request, "Only the BeagleTerm window configures status-bar commands", "not-window", ct);
            return;
        }
        if (ParseSpecs(request.GetParam("items"), out var specs) is { } bad)
        {
            await Refuse(client, request, bad.Message, "bad-item", ct, bad.Field);
            return;
        }
        Runner.Configure(client.Id, specs);
        // Gone while this was applied: what it configured stops at once rather than with the next cleanup.
        if (LateRegistration.UndoIfClientGone(client, () => Runner.Release(client.Id))) return;
        if (!request.IsNotification) await client.ReplyAsync(request, new { configured = specs.Count }, ct);
    }

    private async Task HandleRun(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (!client.IsWindow)
        {
            await Refuse(client, request, "Only a BeagleTerm window runs a status-bar command", "not-window", ct);
            return;
        }
        var id = request.GetStringParam("id");
        if (id is { Length: > 2 } && id.StartsWith("c:", StringComparison.Ordinal)) id = id[2..];
        var state = string.IsNullOrEmpty(id) ? "not-found" : Runner.RunNow(id);
        if (state == "not-found")
        {
            await Refuse(client, request, "No such configured status item", "not-found", ct, "id");
            return;
        }
        if (!request.IsNotification) await client.ReplyAsync(request, new { id, state }, ct);
    }

    internal sealed record BadSpec(string Message, string Field);

    /// <summary>The configured commands a window sent, each checked; null when every one is well formed.</summary>
    internal static BadSpec? ParseSpecs(JsonElement? items, out List<StatusCommandSpec> specs)
    {
        specs = [];
        if (items is not { ValueKind: JsonValueKind.Array } arr) return new("items must be an array", "items");
        if (arr.GetArrayLength() > StatusCommandSpec.MaxPerWindow)
            return new($"At most {StatusCommandSpec.MaxPerWindow} configured items", "items");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        foreach (var el in arr.EnumerateArray())
        {
            var at = $"items[{i++}]";
            if (el.ValueKind != JsonValueKind.Object) return new("each item must be an object", at);
            string? S(string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var id = S("id");
            if (!StatusItemText.IsValidKey(id) || !seen.Add(id!)) return new("id must be a unique key", at + ".id");
            var label = StatusItemText.OneLine(S("label"), StatusItemText.MaxLabelChars);
            var command = S("command")?.Trim();
            if (string.IsNullOrEmpty(command) || command.Length > StatusItemText.MaxCommandChars || command.Any(c => c is '\0' or '\n' or '\r'))
                return new($"command must be one line of at most {StatusItemText.MaxCommandChars} characters", at + ".command");
            int? interval = null;
            if (el.TryGetProperty("intervalSeconds", out var iv) && iv.ValueKind != JsonValueKind.Null)
            {
                if (iv.ValueKind != JsonValueKind.Number || !iv.TryGetInt32(out var n)
                    || n < StatusCommandSpec.MinIntervalSeconds || n > StatusCommandSpec.MaxIntervalSeconds)
                    return new($"intervalSeconds must be {StatusCommandSpec.MinIntervalSeconds}-{StatusCommandSpec.MaxIntervalSeconds}, or null to run on click", at + ".intervalSeconds");
                interval = n;
            }
            var timeout = StatusCommandSpec.DefaultTimeoutSeconds;
            if (el.TryGetProperty("timeoutSeconds", out var tv) && tv.ValueKind != JsonValueKind.Null)
            {
                if (tv.ValueKind != JsonValueKind.Number || !tv.TryGetInt32(out timeout) || timeout < 1 || timeout > StatusCommandSpec.MaxTimeoutSeconds)
                    return new($"timeoutSeconds must be 1-{StatusCommandSpec.MaxTimeoutSeconds}", at + ".timeoutSeconds");
            }
            specs.Add(new StatusCommandSpec(id!, label, command, interval, timeout));
        }
        return null;
    }

    public void Dispose() => Runner.Dispose();
}
