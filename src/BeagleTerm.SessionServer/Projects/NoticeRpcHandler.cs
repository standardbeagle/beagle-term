using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// <c>notice.*</c> — each project's notice queue (<see cref="NoticeStore"/>): what an agent wants the
/// user to read that must not scroll away in its output.
///
/// <list type="bullet">
/// <item><c>notice.post</c> — a terminal's (its token proves who; the notice records the terminal's
/// name and the agent in it). The project is <c>project</c> (a key, a name, or a path), else the
/// caller's <c>cwd</c>, else its terminal's launch directory — resolved and recorded in the registry
/// here. <c>key</c> replaces the project's notice with that key in place.</item>
/// <item><c>notice.list</c> / <c>notice.get</c> — anyone; a window subscribes with <c>{subscribe, window}</c>
/// and hears <c>notice.changed {notice}</c> / <c>notice.removed {ids, reason}</c>.</item>
/// <item><c>notice.read</c>, <c>notice.dismiss</c>, <c>notice.action</c> — the user's, so a window's only.</item>
/// <item><c>notice.withdraw</c>, <c>notice.waitAction</c> — the poster's, on its own notices only.</item>
/// </list>
/// </summary>
internal sealed partial class NoticeRpcHandler : RpcHandlerBase
{
    internal const int MaxTitleChars = 200;
    internal const int MaxSummaryChars = 200;
    internal const int MaxBodyBytes = 64 * 1024;
    internal const int MaxHtmlBytes = 1024 * 1024;
    internal const int MaxKeyChars = 128;
    internal const int MaxCategoryChars = 64;
    internal const int MaxActions = 8;
    internal const int MaxActionIdChars = 64;
    internal const int MaxLabelChars = 80;
    internal const int MaxEffectChars = 4096;
    internal const int MaxIds = 500;
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    internal static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "update", "answer", "action" };
    internal static readonly HashSet<string> Severities = new(StringComparer.Ordinal) { "info", "warning", "error" };

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*(\\.[a-z0-9][a-z0-9_.-]*)?$")]
    private static partial Regex CategoryPattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]+$")]
    private static partial Regex ActionIdPattern();

    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();
    private readonly ConcurrentDictionary<string, List<TaskCompletionSource<NoticePressed>>> _waiters = new();
    private readonly ProjectRpcHandler _projects;

    internal NoticeStore Store { get; }

    /// <summary>
    /// The user pressed an action on a notice (after it is recorded). The daemon's own questions — a project
    /// config's trust (<see cref="ProjectConfigService"/>) — hear their answer here.
    /// </summary>
    internal Func<Notice, bool>? Pressed { get; set; }

    /// <summary>
    /// Keys and categories that start with this are the daemon's own notices: a terminal cannot post one,
    /// so it can neither replace the daemon's question by its key nor dress a notice up as one.
    /// </summary>
    internal const string ReservedPrefix = "beagleterm.";

    /// <summary>A live terminal's display name, agent and launch directory, by process id.</summary>
    internal Func<string, (string? Name, string? Agent, string? LaunchCwd)?> DescribeProcess { get; set; } = _ => null;

    public NoticeRpcHandler(NoticeStore store, ProjectRpcHandler projects)
    {
        Store = store;
        _projects = projects;
        Store.Changed = n => Broadcast("notice.changed", new { notice = Store.Wire(n, withHtml: false) });
        Store.Removed = (ids, reason) => Broadcast("notice.removed", new { ids, reason });
        // A project with unread notices is never evicted from the registry; one the user forgets takes its notices.
        projects.Registry.Keep = store.HasUnread;
        var registryRemoved = projects.Registry.Removed;
        projects.Registry.Removed = (key, reason) =>
        {
            registryRemoved?.Invoke(key, reason);
            if (reason == "forgotten") Store.Dismiss(null, key);
        };
        Register("notice.post", HandlePost);
        Register("notice.list", HandleList);
        Register("notice.get", HandleGet);
        Register("notice.read", HandleRead);
        Register("notice.dismiss", HandleDismiss);
        Register("notice.action", HandleAction);
        Register("notice.withdraw", HandleWithdraw);
        Register("notice.waitAction", HandleWaitAction);
    }

    internal void CleanupClient(string clientId) => _subscribers.TryRemove(clientId, out _);

    private void Broadcast(string method, object payload)
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string message, object data, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, data, ct);

    private static Task BadAsync(ServerClient client, JsonRpcRequest request, string message, CancellationToken ct) =>
        RefuseAsync(client, request, message, new { reason = "bad-request" }, ct);

    private static int Utf8(string? s) => s is null ? 0 : Encoding.UTF8.GetByteCount(s);

    private static bool IsClean(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && !s.Contains('\0');

    // ---- project resolution -----------------------------------------------------------------------

    private sealed record Resolved(string? Key, string? Name, string? Reason, string? Message, object? Candidates = null);

    /// <summary>The project a reference, else a directory, names on this host; recorded in the registry.</summary>
    private Resolved ResolveProject(string? reference, string? cwd, string? fallbackCwd)
    {
        if (reference is not null)
        {
            var (entry, ambiguous) = _projects.Registry.Find(reference);
            if (entry is not null) return new(entry.Key, entry.Name, null, null);
            if (ambiguous.Count > 0)
                return new(null, null, "ambiguous", "That names more than one project",
                    ambiguous.Select(e => new { key = e.Key, name = e.Name }).ToArray());
            if (!LooksLikePath(reference)) return new(null, null, "not-found", "No such project on this host");
            return FromPath(reference) ?? new(null, null, "not-found", "No such project on this host");
        }
        return FromPath(cwd) ?? FromPath(fallbackCwd) ?? new(null, null, "no-project",
            "No project: run it inside a repository or folder, or name one with project");
    }

    private Resolved? FromPath(string? path)
    {
        if (!IsClean(path, ProjectRpcHandler.MaxPathChars)) return null;
        RepoIdentity id;
        try { id = _projects.ResolveRepo(path); }
        catch (Exception) { return null; }
        var key = _projects.Registry.Record(path, id, opened: true) ?? ProjectRegistry.KeyOf(id, path);
        if (key is null) return null;
        var name = _projects.Registry.Get(key)?.Name ?? ProjectRegistry.NameOf(id, ProjectRegistry.NormalizeFolder(path));
        return new(key, name, null, null);
    }

    private static bool LooksLikePath(string s) =>
        s.StartsWith('/') || s.StartsWith('~') || s.StartsWith('.') || s.Contains('\\') || (s.Length >= 2 && s[1] == ':');

    // ---- notice.post ------------------------------------------------------------------------------

    private async Task HandlePost(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } pid || DescribeProcess(pid) is not { } who)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }

        var kind = request.GetStringParam("kind") ?? "update";
        var severity = request.GetStringParam("severity") ?? "info";
        var category = request.GetStringParam("category");
        var key = request.GetStringParam("key");
        var title = request.GetStringParam("title");
        var summary = request.GetStringParam("summary");
        var body = request.GetStringParam("body");
        var html = request.GetStringParam("html");
        if (!Kinds.Contains(kind)) { await BadAsync(client, request, "kind is update, answer or action", ct); return; }
        if (!Severities.Contains(severity)) { await BadAsync(client, request, "severity is info, warning or error", ct); return; }
        if (category is not null && (category.Length > MaxCategoryChars || !CategoryPattern().IsMatch(category)))
        { await BadAsync(client, request, "category is <tool>.<kind>, lower case", ct); return; }
        if (key is not null && !IsClean(key, MaxKeyChars)) { await BadAsync(client, request, "key is invalid", ct); return; }
        if (category?.StartsWith(ReservedPrefix, StringComparison.Ordinal) == true || key?.StartsWith(ReservedPrefix, StringComparison.Ordinal) == true)
        {
            await RefuseAsync(client, request, $"Keys and categories starting with {ReservedPrefix} are BeagleTerm's own", new { reason = "reserved" }, ct);
            return;
        }
        if (title is not null && (!IsClean(title, MaxTitleChars) || title.Any(char.IsControl)))
        { await BadAsync(client, request, "title is invalid", ct); return; }
        if (summary is not null && (!IsClean(summary, MaxSummaryChars) || summary.Any(char.IsControl)))
        { await BadAsync(client, request, "summary is invalid", ct); return; }
        if (body is not null && html is not null) { await BadAsync(client, request, "Send body or html, not both", ct); return; }
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(html))
        { await BadAsync(client, request, "A notice needs a title, a body or html", ct); return; }
        if (Utf8(body) > MaxBodyBytes || Utf8(html) > MaxHtmlBytes)
        {
            await RefuseAsync(client, request, "The notice is too large", new { reason = "too-large", maxBodyBytes = MaxBodyBytes, maxHtmlBytes = MaxHtmlBytes }, ct);
            return;
        }
        if ((body ?? html)?.Contains('\0') == true) { await BadAsync(client, request, "The body is invalid", ct); return; }
        if (ParseActions(request.GetParam("actions")) is not { } actions)
        { await BadAsync(client, request, $"actions: up to {MaxActions} of {{id, label, effect}}", ct); return; }

        var reference = request.GetStringParam("project");
        if (reference is not null && !IsClean(reference, ProjectRpcHandler.MaxKeyChars))
        { await BadAsync(client, request, "project is invalid", ct); return; }
        var project = ResolveProject(reference, request.GetStringParam("cwd"), who.LaunchCwd);
        if (project.Key is null)
        {
            await RefuseAsync(client, request, project.Message!, project.Candidates is null
                ? new { reason = project.Reason }
                : new { reason = project.Reason, candidates = project.Candidates }, ct);
            return;
        }

        var (stored, replaced) = Store.Post(new Notice("", project.Key, project.Name ?? project.Key, kind, severity, category, key,
            string.IsNullOrWhiteSpace(title) ? null : title, body, html, actions, new NoticeFrom(pid, who.Name, who.Agent),
            default, default, null, null, Summary: string.IsNullOrWhiteSpace(summary) ? null : summary.Trim()));
        await client.ReplyAsync(request, new { notice = Store.Wire(stored, withHtml: false), replaced }, ct);
    }

    /// <summary>The actions, validated; an empty list when there are none; null when any is invalid.</summary>
    internal static IReadOnlyList<NoticeAction>? ParseActions(JsonElement? raw)
    {
        if (raw is null || raw.Value.ValueKind == JsonValueKind.Null) return [];
        if (raw.Value.ValueKind != JsonValueKind.Array || raw.Value.GetArrayLength() > MaxActions) return null;
        var list = new List<NoticeAction>();
        foreach (var el in raw.Value.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            string? S(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var id = S("id");
            var label = S("label");
            var effect = S("effect") ?? "event";
            if (id is not { Length: > 0 and <= MaxActionIdChars } || !ActionIdPattern().IsMatch(id)) return null;
            if (!IsClean(label, MaxLabelChars) || label!.Any(char.IsControl)) return null;
            if (!IsValidEffect(effect)) return null;
            if (list.Any(a => a.Id == id)) return null;
            list.Add(new NoticeAction(id, label, effect));
        }
        return list;
    }

    /// <summary><c>event</c>, <c>open-panel:&lt;id&gt;</c>, <c>open-file:&lt;path&gt;[:&lt;line&gt;]</c> or <c>command:&lt;line&gt;</c>.</summary>
    internal static bool IsValidEffect(string effect)
    {
        if (effect.Length > MaxEffectChars || effect.Contains('\0') || effect.Contains('\n') || effect.Contains('\r')) return false;
        if (effect == "event") return true;
        var colon = effect.IndexOf(':');
        if (colon <= 0 || colon == effect.Length - 1) return false;
        return effect[..colon] is "open-panel" or "open-file" or "command";
    }

    // ---- reads ------------------------------------------------------------------------------------

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        client.TryDeclareWindow(request);
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _subscribers[client.Id] = client;
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
        }
        if (request.IsNotification) return;
        var unread = request.GetParam("unread") is { ValueKind: JsonValueKind.True };
        var limit = request.GetParam("limit") is { ValueKind: JsonValueKind.Number } l && l.TryGetInt32(out var n) ? Math.Clamp(n, 1, 500) : 500;
        var all = request.GetParam("all") is { ValueKind: JsonValueKind.True } || client.IsWindow;
        string? projectKey = null;
        object? projectWire = null;
        var reference = request.GetStringParam("project");
        if (reference is not null || !all)
        {
            var launch = caller.ProcessId is { } pid ? DescribeProcess(pid)?.LaunchCwd : null;
            var project = ResolveProject(reference, request.GetStringParam("cwd"), launch);
            if (project.Key is null)
            {
                await RefuseAsync(client, request, project.Message!, project.Candidates is null
                    ? new { reason = project.Reason }
                    : new { reason = project.Reason, candidates = project.Candidates }, ct);
                return;
            }
            projectKey = project.Key;
            projectWire = new { key = project.Key, name = project.Name };
        }
        await client.ReplyAsync(request, new
        {
            notices = Store.List(projectKey, unread, limit).Select(x => Store.Wire(x, withHtml: false)).ToArray(),
            project = projectWire,
            persistent = Store.IsPersistent,
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("id") is not { } id || Store.Get(id) is not { } notice)
        {
            await RefuseAsync(client, request, "No such notice", new { reason = "not-found" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { notice = Store.Wire(notice, withHtml: true) }, ct);
    }

    // ---- the user's ---------------------------------------------------------------------------------

    private static IReadOnlyCollection<string>? IdsOf(JsonRpcRequest request)
    {
        if (request.GetParam("ids") is not { ValueKind: JsonValueKind.Array } arr) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in arr.EnumerateArray().Take(MaxIds))
            if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 and <= 64 } s) ids.Add(s);
        return ids;
    }

    private async Task<bool> WindowOnlyAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (client.IsWindow) return true;
        await RefuseAsync(client, request, "Only the user's window can do that", new { reason = "window-only" }, ct);
        return false;
    }

    private async Task HandleRead(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var ids = IdsOf(request);
        var project = request.GetStringParam("project");
        if (ids is not { Count: > 0 } && project is null) { await BadAsync(client, request, "ids or project is required", ct); return; }
        var changed = Store.MarkRead(ids, project);
        await client.ReplyAsync(request, new { read = changed.Count }, ct);
    }

    private async Task HandleDismiss(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var ids = IdsOf(request);
        var project = request.GetStringParam("project");
        if (ids is not { Count: > 0 } && project is null) { await BadAsync(client, request, "ids or project is required", ct); return; }
        var removed = Store.Dismiss(ids, project);
        foreach (var id in removed) CancelWaiters(id);
        await client.ReplyAsync(request, new { dismissed = removed.Count, ids = removed }, ct);
    }

    private async Task HandleAction(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var id = request.GetStringParam("id");
        var actionId = request.GetStringParam("actionId");
        if (id is null || actionId is null || Store.Press(id, actionId) is not { Pressed: { } pressed } updated)
        {
            await RefuseAsync(client, request, "No such notice or action", new { reason = "not-found" }, ct);
            return;
        }
        try { Pressed?.Invoke(updated); }
        catch (Exception ex) { ServerLog.Log($"notice {id}: press handler failed ({ex.GetType().Name})"); }
        // Reported back to the poster: whoever waits on it (notice.waitAction) hears which.
        if (_waiters.TryRemove(id, out var waiting))
            lock (waiting) foreach (var w in waiting) w.TrySetResult(pressed);
        await client.ReplyAsync(request, new { delivered = true, id, actionId }, ct);
    }

    // ---- the poster's -------------------------------------------------------------------------------

    private async Task HandleWithdraw(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } pid)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }
        var id = request.GetStringParam("id");
        var key = request.GetStringParam("key");
        IReadOnlyCollection<string>? ids = null;
        if (id is not null) ids = [id];
        else if (key is not null)
        {
            var project = ResolveProject(request.GetStringParam("project"), request.GetStringParam("cwd"), DescribeProcess(pid)?.LaunchCwd);
            if (project.Key is null)
            {
                await RefuseAsync(client, request, project.Message!, new { reason = project.Reason }, ct);
                return;
            }
            ids = Store.List(project.Key).Where(n => n.Key == key).Select(n => n.Id).ToArray();
        }
        else { await BadAsync(client, request, "id or key is required", ct); return; }
        // Only its own: a terminal takes down what it posted, never another's.
        var removed = ids.Count == 0 ? [] : Store.Dismiss(ids, null, n => n.From.ProcessId == pid, "withdrawn");
        foreach (var r in removed) CancelWaiters(r);
        await client.ReplyAsync(request, new { withdrawn = removed.Count }, ct);
    }

    private async Task HandleWaitAction(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        var id = request.GetStringParam("id");
        if (caller.ProcessId is not { } pid)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }
        if (id is null || Store.Get(id) is not { } notice || notice.From.ProcessId != pid)
        {
            await RefuseAsync(client, request, "No such notice of yours", new { reason = "not-found" }, ct);
            return;
        }
        var timeout = request.GetParam("timeoutMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetDouble(out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxWait.TotalMilliseconds)) : MaxWait;
        if (notice.Pressed is { } already)
        {
            await client.ReplyAsync(request, new { actionId = already.ActionId, at = already.At }, ct);
            return;
        }
        var tcs = new TaskCompletionSource<NoticePressed>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = _waiters.GetOrAdd(id, _ => []);
        lock (list) list.Add(tcs);
        try
        {
            var pressed = await tcs.Task.WaitAsync(timeout, ct);
            await client.ReplyAsync(request, new { actionId = pressed.ActionId, at = pressed.At }, ct);
        }
        catch (TimeoutException)
        {
            await client.ReplyAsync(request, new { timedOut = true }, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            await RefuseAsync(client, request, "The notice was dismissed", new { reason = "dismissed" }, ct);
        }
        finally
        {
            lock (list) list.Remove(tcs);
        }
    }

    private void CancelWaiters(string id)
    {
        if (!_waiters.TryRemove(id, out var waiting)) return;
        lock (waiting) foreach (var w in waiting) w.TrySetCanceled();
    }
}
