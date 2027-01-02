using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>backlog:*</c> requests to the daemon of the host a session manager runs on
/// (docs/design/backlog/DESIGN.md §6). A thin forwarder: the queue, its order, pause and admission live on each host's
/// daemon (<c>BacklogRpcHandler</c>). The daemon's <c>backlog.changed</c> / <c>backlog.removed</c> / <c>backlog.state</c>
/// broadcasts reach the frontend through <see cref="SmHandler"/>'s router as <c>backlog:changed</c> / … .
///
/// Each request is bounded here before it crosses (the daemon checks it again): ids, keys, a prompt, a priority.
/// </summary>
internal sealed class BacklogMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 64;
    private const int MaxFiles = 32;
    private const int MaxKeyChars = 4200;
    private const int MaxPathChars = 4096;
    private const int MaxPromptChars = 16000;
    private const int MaxTitleChars = 120;
    private const int MaxDesktopChars = 256;
    private const int MaxProjectNameChars = 256;
    private const int MaxProofChars = 200;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public BacklogMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    /// <summary>How this backend declares itself a window to a session server.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("backlog:list", p => RelayAsync("backlog:list", "backlog.list", p, ListArgs));
        register("backlog:add", p => RelayAsync("backlog:add", "backlog.add", p, AddArgs));
        register("backlog:remove", p => RelayAsync("backlog:remove", "backlog.remove", p, IdArgs));
        register("backlog:retry", p => RelayAsync("backlog:retry", "backlog.retry", p, IdArgs));
        register("backlog:reopen", p => RelayAsync("backlog:reopen", "backlog.reopen", p, q => IdArgs(q) is { } args ? Window.Into(args) : null));
        register("backlog:reorder", p => RelayAsync("backlog:reorder", "backlog.reorder", p, ReorderArgs));
        register("backlog:update", p => RelayAsync("backlog:update", "backlog.update", p, UpdateArgs));
        register("backlog:pause", p => RelayAsync("backlog:pause", "backlog.pause", p, PauseArgs));
        register("backlog:resume", p => RelayAsync("backlog:resume", "backlog.resume", p, PauseArgs));
        register("backlog:limit", p => RelayAsync("backlog:limit", "backlog.limit", p,
            args => args.TryGetProperty("most", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var most) ? new() { ["most"] = most } : null));
        register("backlog:clear", p => RelayAsync("backlog:clear", "backlog.clear", p, PauseArgs));
        register("backlog:planNow", p => RelayAsync("backlog:planNow", "backlog.planNow", p, IdArgs));
        register("backlog:start", p => RelayAsync("backlog:start", "backlog.start", p, q => StartArgs(q) is { } args ? Window.Into(args) : null));
        register("backlog:hold", p => RelayAsync("backlog:hold", "backlog.hold", p, q => FlagArgs(q, "held")));
        register("backlog:finish", p => RelayAsync("backlog:finish", "backlog.finish", p, q => FlagArgs(q, "landed")));
        register("backlog:planSettings", p => RelayAsync("backlog:planSettings", "backlog.planSettings", p, PlanSettingsArgs));
        register("backlog:choseHost", p => RelayAsync("backlog:choseHost", "backlog.choseHost", p,
            args => Str(args, "host", 512) is { } host ? new() { ["host"] = host } : null));
        register("backlog:listSources", p => RelayAsync("backlog:listSources", "backlog.sources", p, _ => new()));
        register("backlog:addSource", p => RelayAsync("backlog:addSource", "backlog.addSource", p, AddSourceArgs));
        register("backlog:updateSource", p => RelayAsync("backlog:updateSource", "backlog.updateSource", p, UpdateSourceArgs));
        register("backlog:removeSource", p => RelayAsync("backlog:removeSource", "backlog.removeSource", p, q => IdArgs(q) is { } args ? Window.Into(args) : null));
        register("backlog:branches", p => RelayAsync("backlog:branches", "backlog.branches", p, ProjectArgs));
        register("backlog:mergeBranch", p => RelayAsync("backlog:mergeBranch", "backlog.mergeBranch", p, BranchArgs));
        register("backlog:settleBranches", p => RelayAsync("backlog:settleBranches", "backlog.settleBranches", p, ProjectArgs));
        register("backlog:dropBranch", p => RelayAsync("backlog:dropBranch", "backlog.dropBranch", p, DropArgs));
    }

    private const int MaxSettings = 16;
    private const int MaxSettingChars = 512;

    private const int MaxModelChars = 64, MaxTagChars = 64, MaxRules = 20;

    /// <summary><c>{project, kind, settings: {name: string}, …}</c> (<see cref="StartInto"/>), bounded; the daemon and the adapter judge the rest.</summary>
    private Dictionary<string, object?>? AddSourceArgs(JsonElement p)
    {
        if (Str(p, "project", MaxKeyChars) is not { } project || Str(p, "kind", 32) is not { } kind) return null;
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p.TryGetProperty("settings", out var el) && el.ValueKind != JsonValueKind.Null)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var prop in el.EnumerateObject())
            {
                if (settings.Count >= MaxSettings || prop.Name.Length is 0 or > 32 || prop.Value.ValueKind != JsonValueKind.String) return null;
                var v = prop.Value.GetString() ?? "";
                if (v.Length > MaxSettingChars || v.Contains('\0')) return null;
                settings[prop.Name] = v;
            }
        }
        return StartInto(p, new() { ["project"] = project, ["kind"] = kind, ["settings"] = settings });
    }

    private Dictionary<string, object?>? UpdateSourceArgs(JsonElement p) => IdArgs(p) is { } args ? StartInto(p, args) : null;

    /// <summary>
    /// What a source's items start: <c>{agent?, model?, effort?, rules?: [{tag, agent, model?, effort?}], skipPermissions?}</c>. Null
    /// is the default, and is passed on as one: it is not the same as absent when a source is changed.
    /// </summary>
    private Dictionary<string, object?>? StartInto(JsonElement p, Dictionary<string, object?> args)
    {
        foreach (var (name, max) in new[] { ("agent", 16), ("model", MaxModelChars), ("effort", 16) })
        {
            if (Bad(p, name, max)) return null;
            if (p.TryGetProperty(name, out _)) args[name] = Str(p, name, max);
        }
        if (p.TryGetProperty("rules", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxRules) return null;
            var rules = new List<Dictionary<string, object?>>();
            foreach (var e in list.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || Str(e, "tag", MaxTagChars) is not { } tag || Str(e, "agent", 16) is not { } agent
                    || Bad(e, "model", MaxModelChars) || Bad(e, "effort", 16)) return null;
                rules.Add(new() { ["tag"] = tag, ["agent"] = agent, ["model"] = Str(e, "model", MaxModelChars), ["effort"] = Str(e, "effort", 16) });
            }
            args["rules"] = rules;
        }
        if (!p.TryGetProperty("skipPermissions", out var skip) || skip.ValueKind == JsonValueKind.Null) return args;
        if (skip.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        args["skipPermissions"] = skip.GetBoolean();
        return Window.Into(args); // only the user's window may turn it on
    }

    private static string? Str(JsonElement p, string name, int max) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;

    /// <summary>A property that is absent is fine; one that is present must pass.</summary>
    private static bool Bad(JsonElement p, string name, int max) =>
        p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null && Str(p, name, max) is null;

    private Dictionary<string, object?>? ListArgs(JsonElement p)
    {
        if (Bad(p, "project", MaxKeyChars)) return null;
        var args = Window.Into(new Dictionary<string, object?> { ["subscribe"] = true });
        if (Str(p, "project", MaxKeyChars) is { } project) args["project"] = project;
        return args;
    }

    private static Dictionary<string, object?>? IdArgs(JsonElement p) =>
        Str(p, "id", MaxIdChars) is { } id ? new() { ["id"] = id } : null;

    /// <summary>With the revision of the plan the user saw.</summary>
    private static Dictionary<string, object?>? StartArgs(JsonElement p)
    {
        if (IdArgs(p) is not { } args || !p.TryGetProperty("revision", out var r) || r.ValueKind != JsonValueKind.Number || !r.TryGetInt32(out var revision)) return null;
        args["revision"] = revision;
        return args;
    }

    private static Dictionary<string, object?>? FlagArgs(JsonElement p, string flag)
    {
        if (IdArgs(p) is not { } args || !p.TryGetProperty(flag, out var l) || l.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        args[flag] = l.GetBoolean();
        return args;
    }

    private static Dictionary<string, object?>? PlanSettingsArgs(JsonElement p)
    {
        if (PauseArgs(p) is not { } args) return null;
        if (p.TryGetProperty("onItsOwn", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False) args["onItsOwn"] = on.GetBoolean();
        if (!p.TryGetProperty("shared", out var told) || told.ValueKind == JsonValueKind.Null) return args;
        if (Pairs(p, "shared", "path", "merge", MaxSharedFiles, MaxMergeChars) is not { } shared) return null;
        args["shared"] = shared;
        return args;
    }

    private const int MaxSharedFiles = 100, MaxMergeChars = 500;

    /// <summary>A list of objects with two texts each; null when it is anything else, or too much.</summary>
    private static List<Dictionary<string, object?>>? Pairs(JsonElement p, string name, string first, string second, int most, int longest)
    {
        if (!p.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > most) return null;
        var pairs = new List<Dictionary<string, object?>>();
        foreach (var e in list.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Str(e, first, longest) is not { } a || Str(e, second, longest) is not { } b) return null;
            pairs.Add(new() { [first] = a, [second] = b });
        }
        return pairs;
    }

    private static Dictionary<string, object?>? PauseArgs(JsonElement p)
    {
        if (Bad(p, "project", MaxKeyChars)) return null;
        return Str(p, "project", MaxKeyChars) is { } project ? new() { ["project"] = project } : new();
    }

    private const int MaxBranchChars = 512, MaxTipChars = 64, MaxReasonChars = 500;

    private static Dictionary<string, object?>? ProjectArgs(JsonElement p) =>
        Str(p, "project", MaxKeyChars) is { } project ? new() { ["project"] = project } : null;

    private static Dictionary<string, object?>? BranchArgs(JsonElement p)
    {
        if (ProjectArgs(p) is not { } args || Str(p, "branch", MaxBranchChars) is not { } branch) return null;
        args["branch"] = branch;
        return args;
    }

    /// <summary>With the commit the user saw, and why it is not wanted. As the window's: the record says that the user dropped it.</summary>
    private Dictionary<string, object?>? DropArgs(JsonElement p)
    {
        if (BranchArgs(p) is not { } args || Str(p, "tip", MaxTipChars) is not { } tip || Str(p, "reason", MaxReasonChars) is not { } reason) return null;
        args["tip"] = tip;
        args["reason"] = reason;
        return Window.Into(args);
    }

    private static Dictionary<string, object?>? ReorderArgs(JsonElement p)
    {
        if (Str(p, "id", MaxIdChars) is not { } id) return null;
        var args = new Dictionary<string, object?> { ["id"] = id };
        if (Str(p, "beforeId", MaxIdChars) is { } before) args["beforeId"] = before;
        else if (Str(p, "position", 8) is "top" or "bottom") args["position"] = Str(p, "position", 8);
        else return null;
        // Into another band, at its top or bottom. One put before another takes that one's, and the host refuses both.
        if (Bad(p, "priority", 16)) return null;
        if (Str(p, "priority", 16) is { } priority) args["priority"] = priority;
        return args;
    }

    private static Dictionary<string, object?>? UpdateArgs(JsonElement p)
    {
        if (Str(p, "id", MaxIdChars) is not { } id) return null;
        if (Bad(p, "priority", 16) || Bad(p, "title", MaxTitleChars) || Bad(p, "prompt", MaxPromptChars)
            || Bad(p, "agent", 16) || Bad(p, "model", MaxModelChars) || Bad(p, "effort", 16)) return null;
        var args = new Dictionary<string, object?> { ["id"] = id };
        // Null is passed on: it takes the agent, the model or the effort away, and is not the same as absent.
        foreach (var (name, max) in new[] { ("agent", 16), ("model", MaxModelChars), ("effort", 16) })
            if (p.TryGetProperty(name, out _)) args[name] = Str(p, name, max);
        if (Str(p, "priority", 16) is { } priority) args["priority"] = priority;
        if (Str(p, "title", MaxTitleChars) is { } title) args["title"] = title;
        if (Str(p, "prompt", MaxPromptChars) is { } prompt) args["prompt"] = prompt;
        return args;
    }

    private static Dictionary<string, object?>? AddArgs(JsonElement p)
    {
        // A prompt is optional (the agent then opens at its own prompt); one that is present must pass.
        if (Bad(p, "prompt", MaxPromptChars)) return null;
        // A window asks for that with backlog:settleBranches; without the flag it would be an item like any other.
        if (p.TryGetProperty("settlesBranches", out _)) return null;
        var prompt = Str(p, "prompt", MaxPromptChars) ?? "";
        if (Bad(p, "project", MaxKeyChars) || Bad(p, "cwd", MaxPathChars) || Bad(p, "agent", 16) || Bad(p, "priority", 16)
            || Bad(p, "model", MaxModelChars) || Bad(p, "effort", 16)
            || Bad(p, "title", MaxTitleChars) || Bad(p, "desktop", MaxDesktopChars) || Bad(p, "projectName", MaxProjectNameChars) || Bad(p, "proof", MaxProofChars)) return null;
        var args = new Dictionary<string, object?> { ["prompt"] = prompt, ["source"] = new Dictionary<string, object?> { ["kind"] = "window" } };
        foreach (var (name, max) in new[] { ("project", MaxKeyChars), ("cwd", MaxPathChars), ("agent", 16), ("model", MaxModelChars), ("effort", 16), ("priority", 16),
                     ("title", MaxTitleChars), ("desktop", MaxDesktopChars), ("projectName", MaxProjectNameChars), ("proof", MaxProofChars) })
            if (Str(p, name, max) is { } v) args[name] = v;
        foreach (var name in new[] { "unassignedHost", "planNow", "notifyOnPlan" })
        {
            if (!p.TryGetProperty(name, out var flag) || flag.ValueKind == JsonValueKind.Null) continue;
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            args[name] = flag.GetBoolean();
        }
        if (p.TryGetProperty("estimate", out var e) && e.ValueKind == JsonValueKind.Object && e.GetRawText().Length <= 256)
            args["estimate"] = e.Clone();
        if (p.TryGetProperty("files", out var files) && files.ValueKind != JsonValueKind.Null)
        {
            if (UploadIds(files) is not { } uploads) return null;
            args["files"] = uploads;
        }
        return args;
    }

    /// <summary>The uploads attached to a new item, by id alone; null when it is no list of them. The host knows whether it has them.</summary>
    private static object[]? UploadIds(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > MaxFiles) return null;
        var ids = files.EnumerateArray().Select(f => Str(f, "uploadId", MaxIdChars)).ToList();
        return ids.Contains(null) ? null : [.. ids.Select(id => new { uploadId = id })];
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload,
        Func<JsonElement, Dictionary<string, object?>?> argsOf)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (argsOf(payload) is not { } args)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == JsonRpcProtocol.MethodNotFound)
            {
                scope.Error("This host does not keep a backlog yet", "unsupported");
                return;
            }
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", ReasonOf(refusal));
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        var payloadOut = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        foreach (var prop in result.EnumerateObject())
            if (prop.Name != "sessionManagerId") payloadOut[prop.Name] = prop.Value.Clone();
        scope.Result(payloadOut);
    }

    private static string? ReasonOf(JsonRpcError refusal)
        => refusal.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
            && r.GetString() is { Length: > 0 and <= 32 } reason ? reason : null;
}
