using BeagleTerm.Layout;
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

    /// <summary>The edits a CLI may forward. Create needs no owner; a shutdown is asked of the desktop's own daemon, which forwards it itself when it has to (<see cref="ShutdownThroughWindowAsync"/>).</summary>
    internal static readonly IReadOnlySet<string> ForwardableMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "desktop.rename", "desktop.detach", "desktop.reattach", "desktop.moveProcess", "desktop.setPlacement",
        "desktop.setDockColumns",
    };

    /// <summary>
    /// <c>desktop.subscribe {window?}</c> → <c>{daemonInstanceId, rev}</c>. From then on the client
    /// gets <c>desktop.changed</c>; a window also gets the window requests. Re-subscribing replaces.
    /// </summary>
    private async Task HandleSubscribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // A terminal's connection (it presented its token) is never a window. CallerIdentity.
        var window = client.TryDeclareWindow(request);
        // Window requests (window.call, forwarded edits, focus/split) go to LOCAL windows only, and a
        // connection can turn remote or into a terminal's after it subscribed, so the feed asks it each time.
        if (!_feed.Subscribe(client.Id, window, line => client.WriteLineAsync(line, CancellationToken.None),
                () => client.IsLocalWindow,
                request.GetStringParam("hostUri") is { } uri && Projects.DesktopLayoutParser.IsHost(uri) ? uri : null))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Too many desktop subscribers", ct);
            return;
        }
        if (LateRegistration.UndoIfClientGone(client, () => CleanupClient(client.Id))) return;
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

    /// <summary>Most candidates an ambiguous answer lists.</summary>
    internal const int MaxResolveCandidates = 32;

    private sealed record DesktopCandidate(string Id, string Name, string? Owner, bool Local, bool Detached);

    private sealed record ProcessCandidate(string Id, string? DaemonProcessId, string Name, string DesktopId,
        string DesktopName, string? Owner, bool Local, BeagleTerm.Layout.ProcessSnapshot? Row = null);

    /// <summary>
    /// <c>desktop.resolve {desktop?, process?}</c> → <c>{desktop?: answer, process?: answer}</c>, each
    /// <c>{match: one|none|ambiguous, id?, name?, owner?, local?, desktopId?, candidates: [...]}</c>.
    ///
    /// <para>
    /// The one place a typed reference is turned into an id (<see cref="DesktopReference"/>), over
    /// everything this daemon knows: its own desktops AND the ones windows told it other hosts own
    /// (<c>desktop.directory</c>), together — so a name on two hosts is <c>ambiguous</c> with both
    /// candidates and their owners, never "this host's first". <c>local</c> says whether the match
    /// is this daemon's (edit it here) or another host's (forward it, naming the id). An own
    /// desktop wins over a directory entry with the same id: the store is the truth, the directory
    /// a window's last report. A reference nothing matches is <c>none</c>; a window may still know
    /// a host this daemon was never told about, so callers forward it unresolved.
    /// </para>
    /// </summary>
    private async Task HandleResolve(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string? desktopRef, processRef;
        try { desktopRef = Ref(request, "desktop"); processRef = Ref(request, "process"); }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct); return; }
        if (desktopRef is null && processRef is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name a desktop or a process", ct);
            return;
        }
        if (request.IsNotification) return;

        var own = _layout.ListDesktops().Desktops;
        var ownIds = own.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var elsewhere = _forwarding.Directory.Where(e => !ownIds.Contains(e.Id)).ToList();
        var reply = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (desktopRef is not null)
        {
            var desktops = own.Select(d => new DesktopCandidate(d.Id, d.Name, null, true, d.DetachedAt is not null))
                .Concat(elsewhere.Select(e => new DesktopCandidate(e.Id, e.Name, e.Owner, false, e.Detached)))
                .ToList();
            var (m, hits) = DesktopReference.Resolve(desktops, desktopRef, d => d.Id, d => d.Name);
            var answer = new Dictionary<string, object?>(StringComparer.Ordinal) { ["match"] = DesktopReference.Word(m) };
            if (m == DesktopReferenceMatch.One)
            {
                answer["id"] = hits[0].Id; answer["name"] = hits[0].Name;
                answer["owner"] = hits[0].Owner; answer["local"] = hits[0].Local;
            }
            answer["candidates"] = m == DesktopReferenceMatch.Many
                ? hits.Take(MaxResolveCandidates).Select(d => (object)new { id = d.Id, name = d.Name, owner = d.Owner, local = d.Local, detached = d.Detached }).ToList()
                : new List<object>();
            reply["desktop"] = answer;
        }

        if (processRef is not null)
        {
            var (m, hits) = ResolveProcess(processRef);
            var answer = new Dictionary<string, object?>(StringComparer.Ordinal) { ["match"] = DesktopReference.Word(m) };
            if (m == DesktopReferenceMatch.One)
            {
                answer["id"] = hits[0].Id; answer["name"] = hits[0].Name; answer["desktopId"] = hits[0].DesktopId;
                answer["owner"] = hits[0].Owner; answer["local"] = hits[0].Local;
            }
            answer["candidates"] = m == DesktopReferenceMatch.Many
                ? hits.Take(MaxResolveCandidates).Select(p => (object)new
                {
                    id = p.Id, name = p.Name, desktopId = p.DesktopId, desktopName = p.DesktopName, owner = p.Owner, local = p.Local,
                }).ToList()
                : new List<object>();
            reply["process"] = answer;
        }

        await client.WriteResponseAsync(request.Id, reply, ct);
    }

    /// <summary>The processes a reference names, over this daemon's desktops and the ones windows told it other hosts own.</summary>
    private (DesktopReferenceMatch Match, IReadOnlyList<ProcessCandidate> Hits) ResolveProcess(string reference)
    {
        var own = _layout.ListDesktops().Desktops;
        var ownIds = own.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var processes = own.SelectMany(d => d.Processes.Select(p =>
                new ProcessCandidate(p.Id, p.DaemonProcessId, p.Name, d.Id, d.Name, null, true, p)))
            .Concat(_forwarding.Directory.Where(e => !ownIds.Contains(e.Id)).SelectMany(e => e.Processes.Select(p =>
                new ProcessCandidate(p.Id, p.DaemonProcessId, p.Name, e.Id, e.Name, e.Owner, false))))
            .ToList();
        return DesktopReference.Resolve(processes, reference, p => p.Id, p => p.Name, p => p.DaemonProcessId);
    }

    /// <summary>The host a tile's terminal runs on when it is not this one: a desktop here can show another host's.</summary>
    /// <remarks>A row names the address the window reached the host by, so on a host reached over ssh its own rows name one too.</remarks>
    private string? OtherHostOf(BeagleTerm.Layout.ProcessSnapshot row) =>
        row.SourceKind == "local" || (row.SourceKind is null && string.IsNullOrEmpty(row.SourceUri)) || WorkStop?.ProvesOwn(row) == true
            ? null : row.SourceUri ?? row.SourceKind;

    /// <summary>
    /// The terminal a post names (<see cref="TerminalReference"/>): one that runs here by its pane or process id
    /// (<paramref name="live"/>), or by the name every list shows (<paramref name="called"/>, also one on no desktop), else
    /// what <c>desktop.resolve</c> finds for it. One of this host's that has ended is none.
    /// </summary>
    internal TerminalReference.Answer LocateTerminal(string who, Func<string, Posts.PostTerminal?> live, Func<string, IEnumerable<Posts.PostTerminal>> called)
    {
        if (live(who) is { } here) return new(here);
        if (who[0] == '%') return TerminalReference.Answer.Unknown(who);
        var found = new Dictionary<string, Posts.PostTerminal>(StringComparer.Ordinal);
        foreach (var t in called(who)) found.TryAdd(t.ProcessId, t);
        var byName = found.Count > 0;
        // One terminal can be drawn on two desktops, also on another host's: that is still one.
        foreach (var h in ResolveProcess(who).Hits)
        {
            if (h.DaemonProcessId is not { Length: > 0 } id || found.ContainsKey(id)) continue;
            // Beside a terminal of exactly this name, only another of exactly this name makes it a guess.
            if (byName && !string.Equals(h.Name, who, StringComparison.OrdinalIgnoreCase)) continue;
            if (live(id) is { } running) found[id] = running;
            else if ((h.Row is { } row ? OtherHostOf(row) : h.Owner ?? "") is { } host) found[id] = new(id, h.Name, Host: host);
        }
        return found.Count switch
        {
            0 => TerminalReference.Answer.Unknown(who),
            1 => new(found.Values.First()),
            _ => TerminalReference.Answer.Ambiguous(who),
        };
    }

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
    /// Thin on purpose — it hands the window the same split <c>bctl term split</c> drives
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
        if (!_feed.IsLocalWindow(client.Id))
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
        _forwarding.SetDirectory(client.Id, entries);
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

    /// <summary>
    /// The rest of a <c>desktop.shutdown</c> whose desktop records work on hosts this daemon does not reach:
    /// handed to one window (<c>desktop.forwardRequested {method: "desktop.shutdown", desktop: id}</c>), whose
    /// backend stops it there and then asks this daemon for the same shutdown, naming what it ended. The
    /// caller is a CLI or an agent: it gets the result, or each record that is still running and the host
    /// that could not be reached. It is never offered to forget one; that is the user's to say, in the window.
    /// </summary>
    private async Task ShutdownThroughWindowAsync(ServerClient client, JsonRpcRequest request, string id,
        DesktopStopVerdict here, CancellationToken ct)
    {
        var answer = await _forwarding.ForwardAsync(forwardId => new
        {
            forwardId, method = "desktop.shutdown", desktop = id,
        }, DesktopForwarding.ShutdownTimeout, ct);
        if (answer is { Ok: true })
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new
                {
                    ok = true, forwarded = true, stopped = here.Stopped,
                    stoppedElsewhere = here.Failures.Select(f => f.Id), keptForOtherDesktops = here.KeptForOtherDesktops,
                }, ct);
            return;
        }
        var said = answer?.Reason is { } r && DesktopForwarding.Reasons.TryGetValue(r, out var text) ? text
            : answer is null ? null : DesktopForwarding.Reasons["refused"];
        var failures = WindowFailures(answer?.Result, here.Failures);
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            said is null ? ShutdownIncompleteMessage : $"{ShutdownIncompleteMessage}: {said}",
            new
            {
                reason = "work-running", kept = true,
                failures = failures.Select(f => new { id = f.Id, kind = f.Kind, reason = f.Reason }),
                stopped = here.Stopped, keptForOtherDesktops = here.KeptForOtherDesktops,
            }, ct);
    }

    /// <summary>
    /// The window's <c>{failures: [{id, host: {label}, unreachable}]}</c> in this daemon's own words; what it did
    /// not report keeps the reason it had here. Only ids already known to have failed are taken from it.
    /// </summary>
    private static List<DesktopStopFailure> WindowFailures(JsonElement? result, IReadOnlyList<DesktopStopFailure> here)
    {
        if (result is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("failures", out var arr)
            || arr.ValueKind != JsonValueKind.Array) return [.. here];
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in arr.EnumerateArray().Take(MaxProcessesPerDesktop + MaxAttachmentsPerDesktop))
        {
            if (f.ValueKind != JsonValueKind.Object || JsonString(f, "id", MaxIdChars) is not { } id) continue;
            var label = f.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.Object
                && h.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String
                && l.GetString() is { Length: > 0 and <= MaxNameChars } name && !name.Any(char.IsControl) ? name : "Its host";
            var down = f.TryGetProperty("unreachable", out var u) && u.ValueKind == JsonValueKind.True;
            reasons[id] = down ? $"{label} can't be reached; the window can forget it" : "It could not be stopped on its host";
        }
        var left = here.Where(f => reasons.ContainsKey(f.Id)).Select(f => f with { Reason = reasons[f.Id] }).ToList();
        return left.Count > 0 ? left : [.. here];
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
            new WindowRequests.Answer(ok, result?.Clone(), reason, owner));
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }
}
