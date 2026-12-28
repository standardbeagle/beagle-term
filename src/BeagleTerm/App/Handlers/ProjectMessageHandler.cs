using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>project:*</c> requests to the daemon of the host a session manager runs
/// on (docs/design/left-rail/SPEC.md §6.4). A thin forwarder: the registry, its key rule, its bounds
/// and the repository reads live on each host's daemon. The daemon's <c>project.changed</c> /
/// <c>project.removed</c> broadcasts reach the frontend through <see cref="SmHandler"/>'s router.
///
/// <list type="bullet">
/// <item><c>project:list</c> → <c>project.list {subscribe, window}</c>: the host's projects now, then every change.</item>
/// <item><c>project:identify</c> → <c>project.identify {paths}</c>: the repository each path is in.</item>
/// <item><c>project:pin</c> → <c>project.pin {key | path, pinned}</c>; <c>project:forget</c> → <c>project.forget {key}</c>.</item>
/// <item><c>notice:list</c> → <c>notice.list {subscribe, window}</c>: the host's notices (§6.5), then every change.</item>
/// <item><c>notice:get</c>, <c>notice:read</c>, <c>notice:dismiss</c>, <c>notice:action</c> → the same <c>notice.*</c>:
/// the user's acts, which the daemon accepts from a window only.</item>
/// <item><c>notice:answer</c> → <c>notice.answer {id, choices?, text?}</c>: the user's answer to a notice's question,
/// or reply to a notice that asks without one. The daemon checks it against the notice and routes it to the poster.</item>
/// </list>
/// Every reply carries the request's ids; a daemon refusal passes on its allowlisted message and reason only.
/// </summary>
internal sealed class ProjectMessageHandler : IMessageHandler
{
    private const int MaxPaths = 64;
    private const int MaxPathChars = 4096;
    private const int MaxKeyChars = 4200;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public ProjectMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _pipeline.NamesUnreachable = true;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("project:list", p => RelayAsync("project:list", "project.list", p,
            _ => Window.Into(new Dictionary<string, object?> { ["subscribe"] = true })));
        register("project:identify", p => RelayAsync("project:identify", "project.identify", p, IdentifyArgs));
        register("project:pin", p => RelayAsync("project:pin", "project.pin", p, PinArgs));
        register("project:forget", p => RelayAsync("project:forget", "project.forget", p, ForgetArgs));
        register("notice:list", p => RelayAsync("notice:list", "notice.list", p,
            _ => Window.Into(new Dictionary<string, object?> { ["subscribe"] = true })));
        register("notice:get", p => RelayAsync("notice:get", "notice.get", p,
            q => Str(q, "id", MaxIdChars) is { } id ? new() { ["id"] = id, ["pages"] = true } : null));
        register("notice:read", p => RelayAsync("notice:read", "notice.read", p, ReadArgs));
        register("notice:dismiss", p => RelayAsync("notice:dismiss", "notice.dismiss", p, NoticeSetArgs));
        register("notice:action", p => RelayAsync("notice:action", "notice.action", p,
            ActionArgs));
        register("notice:answer", p => RelayAsync("notice:answer", "notice.answer", p, AnswerArgs));
        // post:* — every post (notices and questions alike); post:list subscribes this window to post:changed /
        // post:removed. A daemon without posts answers method-not-found, relayed as `unsupported`: the page then
        // falls back to notice:list (stores/posts.svelte.ts).
        register("post:list", p => RelayAsync("post:list", "post.list", p,
            _ => Window.Into(new Dictionary<string, object?> { ["subscribe"] = true })));
        // pages: the page itself is fetched in parts (page:read); a daemon from before that sends it whole.
        register("post:get", p => RelayAsync("post:get", "post.get", p,
            q => Str(q, "id", MaxIdChars) is { } id ? new() { ["id"] = id, ["pages"] = true } : null));
        register("post:read", p => RelayAsync("post:read", "post.read", p, ReadArgs));
        // Until when: the page works out the moment in the user's own time zone; none takes it back. The daemon judges it.
        register("post:snooze", p => RelayAsync("post:snooze", "post.snooze", p, q =>
        {
            if (NoticeSetArgs(q) is not { } args) return null;
            if (!q.TryGetProperty("until", out var given) || given.ValueKind == JsonValueKind.Null) return args;
            // Anything else that is no time would read as "back now".
            if (Str(q, "until", 40) is not { } until) return null;
            args["until"] = until;
            return args;
        }));
        // done: the user says that what they had to do elsewhere is done.
        register("post:dismiss", p => RelayAsync("post:dismiss", "post.dismiss", p, q =>
        {
            var args = SetArgs(q, "closed");
            if (args is null || !q.TryGetProperty("done", out var d) || d.ValueKind != JsonValueKind.True) return args;
            args["done"] = true;
            if (Str(q, "postedAt", 40) is { } postedAt) args["postedAt"] = postedAt;
            return args;
        }));
        register("post:action", p => RelayAsync("post:action", "post.action", p,
            ActionArgs));
        register("post:answer", p => RelayAsync("post:answer", "post.answer", p, AnswerArgs));
        // Both sides of a Program Edit diff offer, read by the daemon when the user opens it.
        register("post:roundDiff", p => RelayAsync("post:roundDiff", "post.roundDiff", p,
            q => Str(q, "id", MaxIdChars) is { } id ? new() { ["id"] = id } : null));
    }

    private const int MaxChoices = 8;
    private const int MaxAnswerChars = 4000;
    private const int MaxValuesChars = 16 * 1024;

    /// <summary>A press on a post's button, with the version of the post it was pressed on (its updatedAt), as for an answer.</summary>
    private static Dictionary<string, object?>? ActionArgs(JsonElement p)
    {
        if (Str(p, "id", MaxIdChars) is not { } id || Str(p, "actionId", MaxIdChars) is not { } action) return null;
        var args = new Dictionary<string, object?> { ["id"] = id, ["actionId"] = action };
        if (Str(p, "seen", 40) is { } seen) args["seen"] = seen;
        return args;
    }

    /// <summary>The answer as the user gave it; the daemon decides whether it fits the notice.</summary>
    private static Dictionary<string, object?>? AnswerArgs(JsonElement p)
    {
        if (Str(p, "id", MaxIdChars) is not { } id) return null;
        var args = new Dictionary<string, object?> { ["id"] = id };
        if (p.TryGetProperty("choices", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var choices = new List<string>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= MaxIdChars } c) return null;
                choices.Add(c);
            }
            if (choices.Count > MaxChoices) return null;
            args["choices"] = choices;
        }
        if (Str(p, "actionId", MaxIdChars) is { } actionId) args["actionId"] = actionId;
        // The version of the post the user answered (its updatedAt): the daemon refuses an answer to a question that
        // was re-posted since as `superseded`, rather than answering a question the user never read.
        if (Str(p, "seen", 40) is { } seen) args["seen"] = seen;
        // The answer's own id: given once, also when this reply is lost and the answer comes again by the courier.
        if (Str(p, "answerId", 64) is { } answerId) args["answerId"] = answerId;
        if (p.TryGetProperty("values", out var values) && values.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            if (values.GetRawText().Length > MaxValuesChars) return null;
            args["values"] = values.Clone();
        }
        if (p.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            if (files.GetRawText().Length > MaxValuesChars) return null;
            args["files"] = files.Clone();   // upload ids: the daemon that has them makes them files
        }
        if (p.TryGetProperty("partial", out var partial) && partial.ValueKind == JsonValueKind.True) args["partial"] = true;
        // A Program Question round's answers ({questionId: {choices, text}}) and an edit round's outcome: bounded here,
        // judged by the daemon (ProgramQuestionService), which validates them against the round whole.
        if (p.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Object)
        {
            if (answers.GetRawText().Length > MaxValuesChars) return null;
            args["answers"] = answers.Clone();
        }
        if (p.TryGetProperty("edit", out var edit) && edit.ValueKind == JsonValueKind.Object)
        {
            if (Str(edit, "outcome", 16) is not { } outcome) return null;
            args["edit"] = new Dictionary<string, object?> { ["outcome"] = outcome };
        }
        if (p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
        {
            var text = t.GetString()!;
            if (text.Length > MaxAnswerChars || text.Contains('\0')) return null;
            args["text"] = text;
        }
        return args;
    }

    private const int MaxIdChars = 64;
    private const int MaxNoticeIds = 500;

    /// <summary>Which posts were read, and whether the user took them off their lists (<c>clear</c>) or only opened them.</summary>
    internal static Dictionary<string, object?>? ReadArgs(JsonElement p) => SetArgs(p, "clear");

    /// <summary>
    /// The set, with <paramref name="flag"/> when it was given, and <c>versions</c>: which version of each post the user acted on
    /// (its postedAt, by id). The daemon leaves one that was posted again since.
    /// </summary>
    private static Dictionary<string, object?>? SetArgs(JsonElement p, string flag)
    {
        var args = NoticeSetArgs(p);
        if (args is not null && p.TryGetProperty(flag, out var c) && c.ValueKind == JsonValueKind.True) args[flag] = true;
        if (args is null || !p.TryGetProperty("versions", out var given) || given.ValueKind == JsonValueKind.Null) return args;
        // Dropped, it would clear whatever stands there now.
        if (given.ValueKind != JsonValueKind.Object) return null;
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var v in given.EnumerateObject())
        {
            if (v.Name.Length is 0 or > MaxIdChars || versions.Count == MaxNoticeIds || Str(given, v.Name, 40) is not { } at) return null;
            versions[v.Name] = at;
        }
        args["versions"] = versions;
        return args;
    }

    /// <summary>Notices by id, or every one in a project (its daemon key).</summary>
    private static Dictionary<string, object?>? NoticeSetArgs(JsonElement p)
    {
        if (p.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var ids = new List<string>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= MaxIdChars } s) return null;
                ids.Add(s);
            }
            return ids.Count is 0 or > MaxNoticeIds ? null : new() { ["ids"] = ids };
        }
        return Str(p, "project", MaxKeyChars) is { } project ? new() { ["project"] = project } : null;
    }

    private static string? Str(JsonElement p, string name, int max) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;

    private static Dictionary<string, object?>? IdentifyArgs(JsonElement p)
    {
        if (!p.TryGetProperty("paths", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var paths = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= MaxPathChars } s || s.Contains('\0'))
                return null;
            paths.Add(s);
        }
        return paths.Count is 0 or > MaxPaths ? null : new() { ["paths"] = paths };
    }

    private static Dictionary<string, object?>? PinArgs(JsonElement p)
    {
        var key = Str(p, "key", MaxKeyChars);
        var path = Str(p, "path", MaxPathChars);
        if (key is null && path is null) return null;
        var pinned = !(p.TryGetProperty("pinned", out var v) && v.ValueKind == JsonValueKind.False);
        var args = new Dictionary<string, object?> { ["pinned"] = pinned };
        if (key is not null) args["key"] = key;
        else args["path"] = path;
        return args;
    }

    private static Dictionary<string, object?>? ForgetArgs(JsonElement p) =>
        Str(p, "key", MaxKeyChars) is { } key ? new() { ["key"] = key } : null;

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
        // A path is the session's host's; a key, and the list itself, are the daemon's own records.
        var reply = args.ContainsKey("path") || args.ContainsKey("paths")
            ? await _pipeline.SendHostWorkAsync(sessionManagerId, rpcMethod, args, scope)
            : await _pipeline.SendAsync(sessionManagerId, rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == JsonRpcProtocol.MethodNotFound)
            {
                scope.Error(rpcMethod.StartsWith("notice.", StringComparison.Ordinal)
                    || rpcMethod.StartsWith("post.", StringComparison.Ordinal)
                    ? "This host does not keep notices yet" : "This host does not keep projects yet", "unsupported");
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
