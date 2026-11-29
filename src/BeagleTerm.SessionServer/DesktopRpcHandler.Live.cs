using BeagleTerm.Terminal;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The parts of desktop.* that are not writes to this daemon's store: the live-update
/// subscription, requests only a window can act on (focus, split), and edits of desktops another
/// host owns, forwarded through the window (<see cref="DesktopForwarding"/>).
/// </summary>
internal sealed partial class DesktopRpcHandler
{
    internal const int MaxForwardParamsBytes = 64 * 1024;

    /// <summary>The edits a CLI may forward. Create needs no owner; shutdown must stop work first and is the window's own act.</summary>
    internal static readonly IReadOnlySet<string> ForwardableMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "desktop.rename", "desktop.detach", "desktop.reattach", "desktop.moveProcess", "desktop.setPlacement",
    };

    /// <summary>
    /// <c>desktop.subscribe {window?}</c> → <c>{daemonInstanceId, rev}</c>. From then on the client
    /// gets <c>desktop.changed</c>; a window also gets the window requests. Re-subscribing replaces.
    /// </summary>
    private async Task HandleSubscribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var window = request.GetParam("window") is { ValueKind: JsonValueKind.True };
        // A terminal's connection (it presented its token) is never a window. CallerIdentity.
        if (window && !client.TryDeclareWindow()) window = false;
        if (!_feed.Subscribe(client.Id, window, line => client.WriteLineAsync(line, CancellationToken.None)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Too many desktop subscribers", ct);
            return;
        }
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { daemonInstanceId = SessionServer.InstanceId, rev = _feed.Rev }, ct);
    }

    private static string? Ref(JsonRpcRequest r, string name)
    {
        var v = r.GetStringParam(name);
        if (v is null) return null;
        if (v.Length == 0 || v.Length > MaxNameChars || v.Any(char.IsControl)) throw new Invalid($"Invalid '{name}'");
        return v;
    }

    private Task NoWindowAsync(ServerClient client, JsonRpcRequest request, string? owner, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, DesktopForwarding.Reasons["no-window"],
            new { reason = "no-window", owner }, ct);

    /// <summary>
    /// <c>desktop.focus {desktop?, process?}</c>: ask the windows to show it. Writes nothing — the
    /// active tab is each window's own — and a window switches tabs only when it already has focus
    /// (otherwise it lights the tab). References are passed through unresolved: a window knows every
    /// host's desktops, this daemon knows only its own.
    /// </summary>
    private async Task HandleFocus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string? desktop, process;
        try { desktop = Ref(request, "desktop"); process = Ref(request, "process"); }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct); return; }
        if (desktop is null && process is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a desktop or a process", ct);
            return;
        }
        var delivered = _feed.NotifyWindows("desktop.focusRequested", new { desktop, process });
        if (delivered == 0) { await NoWindowAsync(client, request, _forwarding.OwnerOf(desktop, process), ct); return; }
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { delivered }, ct);
    }

    /// <summary>
    /// <c>desktop.split {process, beside?, dir?, off?, desktop?}</c>: show a process beside another.
    /// Thin on purpose — it hands the window the same split <c>beaglectl term split</c> drives
    /// (<c>window-commands.ts</c>); the pane tree belongs to the layout work, not to this RPC.
    /// </summary>
    private async Task HandleSplit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string? process, beside, desktop, dir;
        try
        {
            process = Ref(request, "process");
            beside = Ref(request, "beside");
            desktop = Ref(request, "desktop");
            dir = Text(request, "dir", 8);
        }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct); return; }
        var off = request.GetParam("off") is { ValueKind: JsonValueKind.True };
        if (dir is not (null or "right" or "down"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid 'dir'", ct);
            return;
        }
        if (!off && process is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name the process to show", ct);
            return;
        }
        var delivered = _feed.NotifyWindows("desktop.splitRequested", new { process, beside, desktop, dir, off });
        if (delivered == 0) { await NoWindowAsync(client, request, _forwarding.OwnerOf(desktop, process), ct); return; }
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { delivered }, ct);
    }

    /// <summary>
    /// <c>desktop.directory {entries:[{id, name, owner, detached, processes:[{id, daemonProcessId, name}]}]}</c>:
    /// a window tells this daemon which desktops OTHER hosts own, so a CLI here can list them and an
    /// edit that cannot be forwarded names its owner. Windows only; replaced whole; bounded.
    /// </summary>
    private async Task HandleDirectory(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!_feed.IsWindow(client.Id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only a window can publish the directory", ct);
            return;
        }
        if (request.GetParam("entries") is not { ValueKind: JsonValueKind.Array } arr)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing 'entries'", ct);
            return;
        }
        List<DesktopForwarding.DirectoryEntry> entries;
        try { entries = ParseDirectory(arr); }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct); return; }
        _forwarding.SetDirectory(entries);
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { ok = true, count = entries.Count }, ct);
    }

    internal static List<DesktopForwarding.DirectoryEntry> ParseDirectory(JsonElement arr)
    {
        if (arr.GetArrayLength() > DesktopForwarding.MaxDirectoryDesktops) throw new Invalid("Too many entries");
        var entries = new List<DesktopForwarding.DirectoryEntry>(arr.GetArrayLength());
        var processCount = 0;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) throw new Invalid("Invalid entry");
            var procs = new List<DesktopForwarding.DirectoryProcess>();
            if (e.TryGetProperty("processes", out var ps) && ps.ValueKind == JsonValueKind.Array)
            {
                processCount += ps.GetArrayLength();
                if (processCount > DesktopForwarding.MaxDirectoryProcesses) throw new Invalid("Too many processes");
                foreach (var p in ps.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) throw new Invalid("Invalid process");
                    procs.Add(new(BoundedId(p, "id"), JsonString(p, "daemonProcessId", MaxFieldChars),
                        JsonString(p, "name", MaxNameChars) ?? ""));
                }
            }
            var owner = JsonString(e, "owner", MaxNameChars);
            if (string.IsNullOrWhiteSpace(owner)) throw new Invalid("Invalid 'owner'");
            entries.Add(new(BoundedId(e, "id"), JsonString(e, "name", MaxNameChars) ?? "", owner,
                e.TryGetProperty("detached", out var det) && det.ValueKind == JsonValueKind.True, procs));
        }
        return entries;
    }

    /// <summary>
    /// <c>desktop.forward {method, params, desktop?, process?}</c>: perform an edit of a desktop this
    /// daemon does not own, through the window. <c>desktop</c> / <c>process</c> are the caller's
    /// unresolved references; the window resolves them across every host and fills in the ids. Waits
    /// for the window (30s). Answers <c>{forwarded: true, owner, result}</c>, or an error whose
    /// <c>data</c> carries <c>{reason, owner}</c>.
    /// </summary>
    private async Task HandleForward(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string? method, desktop, process;
        try
        {
            method = Text(request, "method", 64);
            desktop = Ref(request, "desktop");
            process = Ref(request, "process");
        }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct); return; }
        if (method is null || !ForwardableMethods.Contains(method))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, DesktopForwarding.Reasons["unsupported"],
                new { reason = "unsupported" }, ct);
            return;
        }
        var parameters = request.GetParam("params");
        if (parameters is { } pe && (pe.ValueKind != JsonValueKind.Object || pe.GetRawText().Length > MaxForwardParamsBytes))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid 'params'", ct);
            return;
        }
        if (desktop is null && process is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a desktop or a process", ct);
            return;
        }

        var answer = _feed.HasWindow
            ? await _forwarding.ForwardAsync(forwardId => new
            {
                forwardId, method, @params = parameters, desktop, process,
            }, DesktopForwarding.Timeout, ct)
            : null;
        if (answer is null) { await NoWindowAsync(client, request, _forwarding.OwnerOf(desktop, process), ct); return; }
        if (!answer.Ok)
        {
            var reason = answer.Reason is { } r && DesktopForwarding.Reasons.ContainsKey(r) ? r : "refused";
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, DesktopForwarding.Reasons[reason],
                new { reason, owner = answer.Owner ?? _forwarding.OwnerOf(desktop, process) }, ct);
            return;
        }
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { forwarded = true, owner = answer.Owner, result = answer.Result }, ct);
    }

    /// <summary><c>desktop.forwardResult {forwardId, ok, result?, reason?, owner?}</c>: a window answers a forward.</summary>
    private async Task HandleForwardResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var forwardId = request.GetStringParam("forwardId");
        var ok = request.GetParam("ok") is { ValueKind: JsonValueKind.True };
        var result = request.GetParam("result");
        var reason = request.GetStringParam("reason");
        var owner = request.GetStringParam("owner");
        if (string.IsNullOrEmpty(forwardId) || forwardId.Length > MaxIdChars
            || (result is { } re && re.GetRawText().Length > MaxForwardParamsBytes)
            || (owner is not null && owner.Length > MaxNameChars)
            || (reason is not null && !DesktopForwarding.Reasons.ContainsKey(reason)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid forward result", ct);
            return;
        }
        var settled = _forwarding.Complete(client.Id, forwardId,
            new DesktopForwarding.Answer(ok, result?.Clone(), reason, owner));
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }
}
