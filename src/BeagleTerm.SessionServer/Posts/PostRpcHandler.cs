using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// <c>post.*</c> — everything posted to the user on this host (<see cref="PostStore"/>), and the
/// <c>notice.*</c> methods every agent already calls, which are the same handlers.
///
/// <list type="bullet">
/// <item><c>notice.post</c> (= <c>post.post</c>) — a terminal's (its token proves who; the post records the
/// terminal's name and the agent in it). The project is <c>project</c> (a key, a name, or a path), else the
/// caller's <c>cwd</c>, else its terminal's launch directory. <c>key</c> replaces the project's post with that key
/// in place. <c>question</c> makes it ask (<see cref="PostAsks"/>). A surface the emitter waits on becomes a post
/// too, through <see cref="AnswerDelivery.Opened"/>.</item>
/// <item><c>post.list</c> / <c>post.get</c> — anyone; a window subscribes with <c>{subscribe, window}</c> and
/// hears <c>post.changed {post}</c> / <c>post.removed {ids, reason}</c>. <c>notice.list</c> is the same list as an
/// older window knows it — posts that did not come from a surface, in the queue — with <c>notice.changed</c> /
/// <c>notice.removed</c>.</item>
/// <item><c>post.read</c>, <c>post.snooze</c>, <c>post.dismiss</c>, <c>post.action</c>, <c>post.answer</c> (and their <c>notice.*</c>
/// names) — the user's, so a window's only. Every answer goes through <see cref="AnswerDelivery"/>.</item>
/// <item><c>post.withdraw</c>, <c>post.wait</c> (<c>notice.withdraw</c>, <c>notice.waitAction</c>) — the poster's,
/// on its own posts only. A wait returns a press, or the answer.</item>
/// </list>
/// </summary>
internal sealed partial class PostRpcHandler : RpcHandlerBase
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

    /// <summary>Windows listening on <c>post.list</c> (every post) and on <c>notice.list</c> (the notices an older window knows).</summary>
    /// <summary>Windows (and phones, through the web host) listening on <c>post.list</c>: every post, revisioned.</summary>
    internal PostFeed Feed { get; } = new();
    private readonly ConcurrentDictionary<string, ServerClient> _noticeSubscribers = new();
    private readonly ConcurrentDictionary<string, List<TaskCompletionSource<WaitEnd>>> _waiters = new();
    private readonly ProjectRpcHandler _projects;

    internal PostStore Store { get; }

    /// <summary>Pages sent in parts (<c>page.begin</c>): the surface handler's, once the daemon wires them together.</summary>
    internal PageUploads Pages { get; set; } = new();

    /// <summary>
    /// The one answer path (<see cref="AnswerDelivery"/>), over the daemon's surface event queue. A handler built
    /// without one (tests of the queue alone) gets a private queue.
    /// </summary>
    internal AnswerDelivery Delivery { get; private set; }

    /// <summary>
    /// The user pressed an action on a post (after it is recorded). The daemon's own notices about this host
    /// (<see cref="HostNotices"/>) hear it here.
    /// </summary>
    internal Func<Post, bool>? Pressed { get; set; }

    /// <summary>
    /// Carries out a press on a question the daemon asked itself, before it is recorded, and says what came of it — a project config's
    /// trust (<see cref="ProjectConfigService"/>). Null for any other post.
    /// </summary>
    internal Func<Post, string, PressOutcome?>? Carries { get; set; }

    /// <summary>
    /// Why a press is not taken from this window, before anything is recorded; null when it is. Whether the window is the one on the
    /// user's own computer is the daemon's to know (<see cref="Caller.IsLocalWindow"/>).
    /// </summary>
    internal Func<Post, string, Caller, string?>? RefusesPress { get; set; }

    /// <summary>A post that came from a surface left the store (over the cap): an older window's review archive hears it.</summary>
    internal Action<IReadOnlyList<string>, string>? SurfacePostsRemoved { get; set; }

    /// <summary>
    /// Keys and categories that start with this are the daemon's own posts: a terminal cannot post one, so it can
    /// neither replace the daemon's question by its key nor dress a post up as one.
    /// </summary>
    internal const string ReservedPrefix = "beagleterm.";

    /// <summary>A Program Question / Edit round's post changed (answered, dismissed, resolved, updated): its waiters hear it.</summary>
    internal Action<Post>? RoundChanged { get; set; }

    /// <summary>
    /// Records the window's answer to a round (<see cref="ProgramQuestion.ProgramQuestionService"/> validates it):
    /// (the post, the request) → the recorded post, or the refusal's (message, reason).
    /// </summary>
    internal Func<Post, JsonRpcRequest, IReadOnlyList<AnswerFile>, (Post? Recorded, string? Error, string? Reason)>? AnswerRound { get; set; }

    /// <summary>The same for a round of BeagleTerm's own about a backlog item (<see cref="Backlog.BacklogPlanQuestions.Answer"/>), with the <c>answers</c> of the request.</summary>
    internal Func<Post, JsonElement?, IReadOnlyList<AnswerFile>, (Post? Recorded, string? Error, string? Reason)>? AnswerItemRound { get; set; }

    private (Post? Recorded, string? Error, string? Reason)? AnswerRoundOf(Post post, JsonRpcRequest request, IReadOnlyList<AnswerFile> files) =>
        PostStore.IsOfItem(post) ? AnswerItemRound?.Invoke(post, request.GetParam("answers"), files) : AnswerRound?.Invoke(post, request, files);

    /// <summary>
    /// Both sides of a round's diff offer, read when the user opens it (<see cref="ProgramQuestion.ProgramQuestionService"/>):
    /// <c>post.roundDiff {id}</c>, the window's only.
    /// </summary>
    internal Func<Post, CancellationToken, Task<(object? Result, string? Error, string? Reason)>>? RoundDiff { get; set; }

    /// <summary>A live terminal's display name, agent and launch directory, by process id.</summary>
    internal Func<string, (string? Name, string? Agent, string? LaunchCwd)?> DescribeProcess { get; set; } = _ => null;

    /// <summary>The terminal a post names as the one it is about (<see cref="TerminalReference"/>).</summary>
    internal Func<string, TerminalReference.Answer> LocateTerminal { get; set; } = TerminalReference.Answer.Unknown;

    /// <summary>Whether an older window sees a post as a notice: it did not come from a surface, and is in the queue.</summary>
    internal static bool IsLegacyNotice(Post p) => p.Surface is null && p.InQueue;

    public PostRpcHandler(PostStore store, ProjectRpcHandler projects, AnswerDelivery? delivery = null)
    {
        Store = store;
        _projects = projects;
        Store.Changed = p =>
        {
            if (p.Round is not null) RoundChanged?.Invoke(p);
            // As it stands, not as this change made it: of two at once the one made first may be said last, and every window
            // would go on showing it (an answered question as open). One that is gone since is said by Removed.
            Feed.Publish("post.changed", () => Store.Get(p.Id) is { } now
                ? new Dictionary<string, object?> { ["post"] = Store.Wire(now, withHtml: false, withData: now.InQueue) } : null);
            if (p.Surface is not null) return;
            if (p.InQueue) Broadcast(_noticeSubscribers, "notice.changed", new { notice = Store.Wire(p, withHtml: false) });
            else Broadcast(_noticeSubscribers, "notice.removed", new { ids = new[] { p.Id }, reason = p.State == Post.Withdrawn ? "withdrawn" : "dismissed" });
        };
        Store.Removed = (posts, reason) =>
        {
            foreach (var p in posts) CancelWaiters(p.Id, reason is Post.Withdrawn or OverCap ? reason : Post.Dismissed);
            Feed.Publish("post.removed", new Dictionary<string, object?> { ["ids"] = posts.Select(p => p.Id).ToArray(), ["reason"] = reason });
            var notices = posts.Where(p => p.Surface is null && p.InQueue).Select(p => p.Id).ToArray();
            if (notices.Length > 0) Broadcast(_noticeSubscribers, "notice.removed", new { ids = notices, reason });
            var fromSurfaces = posts.Where(p => p.Surface is not null).Select(p => p.Id).ToArray();
            if (fromSurfaces.Length > 0) SurfacePostsRemoved?.Invoke(fromSurfaces, reason);
        };
        // A project with unread posts is never evicted from the registry; one the user forgets takes its posts.
        projects.Registry.Keep = store.HasUnread;
        var registryRemoved = projects.Registry.Removed;
        projects.Registry.Removed = (key, reason) =>
        {
            registryRemoved?.Invoke(key, reason);
            if (reason == "forgotten") ForgetProject(key);
        };
        Delivery = null!;
        UseDelivery(delivery ?? new AnswerDelivery(new Surfaces.SurfaceStore(), store));
        foreach (var (name, handler) in new (string, Func<ServerClient, JsonRpcRequest, CancellationToken, Task>)[]
        {
            ("post", HandlePost), ("list", HandleList), ("get", HandleGet), ("read", ActingOn(HandleRead)), ("snooze", ActingOn(HandleSnooze)), ("dismiss", ActingOn(HandleDismiss)),
            ("action", ActingOn(HandleAction)), ("answer", ActingOn(HandleAnswer)), ("withdraw", HandleWithdraw),
        })
        {
            Register("post." + name, RpcWork.Plumbing, handler);
            Register("notice." + name, RpcWork.Plumbing, handler);
        }
        Register("notice.owner", RpcWork.Plumbing, HandleOwner);
        Register("notice.takeOver", RpcWork.Plumbing, HandleTakeOver);
        Register("post.wait", RpcWork.Plumbing, HandleWaitAction);
        Register("post.roundDiff", RpcWork.Plumbing, HandleRoundDiff);
        Register("notice.waitAction", RpcWork.Plumbing, HandleWaitAction);
    }

    /// <summary>
    /// The user's acts record the client they were done on (<see cref="PostStore.ActingOn"/>): whatever the call
    /// resolves — an answer through any delivery path, a press, a dismissal — says "on the desktop" or "on the web
    /// client" to every other client.
    /// </summary>
    private static Func<ServerClient, JsonRpcRequest, CancellationToken, Task> ActingOn(
        Func<ServerClient, JsonRpcRequest, CancellationToken, Task> handler) => async (client, request, ct) =>
    {
        using (PostStore.ActAs(ClientKinds.Of(client)))
            await handler(client, request, ct);
    };

    /// <summary>Puts this handler on the daemon's one answer path (the surface event queue it shares).</summary>
    internal void UseDelivery(AnswerDelivery delivery)
    {
        Delivery = delivery;
        delivery.Settled = Wake;
        delivery.ProjectOf = ProjectFor;
        delivery.AgentOf = pid => DescribeProcess(pid)?.Agent;
        delivery.IsLive = Store.IsLive = pid => DescribeProcess(pid) is not null;
        delivery.PostWaited = IsWaitedOn;
        Store.ErrandEnded = delivery.ErrandEnded;
    }

    /// <summary>Forgetting a project takes its posts, closed ones too.</summary>
    private void ForgetProject(string key)
    {
        var all = Store.List(key).Select(p => p.Id).ToArray();
        if (all.Length > 0) Store.Forget(all);
    }

    internal void CleanupClient(string clientId)
    {
        Feed.Unsubscribe(clientId);
        _noticeSubscribers.TryRemove(clientId, out _);
    }

    private static void Broadcast(ConcurrentDictionary<string, ServerClient> to, string method, object payload)
    {
        if (to.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        foreach (var c in to.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    private static bool IsLegacy(JsonRpcRequest request) => request.Method.StartsWith("notice.", StringComparison.Ordinal);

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
            var (entry, ambiguous) = _projects.Registry.FindNow(reference, path => _projects.ResolveRepo(path),
                (path, repo) => _projects.Registry.Record(path, repo, opened: true));
            if (entry is not null && _projects.Registry.Use(entry.Key) is not null) return new(entry.Key, entry.Name, null, null);
            if (ambiguous.Count > 0)
                return new(null, null, "ambiguous", "That names more than one project",
                    ambiguous.Select(e => new { key = e.Key, name = e.Name }).ToArray());
            if (!LooksLikePath(reference)) return new(null, null, "not-found", "No such project on this host");
            return FromPath(reference) ?? new(null, null, "not-found", "No such project on this host");
        }
        return FromPath(cwd) ?? FromPath(fallbackCwd) ?? new(null, null, "no-project",
            "No project: run it inside a repository or folder, or name one with project");
    }

    /// <summary>
    /// The project a question a terminal asks is filed under: where it is (its cwd), else where it started, else the
    /// host's <see cref="AnswerDelivery.UnfiledKey"/> — a question is never refused for want of a project.
    /// </summary>
    internal (string Key, string Name) ProjectFor(string? cwd, string? launchCwd)
    {
        var r = ResolveProject(null, cwd, launchCwd);
        return r.Key is null ? (AnswerDelivery.UnfiledKey, AnswerDelivery.UnfiledName) : (r.Key, r.Name ?? r.Key);
    }

    /// <summary>
    /// The project a closed review read from <c>reviews.db</c> is filed under, from the repository identity it recorded
    /// (no file is read): its repository, else its folder, else unfiled.
    /// </summary>
    internal static (string Key, string Name) LegacyProjectOf(string? cwd, RepoIdentity? repo)
    {
        if (repo is not null && ProjectRegistry.KeyOf(repo, cwd) is { } key)
            return (key, ProjectRegistry.NameOf(repo, ProjectRegistry.NormalizeFolder(cwd)));
        if (ProjectRegistry.NormalizeFolder(cwd) is { } folder)
            return ("folder:" + folder, ProjectRegistry.NameOf(RepoIdentity.Failed, folder));
        return (AnswerDelivery.UnfiledKey, AnswerDelivery.UnfiledName);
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

    internal static string HostName()
    {
        try { return string.IsNullOrWhiteSpace(Environment.MachineName) ? "this host" : Environment.MachineName; }
        catch (InvalidOperationException) { return "this host"; }
    }

    private static bool LooksLikePath(string s) =>
        s.StartsWith('/') || s.StartsWith('~') || s.StartsWith('.') || s.Contains('\\') || (s.Length >= 2 && s[1] == ':');

    // ---- notice.post ------------------------------------------------------------------------------

    /// <summary>An errand waits since a moment ago: how it stands is looked up at once (<see cref="ErrandWatch"/>).</summary>
    internal Action? ErrandPosted { get; set; }

    private async Task HandlePost(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } pid || DescribeProcess(pid) is not { } who)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }

        var owner = NoticeOwner.Of(request, out var validOwner);
        if (!validOwner) { await RefuseAsync(client, request, BadOwnerMessage, new { reason = "bad-owner" }, ct); return; }
        var kind = request.GetStringParam("kind") ?? "update";
        var severity = request.GetStringParam("severity") ?? "info";
        var category = request.GetStringParam("category");
        var key = request.GetStringParam("key");
        var title = request.GetStringParam("title");
        var summary = request.GetStringParam("summary");
        var body = request.GetStringParam("body");
        var html = request.GetStringParam("html");
        var pageUpload = request.GetStringParam("page");
        if (pageUpload is not null)
        {
            if (html is not null) { await BadAsync(client, request, "Send html or page, not both", ct); return; }
            (html, var pageRefused) = Pages.Finished(client.Id, pageUpload);
            if (pageRefused is not null)
            {
                await RefuseAsync(client, request, pageRefused.Message, new { reason = pageRefused.Reason, maxPageBytes = PageUploads.MaxPageBytes }, ct);
                return;
            }
        }
        if (!Kinds.Contains(kind)) { await BadAsync(client, request, "kind is update, answer or action", ct); return; }
        if (!Severities.Contains(severity)) { await BadAsync(client, request, "severity is info, warning or error", ct); return; }
        var scope = request.GetStringParam("scope");
        if (scope is not null && scope != "project" && scope != Post.HostScope)
        { await BadAsync(client, request, "scope is project or host", ct); return; }
        var demand = request.GetStringParam("demand");
        if (demand is not null && !Post.Demands.Contains(demand))
        { await BadAsync(client, request, "demand is ambient, outcome, decide or blocked", ct); return; }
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
        if (Utf8(body) is var bodyBytes && bodyBytes > MaxBodyBytes)
        {
            await RefuseAsync(client, request, $"The body is {PageUploads.Megabytes(bodyBytes)}; a notice's body holds up to {PageUploads.Megabytes(MaxBodyBytes)}. "
                + "Keep the body to a few lines and send the rest as a page (--html-file, html_file).",
                new { reason = "too-large", bytes = bodyBytes, limitBytes = MaxBodyBytes, maxBodyBytes = MaxBodyBytes, maxHtmlBytes = MaxHtmlBytes }, ct);
            return;
        }
        if (pageUpload is null && Utf8(html) is var htmlBytes && htmlBytes > MaxHtmlBytes)
        {
            await RefuseAsync(client, request, $"The page is {PageUploads.Megabytes(htmlBytes)}; one request carries up to {PageUploads.Megabytes(MaxHtmlBytes)}. "
                + $"Give the file instead (--html-file, html_file): it is sent in parts, up to {PageUploads.Megabytes(PageUploads.MaxPageBytes)}, pictures included.",
                new { reason = "too-large", bytes = htmlBytes, limitBytes = MaxHtmlBytes, maxBodyBytes = MaxBodyBytes, maxHtmlBytes = MaxHtmlBytes, maxPageBytes = PageUploads.MaxPageBytes }, ct);
            return;
        }
        if ((body ?? html)?.Contains('\0') == true) { await BadAsync(client, request, "The body is invalid", ct); return; }
        if (ParseActions(request.GetParam("actions")) is not { } actions)
        { await BadAsync(client, request, $"actions: up to {MaxActions} of {{id, label, effect}}", ct); return; }
        var about = TerminalReference.Read(request.GetParam("terminal"), LocateTerminal);
        if (about.Error is null && TerminalReference.Settle(actions, LocateTerminal) is var (settled, refusedAction))
        {
            actions = settled;
            about = refusedAction ?? about;
        }
        if (about.Error is not null) { await RefuseAsync(client, request, about.Error, new { reason = about.Reason }, ct); return; }
        var question = PostAsks.Parse(request.GetParam("question"), out var questionError);
        if (questionError is not null) { await BadAsync(client, request, questionError, ct); return; }
        if (question is not null)
        {
            // A question asks the user to act: it is an action notice, and raises attention as one.
            if (request.GetStringParam("kind") is { } asked && asked != "action")
            { await BadAsync(client, request, "A notice with a question is kind action", ct); return; }
            kind = "action";
        }

        var errand = PostErrand.Parse(request.GetParam("errand"), Store.UtcNow, out var errandError);
        if (errandError is not null) { await BadAsync(client, request, errandError, ct); return; }
        if (errand is not null)
        {
            // One line with one button, which goes to the place.
            if (question is not null || actions.Count > 0 || title is null || (demand is not null && demand != "blocked")
                || (request.GetStringParam("kind") is { } given && given != "action"))
            { await BadAsync(client, request, "An errand is a title and the place to do it: no question, no actions, kind action, demand blocked", ct); return; }
            (kind, demand) = ("action", "blocked");
        }

        var reference = request.GetStringParam("project");
        if (reference is not null && !IsClean(reference, ProjectRpcHandler.MaxKeyChars))
        { await BadAsync(client, request, "project is invalid", ct); return; }
        var host = scope == Post.HostScope;
        if (host && reference is not null) { await BadAsync(client, request, "A host notice names no project", ct); return; }
        // A host notice is about the machine (its server, its disk), filed in the host's own queue beside the projects.
        var project = host ? new(Post.HostProjectKey, HostName(), null, null) : ResolveProject(reference, request.GetStringParam("cwd"), who.LaunchCwd);
        if (project.Key is null)
        {
            await RefuseAsync(client, request, project.Message!, project.Candidates is null
                ? new { reason = project.Reason }
                : new { reason = project.Reason, candidates = project.Candidates }, ct);
            return;
        }

        // What waits for the user is not taken away by a message of somebody else's, who would then hear its end instead. The same errand
        // may be posted again once nobody hears it any more.
        if (key is not null && Store.List(project.Key, filter: n => n.Key == key && PostStore.ErrandWaits(n)) is [var standing]
            && (standing.Errand!.Url != errand?.Url || Store.Hears(standing)) && !NoticeOwner.Owns(standing, pid, owner))
        {
            await RefuseAsync(client, request, "Something that waits for the user stands under this key, posted by another process. Use a key of your own, "
                + "or the owner it was posted with", new { reason = "errand-waits" }, ct);
            return;
        }

        Post stored;
        Post? before;
        try
        {
            stored = Store.Add(new Post("", project.Key, project.Name ?? project.Key, kind, severity, category, key,
            string.IsNullOrWhiteSpace(title) ? null : title, body, html, actions, new PostFrom(pid, who.Name, who.Agent, Owner: owner),
            default, default, null, null, Summary: string.IsNullOrWhiteSpace(summary) ? null : summary.Trim(), Ask: question,
            Cwd: request.GetStringParam("cwd") is { } postCwd && IsClean(postCwd, ProjectRpcHandler.MaxPathChars) ? postCwd : who.LaunchCwd,
            Scope: host ? Post.HostScope : null, Demand: demand) { Terminal = about.Terminal, Errand = errand }, out before);
        }
        catch (PostStore.PostStoreFull ex)
        {
            await RefuseAsync(client, request, ex.Message, new { reason = PostStore.PostStoreFull.Reason }, ct);
            return;
        }
        if (errand is not null) ErrandPosted?.Invoke();
        var replaced = before is not null;
        Pages.Used(pageUpload);
        // Still replaced, for the programs that post under one key from a new process each time and name no owner yet. Said
        // to the poster and in the log, so they can be found before a key that is another's is refused.
        var anothers = before is { InQueue: true } && !NoticeOwner.Owns(before, pid, owner);
        if (anothers)
            ServerLog.Log($"notice: {pid} replaced {stored.Id} ({stored.ProjectKey}), which {before!.From.ProcessId ?? "BeagleTerm"} posted under the same key; neither its process nor an owner secret shows they are one");
        // A re-post under the same key asks afresh: an answer to the last one still queued must not answer this.
        if (replaced) Drain(stored, keepMail: true);
        // Nor does it answer the run that asked before: that one's wait ends, and its terminal waits on the user for nothing now.
        if (before is { From.ProcessId: var earlier } && earlier != pid)
        {
            if (earlier is not null) Delivery.Settle(earlier, before.AnswerThread);
            CancelWaiters(before.Id, Replaced);
            Drain(before, keepMail: true);
        }
        var wire = Store.Wire(stored, withHtml: false);
        await client.ReplyAsync(request, new
        {
            notice = wire,
            post = wire,
            replaced,
            answerSurfaceId = stored.Asks ? stored.AnswerThread : null,
            hint = string.Join(' ', new[] { AskedWithoutOptionsHint(stored), !anothers ? null : owner is null ? ReplacedAnothersHint : ReplacedUnownedHint }
                .OfType<string>()) is { Length: > 0 } said ? said : null,
            // Where the answer goes when the poster does not wait for it (docs/features/process-messaging.md).
            answerComes = stored.Asks || stored.Actions.Count > 0 || stored.Errand is not null ? AnswerMail.ComesHint : null,
        }, ct);
    }

    private const string BadOwnerMessage = "owner is {name, secret}, with a secret notice.owner gave out";

    /// <summary>What the poster is told when its key took the place of a notice it did not show to be its own.</summary>
    internal const string ReplacedAnothersHint =
        "This replaced a notice another process posted under the same key. If both are yours, post with an owner (bctl notice post --owner NAME), which " +
        "also lets a later run take it back; if not, use a key of your own. A later version will refuse it.";

    /// <summary>The same, for one that did name an owner: the notice before it had none, or another secret's.</summary>
    internal const string ReplacedUnownedHint =
        "This replaced a notice posted under the same key without this owner. If that one was yours, there is nothing to do: " +
        "from now on this owner's runs replace it. If not, use a key of your own. A later version will refuse it.";

    /// <summary>
    /// <c>notice.owner</c> — a new owner secret (<see cref="NoticeOwner"/>). Nothing is stored: it owns what is posted with it.
    /// </summary>
    private async Task HandleOwner(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        await client.ReplyAsync(request, new { secret = NoticeOwner.NewSecret() }, ct);
    }

    /// <summary>Asks the user whether a process gets what waits for the agent that asked a question: (question id, the process).</summary>
    internal Func<string, string, ConversationFollow.TakeOverReply>? TakeOver { get; set; }

    internal const string TakeOverHint = "The user decides. If they say yes, what waited for that agent comes to you, and a message in your mailbox lists it; " +
        "if they say no, a message says so. Do not ask those questions again meanwhile.";

    /// <summary>
    /// <c>notice.takeOver {id}</c> — a terminal's (its token proves who): it goes on with the work of the ended agent that asked this
    /// question. It gets nothing for saying so; the user is asked (<see cref="ConversationFollow.AskToTakeOver"/>).
    /// </summary>
    private async Task HandleTakeOver(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (CallerIdentity.Of(client, request).ProcessId is not { } pid || DescribeProcess(pid) is null)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }
        if (request.GetStringParam("id") is not { } id || !IsClean(id, MaxKeyChars)) { await BadAsync(client, request, "id is the id of a question", ct); return; }
        if (TakeOver is not { } ask) { await RefuseAsync(client, request, "This host cannot hand questions over", new { reason = "unsupported" }, ct); return; }
        // It waits for a pass that is moving things, which may be writing: not on the thread that reads requests.
        var said = await Task.Run(() => ask(id, pid), ct);
        if (said.Card is not { } card) { await RefuseAsync(client, request, said.Message!, new { reason = said.Reason }, ct); return; }
        await client.ReplyAsync(request, new { asked = true, noticeId = card.Id, title = card.Title, hint = TakeOverHint }, ct);
    }

    /// <summary>What the poster is told when it asked the user to act with nothing to choose (no question, no actions).</summary>
    internal const string WithoutOptionsHint =
        "This action notice asks without options, so the user can only type a reply (it reaches your mailbox and " +
        "notice_wait). For one decision, post it with question.options (recommended first, a one-line consequence " +
        "each). For several decisions, use interview_ask: one card per decision. Never list decisions in a body.";

    /// <summary>
    /// The daemon's note to the poster when a post asks something in a shape the user cannot answer well: an
    /// <c>action</c> notice with neither a question nor buttons can be answered only in free text
    /// (<see cref="InboxRule.IsQuestion"/>), and an <c>update</c> whose title or summary ends in a question cannot be
    /// answered at all. An <c>answer</c> is left alone: its title often restates the user's own question. Null otherwise.
    /// </summary>
    internal static string? AskedWithoutOptionsHint(Post p)
    {
        if (p.Asks || p.Actions.Count > 0 || p.Errand is not null) return null;
        if (p.Kind == "action") return WithoutOptionsHint;
        return p.Kind == "update" && (EndsInQuestion(p.Title) || EndsInQuestion(p.Summary)) ? QuestionAsUpdateHint : null;
    }

    /// <summary>What the poster is told when an update reads as a question: the user has nothing to answer it with.</summary>
    internal const string QuestionAsUpdateHint =
        "This update ends in a question, but an update cannot be answered in place. If you need the user's answer, post it " +
        "with question.options (recommended first, a one-line consequence each), or interview_ask for several decisions.";

    private static bool EndsInQuestion(string? text) => text?.TrimEnd().EndsWith('?') == true;

    /// <summary>The actions, validated; an empty list when there are none; null when any is invalid.</summary>
    internal static IReadOnlyList<PostAction>? ParseActions(JsonElement? raw)
    {
        if (raw is null || raw.Value.ValueKind == JsonValueKind.Null) return [];
        if (raw.Value.ValueKind != JsonValueKind.Array || raw.Value.GetArrayLength() > MaxActions) return null;
        var list = new List<PostAction>();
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
            list.Add(new PostAction(id, label, effect));
        }
        return list;
    }

    /// <summary><c>event</c>, <c>open-panel:&lt;id&gt;</c>, <c>open-file:&lt;path&gt;[:&lt;line&gt;]</c>, <c>open-terminal:&lt;terminal&gt;</c> or <c>command:&lt;line&gt;</c>.</summary>
    internal static bool IsValidEffect(string effect)
    {
        if (effect.Length > MaxEffectChars || effect.Contains('\0') || effect.Contains('\n') || effect.Contains('\r')) return false;
        if (effect == "event") return true;
        var colon = effect.IndexOf(':');
        if (colon <= 0 || colon == effect.Length - 1) return false;
        return effect[..colon] is "open-panel" or "open-file" or "open-terminal" or "command";
    }

    // ---- reads ------------------------------------------------------------------------------------

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var legacy = IsLegacy(request);
        var caller = CallerIdentity.Of(client, request);
        client.TryDeclareWindow(request);
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            if (legacy)
            {
                _noticeSubscribers[client.Id] = client;
                if (LateRegistration.UndoIfClientGone(client, () => _noticeSubscribers.TryRemove(client.Id, out _))) return;
            }
            else
            {
                Feed.Subscribe(client.Id, line => client.WriteLineAsync(line, CancellationToken.None));
                if (LateRegistration.UndoIfClientGone(client, () => Feed.Unsubscribe(client.Id))) return;
            }
        }
        if (request.IsNotification) return;
        var unread = request.GetParam("unread") is { ValueKind: JsonValueKind.True };
        var limit = request.GetParam("limit") is { ValueKind: JsonValueKind.Number } l && l.TryGetInt32(out var n)
            ? Math.Clamp(n, 1, PostStore.MaxPosts) : legacy ? 500 : PostStore.MaxPosts;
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
        // An older window lists notices; a window lists every post, a closed one without its surface's data
        // (post.get fetches it whole).
        // The revision this list is current to, read BEFORE the list: a change that lands between the two is in the
        // list and arrives again as rev+1, which is harmless (a change carries the whole post), never missed.
        var rev = Feed.Rev;
        // {closed: true}: the questions that have ended, and how. What the user answered is the asker's: it is not in this list.
        var ended = legacy && request.GetParam("closed") is { ValueKind: JsonValueKind.True };
        var listed = Store.List(projectKey, unread, limit, ended ? p => InboxRule.WasQuestion(p) && !PostStore.StillWaits(p) : legacy ? IsLegacyNotice : null);
        var wires = listed.Select(x => ended ? EndedWire(x) : Store.Wire(x, withHtml: false, withData: x.InQueue)).ToArray();
        await client.ReplyAsync(request, new
        {
            notices = legacy ? wires : null,
            posts = legacy ? null : wires,
            project = projectWire,
            persistent = Store.IsPersistent,
            daemonInstanceId = SessionServer.InstanceId,
            rev,
        }, ct);
    }

    private static object EndedWire(Post p) => new
    {
        id = p.Id, projectKey = p.ProjectKey, projectName = p.ProjectName, kind = p.Kind, severity = p.Severity, key = p.Key, title = p.Title,
        from = new { processId = p.From.ProcessId, name = p.From.Name, agent = p.From.Agent },
        createdAt = p.CreatedAt, updatedAt = p.UpdatedAt, readAt = p.ReadAt, state = p.State,
        ended = p.Answer is not null ? Post.Answered : EndOf(p) ?? p.Resolved?.Reason ?? p.State,
        resolved = p.Resolved is { } r ? new { reason = r.Reason, at = r.At, on = r.On } : null,
        dismissedAt = p.DismissedAt, dismissedOn = p.DismissedOn,
    };

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("id") is not { } id || Store.Get(id) is not { } post)
        {
            await RefuseAsync(client, request, "No such notice", new { reason = "not-found" }, ct);
            return;
        }
        // A window that fetches pages itself (page.read) is told which; the page does not come with the reply.
        var light = request.GetParam("pages") is { ValueKind: System.Text.Json.JsonValueKind.True };
        var wire = Store.Wire(post, withHtml: !light);
        await client.ReplyAsync(request, new { notice = wire, post = wire }, ct);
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

    /// <summary>
    /// <c>versions {id: postedAt}</c>: which version of each post the user cleared. Null for a post it does not name (a client from before
    /// it), which is cleared as it stands. A moment that cannot be read is no version of any post.
    /// </summary>
    private static Func<string, DateTime?> VersionsOf(JsonRpcRequest request)
    {
        if (request.GetParam("versions") is not { ValueKind: JsonValueKind.Object } map) return _ => null;
        return id => !map.TryGetProperty(id, out var at) ? null
            : at.ValueKind == JsonValueKind.String ? VersionAt(at.GetString()) : DateTime.MinValue;
    }

    private static DateTime VersionAt(string? at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var said) ? said.UtcDateTime : DateTime.MinValue;

    private async Task<bool> WindowOnlyAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (client.IsWindow) return true;
        await RefuseAsync(client, request, "Only the user's window can do that", new { reason = "window-only" }, ct);
        return false;
    }

    /// <summary><c>post.roundDiff {id}</c> — the window opens a diff offer: both sides, read now, through the checked open.</summary>
    private async Task HandleRoundDiff(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        if (request.GetStringParam("id") is not { } id || Store.Get(id) is not { Round: not null } post)
        {
            await RefuseAsync(client, request, "No such post", new { reason = "not-found" }, ct);
            return;
        }
        if (RoundDiff is null)
        {
            await RefuseAsync(client, request, "This is not a diff", new { reason = "not-a-diff" }, ct);
            return;
        }
        var (result, error, reason) = await RoundDiff(post, ct);
        if (result is null)
        {
            await RefuseAsync(client, request, error ?? "The diff cannot be read", new { reason = reason ?? "unreadable" }, ct);
            return;
        }
        await client.ReplyAsync(request, result, ct);
    }

    private async Task HandleRead(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var ids = IdsOf(request);
        var project = request.GetStringParam("project");
        if (ids is not { Count: > 0 } && project is null) { await BadAsync(client, request, "ids or project is required", ct); return; }
        // Opening one marks it read; only the user's own "Mark read" or "Clear" takes a question off their lists.
        var clear = request.GetParam("clear") is { ValueKind: JsonValueKind.True };
        // What was asked anew under its key while the clear was on its way has not been seen, and stays.
        var version = VersionsOf(request);
        var changed = Store.MarkRead(ids, project, clear, clear ? n => PostStore.IsVersion(n, version(n.Id)) : null);
        await client.ReplyAsync(request, new { read = changed.Count }, ct);
    }

    /// <summary>
    /// <c>post.snooze {ids, until}</c>: the user puts posts off until a moment (ISO 8601 with its offset), or with no <c>until</c>
    /// takes that back. The window sends the moment: what "tomorrow morning" is depends on where the user is.
    /// </summary>
    private async Task HandleSnooze(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        if (IdsOf(request) is not { Count: > 0 } ids) { await BadAsync(client, request, "ids is required", ct); return; }
        DateTime? until = null;
        if (request.GetParam("until") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given)
        {
            if (given.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(given.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                await BadAsync(client, request, "until is not a time", ct);
                return;
            }
            until = at.UtcDateTime;
            var now = Store.UtcNow;
            if (until <= now) { await RefuseAsync(client, request, "That time has passed. Pick a later one", new { reason = "past" }, ct); return; }
            if (until > now + PostStore.MaxSnooze) { await RefuseAsync(client, request, "Pick a time within a year", new { reason = "too-far" }, ct); return; }
        }
        var changed = Store.Snooze(ids, until);
        // Its terminal waits for nobody until then: it is off the dock's and the phone's counts with its question.
        if (until is not null)
            foreach (var p in changed)
                if (p.From.ProcessId is { } asker) Delivery.Settle(asker, p.AnswerThread);
        await client.ReplyAsync(request, new { snoozed = changed.Count }, ct);
    }

    private async Task HandleDismiss(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var ids = IdsOf(request);
        var project = request.GetStringParam("project");
        if (ids is not { Count: > 0 } && project is null) { await BadAsync(client, request, "ids or project is required", ct); return; }
        // The user says an errand is done. By name only, never with a whole list or project.
        if (request.GetParam("done") is { ValueKind: JsonValueKind.True })
        {
            DateTime? seen = request.GetStringParam("postedAt") is { } at ? VersionAt(at) : null;
            var did = (ids ?? []).Where(id => Store.ErrandDone(id, seen)).ToList();
            await client.ReplyAsync(request, new { dismissed = did.Count, ids = did }, ct);
            return;
        }
        var targets = (ids is { Count: > 0 } ? ids.Select(Store.Get).OfType<Post>() : Store.List(project))
            .Where(p => p.InQueue && (!IsLegacy(request) || IsLegacyNotice(p))).ToList();
        // {closed: true}: cleared as something done with. One that has asked again since it was listed as done still waits.
        if (request.GetParam("closed") is { ValueKind: JsonValueKind.True }) targets.RemoveAll(PostStore.StillWaits);
        var version = VersionsOf(request);
        var left = new List<string>();
        foreach (var p in targets)
        {
            // Another posted under its key meanwhile was not seen: each step below leaves it.
            var seen = version(p.Id);
            // What still asks: the asker hears the dismissal through the one answer path, and its surface leaves.
            if (p.Asks && p.State == Post.Open && p.Answer is null && p.From.ProcessId is { } owner
                && Delivery.Dismiss(owner, p.AnswerThread, seen))
            {
                left.Add(p.Id);
                continue;
            }
            // One written into the text asks as much, and its asker hears it too.
            if (!p.Asks && Delivery.DismissText(p, seen))
            {
                left.Add(p.Id);
                continue;
            }
            if (Store.Dismiss([p.Id], null, n => PostStore.IsVersion(n, seen)).Count > 0) left.Add(p.Id);
        }
        foreach (var id in left) CancelWaiters(id, Post.Dismissed);
        await client.ReplyAsync(request, new { dismissed = left.Count, ids = left }, ct);
    }

    private async Task HandleAction(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var id = request.GetStringParam("id");
        var actionId = request.GetStringParam("actionId");
        if (id is not null && actionId is not null && Store.Get(id) is { Surface: not null } fromSurface)
        {
            // A surface post's button is an answer to it, as surface.action would deliver it.
            await AnswerAsync(client, request, new(fromSurface.Id, actionId, request.GetParam("values"), [], null, SeenOf(request), Round: (p, attached) => AnswerRoundOf(p, request, attached)), fromSurface, ct);
            return;
        }
        // Pressed on a version that was posted again since: the user has not read what it asks now (as SettledAs, for an answer).
        var seen = SeenOf(request);
        var read = id is null ? null : Store.Get(id);
        // A button that only tells the poster is held and refused as a reply is, when nobody would hear it.
        var refusal = await Hold.TryAsync(client, ($"{id}", $"{actionId} {request.GetParam("values")}"), held =>
        {
            if (held) seen ??= read?.UpdatedAt;
            var starting = !Store.Settled(); // before the poster is looked for
            // An end that was missed: what its agent asked is kept from now on, and the press with it.
            if (id is not null && Store.Get(id) is { } pressed) KeepIfEnded(pressed);
            return Task.FromResult(id is not null && Store.Get(id) is { } post && Unheard(post) ? NobodyHears(post, starting) : null);
        }, r => r?.Reason is StillStarting, ct);
        if (refusal is not null)
        {
            await RefuseAsync(client, request, refusal.Message!, refusal.Data!, ct);
            return;
        }
        var asked = id is null ? null : Store.Get(id);
        if (asked is not null && (seen is { } at ? asked.UpdatedAt.ToUniversalTime() > at.AddMilliseconds(1)
            : asked.From.ProcessId is null && Store.JustReplaced(asked)))
        {
            await RefuseAsync(client, request, "This notice changed since you saw it. Read it again, then press again.", new { reason = Superseded }, ct);
            return;
        }
        if (asked is not null && actionId is not null && RefusesPress?.Invoke(asked, actionId, CallerIdentity.Of(client, request)) is { } notFromHere)
        {
            await RefuseAsync(client, request, notFromHere, new { reason = "local-window-only" }, ct);
            return;
        }
        var outcome = asked is null || actionId is null ? null : Carry(asked, actionId);
        if (outcome?.Refused is { } why)
        {
            await RefuseAsync(client, request, why, new { reason = "not-done" }, ct);
            return;
        }
        if (id is null || actionId is null
            || Store.Press(id, actionId, outcome?.Said, outcome is null && seen is null ? null : asked) is not { Pressed: not null } updated)
        {
            await RefuseAsync(client, request, "No such notice or action", new { reason = "not-found" }, ct);
            return;
        }
        try { Pressed?.Invoke(updated); }
        catch (Exception ex) { ServerLog.Log($"post {id}: press handler failed ({ex.GetType().Name})"); }
        // Reported back to the poster: as an event under its thread, and to whoever waits on it.
        Delivery.Pressed(updated, actionId);
        // Its terminal may have ended since the check above: a press nobody heard is not reported as delivered.
        if (Unheard(updated))
        {
            var unheard = NobodyHears(updated);
            await RefuseAsync(client, request, unheard.Message!, unheard.Data!, ct);
            return;
        }
        await client.ReplyAsync(request, new { delivered = true, id, actionId, said = updated.Pressed.Said }, ct);

        PressOutcome? Carry(Post post, string action)
        {
            try { return Carries?.Invoke(post, action); }
            catch (Exception ex)
            {
                ServerLog.Log($"post {post.Id}: press failed ({ex.GetType().Name})");
                return PressOutcome.Refuse($"This could not be done ({ex.GetType().Name}). The session server's log has the time and the notice.");
            }
        }
        bool Unheard(Post n) => !Store.Hears(n) && n.Actions.Any(a => a.Id == actionId && PostStore.TellsPoster(n, a));
    }

    // ---- the poster's -------------------------------------------------------------------------------

    private async Task HandleWithdraw(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        var owner = NoticeOwner.Of(request, out var validOwner);
        if (!validOwner) { await RefuseAsync(client, request, BadOwnerMessage, new { reason = "bad-owner" }, ct); return; }
        // Either proof will do: the terminal it runs in, or the owner's secret (a timer's run has no terminal).
        var pid = caller.ProcessId;
        if (pid is null && owner is null)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }
        var id = request.GetStringParam("id");
        var key = request.GetStringParam("key");
        Func<IReadOnlyList<Post>> named;
        // A question `bctl notice post` asked through the Program Question Protocol is known to its poster by the round's id and key.
        if (id is not null) named = () => Store.Get(id) is { } one ? [one] : MyRounds(r => r.RoundId == id);
        else if (key is not null)
        {
            // Where the key is looked up. A host notice (`notice post --scope host`) is filed under the host's queue,
            // not under the project the poster stands in, so a lookup of the project alone never found it (#437).
            // Named: --scope host is the host's queue alone, --project that project alone. Unnamed: the caller's
            // project AND the host's queue, since the key is the caller's own either way (the filter below takes
            // only its own posts); a caller standing in no project still reaches its host notices.
            var reference = request.GetStringParam("project");
            var scope = request.GetStringParam("scope");
            if (scope is not null && scope != "project" && scope != Post.HostScope)
            { await BadAsync(client, request, "scope is project or host", ct); return; }
            if (scope == Post.HostScope && reference is not null)
            { await BadAsync(client, request, "A host notice names no project", ct); return; }
            var keys = new List<string>(2);
            if (scope != Post.HostScope)
            {
                var project = ResolveProject(reference, request.GetStringParam("cwd"), pid is null ? null : DescribeProcess(pid)?.LaunchCwd);
                if (project.Key is not null) keys.Add(project.Key);
                else if (reference is not null || scope == "project")
                {
                    await RefuseAsync(client, request, project.Message!, new { reason = project.Reason }, ct);
                    return;
                }
            }
            if (scope == Post.HostScope || (scope is null && reference is null)) keys.Add(Post.HostProjectKey);
            var rounds = scope is null && reference is null;
            named = () => [.. keys.SelectMany(k => Store.List(k)).Where(n => n.Key == key), .. rounds ? MyRounds(r => r.Key == key) : []];
        }
        else { await BadAsync(client, request, "id or key is required", ct); return; }
        // Only its own, in the queue: a terminal takes down what it posted, never another's. A surface's post goes
        // with its surface (surface.close), not here.
        bool Owns(Post n) => NoticeOwner.Owns(n, pid, owner);
        IReadOnlyList<Post> MyRounds(Func<PostRound, bool> match) =>
            pid is null ? [] : Store.List(filter: n => n.Round is { } r && n.From.ProcessId == pid && match(r));
        var ids = named().Select(n => n.Id).ToArray();
        var removed = ids.Length == 0 ? [] : Store.Dismiss(ids, null, n => Owns(n) && n.Surface is null && IsOpen(n), "withdrawn");
        foreach (var r in removed)
        {
            // The answer waits for the process that asked, which need not be the one that takes the question back.
            if (r.From.ProcessId is { } asker) Delivery.Settle(asker, r.AnswerThread);
            CancelWaiters(r.Id, Post.Withdrawn);
            // An answer the poster never collected goes with the question it took back: no wait takes it now. Its message
            // stays, saying the card was taken back (AnswerMail).
            Drain(r, keepMail: true);
        }
        // Read again: what kept it from being withdrawn is how it stands now, not when it was looked up.
        await client.ReplyAsync(request, new { withdrawn = removed.Count, reason = removed.Count > 0 ? null : NotWithdrawn(named(), Owns) }, ct);
    }

    /// <summary>
    /// Why a withdraw took nothing back, for a caller that would else take a 0 for done: <c>none</c> (no such notice, or the user
    /// cleared one that only informed), <c>not-yours</c>, <c>surface</c> (it goes with its surface, <c>surface.close</c>) or
    /// <c>already-closed</c>. One still in the queue is told before a closed one: that is the one the user still sees.
    /// </summary>
    private static string NotWithdrawn(IReadOnlyList<Post> named, Func<Post, bool> owns)
    {
        if (named.Count == 0) return "none";
        var open = named.Where(IsOpen).ToList();
        if (open.Any(n => !owns(n))) return "not-yours";
        return open.Count > 0 ? "surface" : "already-closed";
    }

    /// <summary>Still there to take back; a round that was answered is over, though the user can still read it.</summary>
    private static bool IsOpen(Post n) => n.InQueue && (n.Round is null || !RoundState.IsClosed(n));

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
        // A round's own id (q_…) is waited on through its protocol, which says nothing of another terminal's; that it ended is said here.
        if (id is null || (Store.Get(id) ?? Store.List(filter: p => p.Round?.RoundId == id && p.From.ProcessId != pid).FirstOrDefault()) is not { } post)
        {
            await RefuseAsync(client, request, "No such notice", new { reason = "not-found" }, ct);
            return;
        }
        if (post.From.ProcessId != pid)
        {
            // How it ended, so that whoever waits for it stops; never what was answered.
            var ended = WasReplaced(post) ? Replaced : post.Answer is not null ? Post.Answered : post.Pressed is not null ? "pressed" : EndOf(post);
            await RefuseAsync(client, request, ended is null ? "That notice is another terminal's, and still open"
                : $"That notice is another terminal's. {Ended(ended)}", new { reason = ended ?? "not-yours", yours = false }, ct);
            return;
        }
        var timeout = request.GetParam("timeoutMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetDouble(out var ms) && ms >= 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxWait.TotalMilliseconds)) : MaxWait;
        if (Outcome(post) is { } already)
        {
            await GiveAsync(client, request, post, already, null, ct);
            return;
        }
        if (EndOf(post) is not null)
        {
            await GiveAsync(client, request, post, null, null, ct);
            return;
        }
        var tcs = new TaskCompletionSource<WaitEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = _waiters.GetOrAdd(id, _ => []);
        lock (list) list.Add(tcs);
        // Waiting on the user's answer is waiting on the user: the terminal or chat says so (needs-input), as it does while
        // it waits on one of its surfaces.
        // Not while the user has put it off.
        var endUserWait = InboxRule.IsQuestion(post) && !Store.IsPutOff(pid, post.AnswerThread) ? WaitOnUser?.Invoke(pid, post.AnswerThread, post.Title ?? post.Summary ?? "a notice", client.ReadLoopOver) : null;
        if (endUserWait is not null && Store.IsPutOff(pid, post.AnswerThread)) Delivery.Settle(pid, post.AnswerThread);
        var answered = false;
        try
        {
            // What landed between the read above and the waiter's registration.
            if (EndedMeanwhile() is { } over) tcs.TrySetResult(over);
            WaitEnd end;
            try { end = await tcs.Task.WaitAsync(timeout, ct); }
            catch (TimeoutException)
            {
                // No answer is left to this wait from here on; one that was, until now, is on the post already.
                Leave();
                if (EndedMeanwhile() is not { } late)
                {
                    // Still waiting on the user, who may have put it off: the poster can say so, or go on with something else until then.
                    await client.ReplyAsync(request, new { timedOut = true, snoozedUntil = Store.Get(id) is { } open ? Store.SnoozedUntil(open) : null }, ct);
                    return;
                }
                end = late;
            }
            if (end.Settled is not { } settled)
            {
                await RefuseAsync(client, request, Ended(end.Reason!), new { reason = end.Reason }, ct);
                return;
            }
            var reply = Outcome(settled);
            answered = reply is not null;
            await GiveAsync(client, request, settled, reply, Leave, ct);
        }
        finally
        {
            Leave();
            endUserWait?.Invoke(answered);
        }

        void Leave() { lock (list) list.Remove(tcs); }

        bool WasReplaced(Post n) => n.From.ProcessId != pid && n.AskedBefore?.Contains(pid) == true;

        WaitEnd? EndedMeanwhile() => Store.Get(id) switch
        {
            null => new(null, Post.Dismissed),
            { } n when WasReplaced(n) => new(null, Replaced),
            { } n when Outcome(n) is not null || EndOf(n) is not null => new(n),
            _ => null,
        };
    }

    /// <summary>What ends a wait: the post as it was settled, or why there is nothing more to wait for on it.</summary>
    private readonly record struct WaitEnd(Post? Settled, string? Reason = null);

    /// <summary>Another run asked again under the same key: what the one before asked is no longer asked.</summary>
    private const string Replaced = "replaced";

    /// <summary>A notice (never a question that waits) that left to make room.</summary>
    private const string OverCap = "over-cap";

    /// <summary>
    /// How a post ended without the user acting on it: <c>dismissed</c>, <c>withdrawn</c> or <c>poster-gone</c>
    /// (a round also <c>expired</c>), or how an errand ended; null while it can still be acted on. A question only: what informs is waited on for nothing.
    /// </summary>
    private static string? EndOf(Post n) =>
        n.Errand is { State: not PostErrand.Waiting } over ? over.State
        : PostStore.ErrandWasDone(n) ? PostStore.ErrandDoneReason
        : n.Round is not null && RoundState.Of(n) is var round && round is RoundState.OwnerGone or RoundState.Expired
            ? round == RoundState.Expired ? round : InboxRule.PosterGoneReason
        : n.State == Post.Withdrawn ? Post.Withdrawn
        : n.State == Post.Dismissed || !n.InQueue ? Post.Dismissed
        : InboxRule.WasQuestion(n) && n.Resolved?.Reason == InboxRule.PosterGoneReason ? InboxRule.PosterGoneReason
        : null;

    private static string Ended(string reason) => reason switch
    {
        Post.Withdrawn => "The notice was withdrawn",
        Replaced => "The notice was replaced by a newer one with the same key",
        InboxRule.PosterGoneReason => "The notice was closed unanswered: the terminal that posted it has ended",
        OverCap => "The notice was removed to make room for newer ones",
        RoundState.Expired => "The question's time ran out before it was answered",
        Post.Answered => "The notice was answered",
        PostStore.ErrandDoneReason => "The user did what it was about",
        PostErrand.Failed => "It failed: what it was about was not done",
        PostErrand.RanOut => "Its time ran out before it was done",
        "pressed" => "One of the notice's buttons was pressed",
        _ => "The notice was dismissed",
    };

    /// <summary>
    /// Writes a wait's outcome, or how the notice ended without one (<paramref name="outcome"/> null). What is queued under the post is
    /// taken only when somebody read the reply: a wait outlives the connection that asked (a command line that was stopped, an agent
    /// that gave up), and the answer was then counted as heard and its message withdrawn, though it reached nobody. It is mailed instead, as with no wait, once this
    /// one no longer counts as open (<paramref name="leave"/>). Model: tests/Statewalk/models/checked/answer-after-the-wait.kdl.
    /// </summary>
    private async Task GiveAsync(ServerClient client, JsonRpcRequest request, Post post, object? outcome,
        Action? leave, CancellationToken ct)
    {
        // Asked before the write: a client that has read its reply may close at once.
        var heard = client.IsLiveHolder;
        // Before the write too: whoever reads the reply and then its mail is not told the same thing twice.
        var given = heard && post.Surface is null && post.From.ProcessId is { } asker ? Delivery.Surfaces.Giving(asker, post.AnswerThread) : null;
        try
        {
            if (heard && outcome is null)
            {
                var reason = EndOf(post) ?? Post.Dismissed;
                await RefuseAsync(client, request, Ended(reason), new { reason }, ct);
            }
            else if (heard) await client.ReplyAsync(request, outcome!, ct);
        }
        catch { heard = false; throw; }
        finally
        {
            if (heard && !client.IsFaulted)
            {
                given?.Heard();
                Drain(post);
            }
            else
            {
                leave?.Invoke();
                given?.Lost();
                if (post.From.ProcessId is { } owner) Delivery.Surfaces.NotHeard(owner, post.AnswerThread);
            }
        }
    }

    /// <summary>
    /// What a wait returns for a post the user has acted on — its answer, else the action pressed, or that an errand was done — or null while there is
    /// neither. <see cref="GiveAsync"/> then takes what is queued for it, so a post that is not a surface's is heard once.
    /// </summary>
    private static object? Outcome(Post n) =>
        n.Answer is { } a ? new { actionId = a.ActionId ?? "answer", answer = PostAsks.AnswerWire(n, a), at = a.At }
        : n.Pressed is { } p ? new { actionId = p.ActionId, at = p.At }
        : PostStore.ErrandWasDone(n) ? new { actionId = PostStore.ErrandDoneReason, at = n.Resolved!.At }
        : null;

    /// <summary>Takes back what is queued under a post's thread, unread, once its poster was told the outcome: never a surface's, which its emitter reads itself.</summary>
    /// <summary>Whether a round's own wait is open on a post (<c>ProgramQuestionService</c>).</summary>
    internal Func<string, bool>? RoundWaited { get; set; }

    /// <summary>Whether a <c>notice.waitAction</c>, or a round's own wait, is open on post <paramref name="id"/> now.</summary>
    internal bool IsWaitedOn(string id)
    {
        if (RoundWaited?.Invoke(id) == true) return true;
        if (!_waiters.TryGetValue(id, out var list)) return false;
        lock (list) return list.Count > 0;
    }

    private void Drain(Post n, bool keepMail = false)
    {
        if (n.Surface is null && n.From.ProcessId is { } owner) Delivery.Surfaces.Drain(owner, n.AnswerThread, keepMail);
    }

    /// <summary>Hands an acted-on (or closed) post to whoever waits on it.</summary>
    private void Wake(Post n)
    {
        if (!_waiters.TryRemove(n.Id, out var waiting)) return;
        lock (waiting) foreach (var w in waiting) w.TrySetResult(new(n));
    }

    private void CancelWaiters(string id, string reason)
    {
        if (!_waiters.TryRemove(id, out var waiting)) return;
        lock (waiting) foreach (var w in waiting) w.TrySetResult(new(null, reason));
    }
}
