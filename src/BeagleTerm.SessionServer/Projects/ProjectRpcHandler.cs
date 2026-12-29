using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// <c>project.*</c> — this host's projects (<see cref="ProjectRegistry"/>), and the repository
/// identity of any path on it.
///
/// <list type="bullet">
/// <item><c>project.identify {paths}</c> → <c>{identities}</c>: what repository each path is in now,
/// read here (capability plane: the host that owns the path decides), through the daemon's shared
/// 60s cache. The window asks this for every terminal whose launch path no shell has described — a
/// restored tile, an agent, a task — which used to stay "Unknown repository" because nothing ever
/// asked. Each answer is recorded as something opened there.</item>
/// <item><c>project.list {subscribe?, window?}</c> → <c>{projects, daemonInstanceId}</c>; a subscriber
/// then hears <c>project.changed {project}</c> and <c>project.removed {key, reason}</c>. Every project is sent, each with
/// <c>offered</c>: whether a list or picker shows it (<see cref="ProjectOffer"/>).</item>
/// <item><c>project.pin {key | path, pinned}</c> and <c>project.forget {key}</c>: the user's, so a
/// window's only.</item>
/// <item><c>project.config {path, askAgain?}</c> → the repository's BeagleTerm config
/// (<see cref="ProjectConfigService"/>): files, hash, trust, errors, recognizers, reserved sections.
/// Anyone may read it; asking raises the trust notice for a config nobody has answered for.
/// <c>askAgain</c> forgets this host's answer for the repository first, so the question is posted
/// again — the only way back from Ignore short of changing the files. It never trusts: that is the
/// notice's Trust button, a window's act.</item>
/// </list>
/// </summary>
internal sealed class ProjectRpcHandler : RpcHandlerBase
{
    /// <summary>How long a list waits for the registry to look again.</summary>
    internal static readonly TimeSpan ReviewWait = TimeSpan.FromSeconds(2);
    internal const int MaxPaths = 64;
    internal const int MaxPathChars = 4096;
    internal const int MaxKeyChars = 4200;

    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();

    internal ProjectRegistry Registry { get; }

    /// <summary>The repository a directory is in (the daemon's shared cache when wired). Never throws.</summary>
    internal Func<string?, RepoIdentity> ResolveRepo { get; set; } = SafeResolve;

    /// <summary>Project-scoped tool config (<c>&lt;repo&gt;/.beagleterm</c>); null answers <c>project.config</c> with none.</summary>
    internal ProjectConfigService? Config { get; set; }

    public ProjectRpcHandler(ProjectRegistry? registry = null)
    {
        Registry = registry ?? new ProjectRegistry(null);
        // As it stands when it is said: another client may have changed or forgotten it since.
        Registry.Changed = e => Announcements.Say(() =>
        {
            if (Registry.Get(e.Key) is { } now) Broadcast("project.changed", new { project = Registry.Wire(now) });
        });
        Registry.Removed = (key, reason) => Announcements.Say(() =>
        {
            if (Registry.Get(key) is null) Broadcast("project.removed", new { key, reason });
        });
        Register("project.identify", RpcWork.Plumbing, HandleIdentify);
        Register("project.list", RpcWork.Plumbing, HandleList);
        Register("project.pin", RpcWork.Plumbing, HandlePin);
        Register("project.forget", RpcWork.Plumbing, HandleForget);
        Register("project.config", RpcWork.Plumbing, HandleConfig);
    }

    private static RepoIdentity SafeResolve(string? cwd)
    {
        try { return Capabilities.RepoIdentityResolver.Resolve(cwd); }
        catch (Exception) { return RepoIdentity.Failed; }
    }

    /// <summary>
    /// Something was opened in <paramref name="path"/> (a spawn) or a shell reported it: record its
    /// project. Never throws — recording is bookkeeping and must not fail the work it describes.
    /// </summary>
    internal void Observe(string? path, RepoIdentity identity, bool opened)
    {
        try { Registry.Record(path, identity, opened); }
        catch (Exception ex) { ServerLog.Log($"project registry: record failed ({ex.GetType().Name})"); }
        // Something opened in a repository: a config there nobody has answered for asks now.
        if (opened) Config?.Observe(path, identity);
    }

    internal void CleanupClient(string clientId) => _subscribers.TryRemove(clientId, out _);

    internal int SubscriberCountForTest => _subscribers.Count;

    internal Announcements Announcements { get; } = new("projects");

    private void Broadcast(string method, object payload)
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);

    private static bool IsCleanPath(string? p) => p is { Length: > 0 and <= MaxPathChars } && !p.Contains('\0');

    private async Task HandleIdentify(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetParam("paths") is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() is 0 or > MaxPaths)
        {
            await RefuseAsync(client, request, $"Between 1 and {MaxPaths} paths are required", "bad-request", ct);
            return;
        }
        var paths = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            var p = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            if (!IsCleanPath(p))
            {
                await RefuseAsync(client, request, "A path is invalid", "bad-request", ct);
                return;
            }
            paths.Add(p!);
        }
        var identities = new List<object>(paths.Count);
        foreach (var path in paths)
        {
            RepoIdentity id;
            try { id = ResolveRepo(path); }
            catch (Exception) { id = RepoIdentity.Failed; }
            Observe(path, id, opened: true);
            identities.Add(new { path, repo = id, projectKey = ProjectRegistry.KeyOf(id, path) });
        }
        await client.ReplyAsync(request, new { identities }, ct);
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
        // What is worth offering now; a disk that takes longer answers with project.changed.
        try { await Registry.ReviewIfDue().WaitAsync(ReviewWait, ct); }
        catch (TimeoutException) { }
        await client.ReplyAsync(request, new
        {
            projects = Registry.List().Select(Registry.Wire).ToArray(),
            persistent = Registry.IsPersistent,
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    private async Task HandlePin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (!client.IsWindow)
        {
            await RefuseAsync(client, request, "Only the user's window can do that", "window-only", ct);
            return;
        }
        var pinned = request.GetParam("pinned") is not { ValueKind: JsonValueKind.False };
        var key = request.GetStringParam("key");
        var path = request.GetStringParam("path");
        if (key is { Length: > MaxKeyChars } || (key is null && !IsCleanPath(path)))
        {
            await RefuseAsync(client, request, "A project key or a path is required", "bad-request", ct);
            return;
        }
        // A path: the project it is in now, recorded if this host has not seen it (pinning a folder is
        // opening it), so "Pin the current folder" needs no identity from the window.
        if (key is null)
        {
            RepoIdentity id;
            try { id = ResolveRepo(path); }
            catch (Exception) { id = RepoIdentity.Failed; }
            key = ProjectRegistry.KeyOf(id, path);
            if (key is not null && Registry.Get(key) is null) Registry.Record(path, id, opened: true);
        }
        if (key is null || Registry.SetPinned(key, pinned) is not { } entry)
        {
            await RefuseAsync(client, request, "No such project", "not-found", ct);
            return;
        }
        await client.ReplyAsync(request, new { project = Registry.Wire(entry) }, ct);
    }

    /// <summary>The pin the user set or took off while this host was away (<see cref="DeliveryKinds.ProjectPin"/>), as <see cref="HandlePin"/> does it.</summary>
    internal MessageRpcHandler.SettingResult PinIf(string key, IReadOnlyList<string> seen, string value)
    {
        if (Registry.Get(key) is not { } entry) return new(MessageRpcHandler.SettingState.NotFound);
        var now = entry.Pinned ? "true" : "false";
        if (now != value && !seen.Contains(now)) return new(MessageRpcHandler.SettingState.Changed, now);
        return new(Registry.SetPinned(key, value == "true") is null ? MessageRpcHandler.SettingState.NotFound : MessageRpcHandler.SettingState.Applied);
    }

    private async Task HandleForget(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (!client.IsWindow)
        {
            await RefuseAsync(client, request, "Only the user's window can do that", "window-only", ct);
            return;
        }
        var key = request.GetStringParam("key");
        if (key is not { Length: > 0 and <= MaxKeyChars })
        {
            await RefuseAsync(client, request, "A project key is required", "bad-request", ct);
            return;
        }
        if (!Registry.Forget(key))
        {
            await RefuseAsync(client, request, "No such project", "not-found", ct);
            return;
        }
        await client.ReplyAsync(request, new { forgotten = true, key }, ct);
    }

    private async Task HandleConfig(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var path = request.GetStringParam("path");
        if (!IsCleanPath(path) || !Path.IsPathRooted(path))
        {
            await RefuseAsync(client, request, "An absolute path in the repository is required", "bad-request", ct);
            return;
        }
        RepoIdentity id;
        try { id = ResolveRepo(path); }
        catch (Exception) { id = RepoIdentity.Failed; }
        var user = Config?.UserConfig();
        if (Config is null || id.State != RepoIdentityStates.Repo || string.IsNullOrEmpty(id.Root))
        {
            await client.ReplyAsync(request, new
            {
                path,
                repoRoot = (string?)null,
                trust = ProjectConfigService.TrustNone,
                reason = Config is null ? "unavailable" : id.State == RepoIdentityStates.Error ? "unreadable" : "no-repo",
                user = user?.Wire(),
                effective = Effective(null, user),
            }, ct);
            return;
        }
        if (request.GetParam("askAgain") is { ValueKind: JsonValueKind.True }) Config.ForgetAnswer(id.Root);
        var view = Config.ForIdentity(path, id, ask: true)!;
        await client.ReplyAsync(request, new
        {
            path,
            config = view.Wire(),
            repoRoot = view.Root,
            trust = view.Trust,
            user = user?.Wire(),
            effective = Effective(view, user),
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    /// <summary>
    /// The recognizers that apply here, in the order they are tried (project when trusted, then user); the built-in
    /// table follows them. The same list <see cref="ProjectConfigService.RecognizersFor"/> gives the check tracker.
    /// </summary>
    private static object[] Effective(ProjectConfigView? project, ProjectConfigView? user) =>
        [.. (project is { Applies: true } ? project.Parsed.Recognizers.Select(r => r.Wire("project")) : []),
         .. (user is { Applies: true } ? user.Parsed.Recognizers.Select(r => r.Wire("user")) : [])];
}
