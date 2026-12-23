using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The worktrack adapter (DESIGN.md §8.2), over worktrack's own MCP server (<c>worktrack mcp</c>, the program installed on
/// the user's machines, with the login it already has), never its database. Its lease model, as worktrack implements it:
///
/// <list type="bullet">
/// <item><b>Ready</b> is <c>task_search {workspace, status: [todo]}</c>. The search does not say what blocks a task; a claim
/// does, and a task refused for that is left out of the pulls for <see cref="NotReadyFor"/>.</item>
/// <item><b>Claim</b> is <c>task_claim {workspace, id}</c>: that task or a refusal with the reason. It moves to <c>doing</c>
/// under a lease of the workspace's <c>leaseTtl</c>, held by the MCP <b>session</b> that claimed it. worktrack releases a
/// session's leases when it ends, so this adapter keeps ONE session open for the daemon's life
/// (<see cref="McpStdioClient"/>).</item>
/// <item><b>Renew</b> is <c>task_heartbeat {id}</c>, every <c>heartbeatInterval</c>. A session that does not hold the lease (a
/// daemon restart, a lapse) is refused; claiming the task again takes it back when nobody else has it.</item>
/// <item><b>Complete</b> moves the task to <c>done</c> and releases the lease. worktrack refuses that while the task's workflow
/// is unfinished; such a task becomes <c>blocked</c> with a comment saying why, so that no run takes it again. A task the
/// agent moved itself is left as the agent set it.</item>
/// <item><b>Release</b> moves it back to <c>todo</c>, releases the lease and says why in a comment.</item>
/// </list>
/// </summary>
internal sealed class WorktrackSource : IBacklogSource, IDisposable
{
    public const string KindName = "worktrack";
    internal const int PullLimit = BacklogSources.MaxImportPerPull;
    private const int PageSize = 100;

    /// <summary>Pages one pull reads at most; a workspace with more ready tasks is reported as not read whole.</summary>
    internal const int MaxPages = 10;

    /// <summary>How long a task worktrack would not hand out yet (an open blocker, open children) is left out of the pulls.</summary>
    internal static readonly TimeSpan NotReadyFor = TimeSpan.FromMinutes(10);

    /// <summary>Refusals of a claim that mean this task is not to be worked now: skip the item.</summary>
    private static readonly Dictionary<string, string> TakenCodes = new(StringComparer.Ordinal)
    {
        ["leased"] = "someone else holds it",
        ["task_closed"] = "it is closed",
        ["not_in_workspace"] = "it is not in this workspace",
        ["task_in_backlog"] = "it is back in worktrack's own backlog",
        ["tags_mismatch"] = "its tags changed",
        ["blocked"] = "another task blocks it",
        ["open_children"] = "it has open child tasks",
        ["waiting"] = "it waits for an answer",
        ["cancel_pending"] = "it is being cancelled",
        ["not_claimable"] = "worktrack does not hand it out now",
    };

    /// <summary>Those of them that pass without the task itself changing.</summary>
    private static readonly HashSet<string> NotReadyCodes = new(StringComparer.Ordinal)
    {
        "blocked", "open_children", "waiting", "cancel_pending", "not_claimable",
    };

    /// <summary>What a program or server too old to claim a chosen task answers.</summary>
    private static readonly HashSet<string> TooOldCodes = new(StringComparer.Ordinal)
    {
        "claim_by_id_unsupported", "unknown_argument", "unknown_field",
    };

    /// <summary>Refusals that mean this session does not hold the lease.</summary>
    private static readonly HashSet<string> LostCodes = new(StringComparer.Ordinal)
    {
        "not_held", "lease_expired", "lease_released", "stale_epoch",
    };

    private readonly IMcpToolCaller _mcp;
    private readonly Func<string?> _defaultWebBase;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (TimeSpan Renew, DateTime At)> _policy = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _notReadyUntil = new(StringComparer.Ordinal);

    /// <param name="mcp">The worktrack MCP session; null: <c>worktrack mcp</c> on this host.</param>
    /// <param name="defaultWebBase">The worktrack web UI's base URL for links when a source names none.</param>
    public WorktrackSource(IMcpToolCaller? mcp = null, Func<string?>? defaultWebBase = null, TimeProvider? time = null)
    {
        _mcp = mcp ?? new McpStdioClient(StartInfo, KindName);
        _defaultWebBase = defaultWebBase ?? WebBaseFromConfig;
        _time = time ?? TimeProvider.System;
    }

    public string Kind => KindName;

    public IReadOnlyList<SourceSetting> Settings { get; } =
    [
        new("workspace", true, "the worktrack workspace whose ready tasks this project runs"),
        new("tag", false, "only tasks carrying every one of these tags (comma-separated)"),
        new("web", false, "the worktrack web UI's address, for links (default: the server this machine's worktrack uses)"),
    ];

    private static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "worktrack2");

    /// <summary>
    /// <c>worktrack mcp</c> (<c>BEAGLE_WORKTRACK_MCP</c> names another program), under the name <c>beagleterm</c>. The program
    /// reads its own login: only the PATH of the machine's token file is passed on, and only when nothing names one yet.
    /// </summary>
    internal static ProcessStartInfo StartInfo()
    {
        var command = Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_MCP") is { Length: > 0 } configured ? configured : "worktrack";
        var info = new ProcessStartInfo(AgentExecutableResolver.Resolve(command));
        info.ArgumentList.Add("mcp");
        info.ArgumentList.Add("--author");
        info.ArgumentList.Add("beagleterm");
        var token = Path.Combine(ConfigDirectory, "token");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WORKTRACK_TOKEN_FILE")) && File.Exists(token))
            info.Environment["WORKTRACK_TOKEN_FILE"] = token;
        return info;
    }

    /// <summary>The server in worktrack's own <c>host.kdl</c> (<c>server "https://…"</c>), which serves its web UI. Null when there is none.</summary>
    internal static string? WebBaseFromConfig()
    {
        try
        {
            var info = new FileInfo(Path.Combine(ConfigDirectory, "host.kdl"));
            return !info.Exists || info.Length > 256 * 1024 ? null : WebBaseIn(File.ReadLines(info.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? WebBaseIn(IEnumerable<string> hostConfig)
    {
        foreach (var line in hostConfig)
        {
            var parts = line.Trim().Split('"');
            if (parts.Length >= 3 && parts[0].TrimEnd() == "server") return parts[1];
        }
        return null;
    }

    public string? CheckSettings(IReadOnlyDictionary<string, string> settings)
    {
        var workspace = settings.GetValueOrDefault("workspace") ?? "";
        if (workspace.Length is 0 or > 128 || workspace.Contains('/') || workspace.Contains('\\'))
            return "A worktrack workspace name is 1-128 characters with no / or \\";
        if (settings.GetValueOrDefault("tag") is { } tags)
        {
            var list = Tags(tags);
            if (list.Count is 0 or > 5 || list.Any(t => t.Length > 64 || !t.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')))
                return "Tags are up to 5 of A-Z a-z 0-9 - _ . :, comma-separated";
        }
        if (settings.GetValueOrDefault("web") is { } web
            && (!Uri.TryCreate(web, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")))
            return "The web address must be an http(s) URL";
        return null;
    }

    private static List<string> Tags(string csv) =>
        csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string Workspace(BacklogSourceConfig source) => source.Setting("workspace")!;

    private Task<McpToolResult> CallAsync(string tool, object args, CancellationToken ct) => _mcp.CallToolAsync(tool, args, ct);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- pull -------------------------------------------------------------------------------------------------------

    public async Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        var tags = source.Setting("tag") is { } csv ? Tags(csv) : [];
        var ready = new List<SourceItem>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var args = new Dictionary<string, object?>
            {
                ["workspace"] = Workspace(source), ["status"] = new[] { "todo" }, ["limit"] = PageSize,
            };
            if (tags.Count > 0) args["tag"] = tags[0]; // the search takes one; the others are matched below
            if (after is not null) args["after"] = after;
            var r = await CallAsync("task_search", args, ct).ConfigureAwait(false);
            if (r.IsError || r.Body is not { ValueKind: JsonValueKind.Object } body
                || !body.TryGetProperty("tasks", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new SourceUnreachableException($"worktrack refused the search: {Short(r.Reason)}");
            foreach (var row in rows.EnumerateArray())
            {
                if (Str(row, "id") is not { } id || !HasTags(row, tags) || IsNotReady(id)) continue;
                var title = Str(row, "title") ?? id;
                var url = TaskUrl(source, id);
                ready.Add(new SourceItem(id, title, PromptOf(source, id, title, Str(row, "body"), url), url, PriorityOf(Str(row, "priority"))));
            }
            after = Str(body, "next");
            if (after is null) break;
        }
        // worktrack answers in id order, which is age; the most urgent are the ones to import when there is not room for all.
        var items = ready.OrderByDescending(i => BacklogPriority.Weight(i.Priority)).Take(PullLimit).ToList();
        return new SourcePull(items, Complete: after is null && ready.Count <= PullLimit);
    }

    private static bool HasTags(JsonElement row, List<string> wanted)
    {
        if (wanted.Count == 0) return true;
        if (!row.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array) return false;
        var has = tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToHashSet(StringComparer.Ordinal);
        return wanted.All(has.Contains);
    }

    private bool IsNotReady(string id)
    {
        if (!_notReadyUntil.TryGetValue(id, out var until)) return false;
        if (until > Now) return true;
        _notReadyUntil.TryRemove(id, out _);
        return false;
    }

    internal string? TaskUrl(BacklogSourceConfig source, string id)
    {
        var baseUrl = source.Setting("web") ?? _defaultWebBase();
        if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        return $"{baseUrl.TrimEnd('/')}/ui/t/{Uri.EscapeDataString(id)}";
    }

    private static string PromptOf(BacklogSourceConfig source, string id, string title, string? body, string? url)
    {
        var footer = $"\n\nWorktrack task {id} in workspace {Workspace(source)}{(url is null ? "" : ": " + url)}";
        var room = BacklogRpcHandler.MaxPromptChars - footer.Length - title.Length - 2;
        var text = (body ?? "").Trim();
        if (text.Length > room) text = text[..Math.Max(0, room - 1)] + "…";
        return text.Length > 0 ? $"{title}\n\n{text}{footer}" : $"{title}{footer}";
    }

    /// <summary>worktrack's priorities (critical, high, medium, low, none) as the backlog's.</summary>
    internal static string PriorityOf(string? p) => p switch
    {
        "critical" => BacklogPriority.Urgent,
        "high" => BacklogPriority.High,
        "low" => BacklogPriority.Low,
        _ => BacklogPriority.Normal,
    };

    // ---- claim and renew ------------------------------------------------------------------------------------------

    public async Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        var claim = await TakeAsync(source, reference, ct).ConfigureAwait(false);
        if (claim is SourceClaim.Claimed)
            await CommentAsync(reference, $"BeagleTerm started this as an agent session ({holder}).", ct).ConfigureAwait(false);
        return claim;
    }

    /// <summary>Takes the lease on exactly this task, or says why not.</summary>
    private async Task<SourceClaim> TakeAsync(BacklogSourceConfig source, string reference, CancellationToken ct)
    {
        McpToolResult r;
        try
        {
            r = await CallAsync("task_claim", new { workspace = Workspace(source), id = reference }, ct).ConfigureAwait(false);
        }
        catch (SourceUnreachableException ex) { return new SourceClaim.Unreachable(ex.Message); }
        if (r.IsError)
        {
            var code = r.Code;
            if (TooOldCodes.Contains(code)) return TooOld;
            if (!TakenCodes.TryGetValue(code, out var why)) return new SourceClaim.Unreachable($"worktrack refused the claim: {Short(r.Reason)}");
            if (NotReadyCodes.Contains(code)) _notReadyUntil[reference] = Now + NotReadyFor;
            return new SourceClaim.Taken(why);
        }
        if (r.Body is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("lease", out var lease))
            return new SourceClaim.Unreachable("worktrack answered the claim without a lease");
        if (Str(lease, "taskId") is { } got && got != reference)
        {
            // Never another task than the one asked for: this run's prompt is not about it.
            await ReleaseLeaseAsync(got, ct).ConfigureAwait(false);
            return TooOld;
        }
        return new SourceClaim.Claimed(new SourceLease(null, Date(lease, "expiresAt"), await RenewEveryAsync(source, ct).ConfigureAwait(false)));
    }

    private static SourceClaim.Unreachable TooOld => new("this worktrack cannot claim a chosen task yet; update it");

    public async Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        McpToolResult r;
        try
        {
            r = await CallAsync("task_heartbeat", new { id = reference }, ct).ConfigureAwait(false);
        }
        catch (SourceUnreachableException ex) { return new SourceRenewal.Unreachable(ex.Message); }
        if (!r.IsError)
            return new SourceRenewal.Renewed(new SourceLease(null, r.Body is { } b ? Date(b, "expiresAt") : null,
                await RenewEveryAsync(source, ct).ConfigureAwait(false)));
        if (!LostCodes.Contains(r.Code)) return new SourceRenewal.Unreachable($"worktrack refused the renewal: {Short(r.Reason)}");
        // Lost with an earlier session (a restart) or lapsed. A task still being worked is taken back if nobody else has it; one
        // the agent moved on (done, blocked, back to todo) is not, which a claim would undo.
        try
        {
            var task = await ReadAsync(reference, ct).ConfigureAwait(false);
            if (task.Status != "doing") return new SourceRenewal.Lost($"it is {task.Status}");
        }
        catch (SourceUnreachableException ex) { return new SourceRenewal.Unreachable(ex.Message); }
        return await TakeAsync(source, reference, ct).ConfigureAwait(false) switch
        {
            SourceClaim.Claimed c => new SourceRenewal.Renewed(c.Lease),
            SourceClaim.Taken t => new SourceRenewal.Lost(t.Why),
            SourceClaim.Unreachable u => new SourceRenewal.Unreachable(u.Why),
            _ => new SourceRenewal.Unreachable("no answer"),
        };
    }

    /// <summary>How often to renew: the workspace's heartbeat, never past a third of its lease (cached ten minutes).</summary>
    private async Task<TimeSpan> RenewEveryAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        var workspace = Workspace(source);
        if (_policy.TryGetValue(workspace, out var cached) && Now - cached.At < TimeSpan.FromMinutes(10)) return cached.Renew;
        try
        {
            var r = await CallAsync("workspace_list", new { }, ct).ConfigureAwait(false);
            if (!r.IsError && r.Body is { ValueKind: JsonValueKind.Array } all)
            {
                foreach (var w in all.EnumerateArray())
                {
                    if (Str(w, "name") != workspace || Span(Str(w, "leaseTtl")) is not { } ttl) continue;
                    var renew = Span(Str(w, "heartbeatInterval")) is { } beat && beat < ttl / 3 ? beat : ttl / 3;
                    _policy[workspace] = (renew, Now);
                    return renew;
                }
            }
        }
        catch (SourceUnreachableException) { /* the default stands, and the next renewal asks again */ }
        return DefaultRenew;
    }

    /// <summary>Until the workspace's own interval is known: short enough for the shortest lease worktrack is set up with (2 minutes).</summary>
    private static readonly TimeSpan DefaultRenew = TimeSpan.FromSeconds(30);

    /// <summary>worktrack's durations: <c>2m</c>, <c>90s</c>, <c>1h</c>, <c>1d</c>, or <c>00:00:30</c>.</summary>
    internal static TimeSpan? Span(string? text)
    {
        if (text is not { Length: > 1 }) return null;
        TimeSpan? span = null;
        if (text.Contains(':')) span = TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var clock) ? clock : null;
        else if (int.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            span = text[^1] switch
            {
                's' => TimeSpan.FromSeconds(n),
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                'd' => TimeSpan.FromDays(n),
                _ => null,
            };
        return span > TimeSpan.Zero ? span : null;
    }

    // ---- the end ----------------------------------------------------------------------------------------------------

    private sealed record TaskState(string Status, long Version);

    private async Task<TaskState> ReadAsync(string reference, CancellationToken ct)
    {
        var r = await CallAsync("task_get", new { id = reference }, ct).ConfigureAwait(false);
        if (r.IsError || r.Body is not { ValueKind: JsonValueKind.Object } body)
            throw new SourceUnreachableException($"worktrack could not read {reference}: {Short(r.Reason)}");
        var t = body.TryGetProperty("task", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : body;
        return new TaskState(Str(t, "status") ?? "", t.TryGetProperty("version", out var v) && v.TryGetInt64(out var vv) ? vv : 0);
    }

    /// <summary>
    /// The task, read under this session's lease: held already, or taken back after a restart or a lapse; else why it cannot be
    /// taken back. Only a task still <c>doing</c> is taken back; one the agent moved on is answered as it is.
    /// </summary>
    private async Task<(TaskState? Task, string? Why)> HeldAsync(BacklogSourceConfig source, string reference, CancellationToken ct)
    {
        var beat = await CallAsync("task_heartbeat", new { id = reference }, ct).ConfigureAwait(false);
        if (beat.IsError && !LostCodes.Contains(beat.Code))
            throw new SourceUnreachableException($"worktrack refused the renewal: {Short(beat.Reason)}");
        var task = await ReadAsync(reference, ct).ConfigureAwait(false);
        if (!beat.IsError || task.Status != "doing") return (task, null);
        return await TakeAsync(source, reference, ct).ConfigureAwait(false) switch
        {
            SourceClaim.Claimed => (await ReadAsync(reference, ct).ConfigureAwait(false), null),
            SourceClaim.Taken t => (null, t.Why),
            SourceClaim.Unreachable u => throw new SourceUnreachableException(u.Why),
            _ => (null, "no answer"),
        };
    }

    /// <summary>Moves the task, at the version it was read at; read and tried once more when someone wrote to it between.</summary>
    private async Task<McpToolResult> MoveAsync(string reference, TaskState task, string status, CancellationToken ct)
    {
        var moved = await PatchAsync(task.Version).ConfigureAwait(false);
        if (!moved.IsError) return moved;
        var now = await ReadAsync(reference, ct).ConfigureAwait(false);
        return now.Version != task.Version && now.Status == task.Status ? await PatchAsync(now.Version).ConfigureAwait(false) : moved;

        Task<McpToolResult> PatchAsync(long version) =>
            CallAsync("task_update", new { id = reference, expectedVersion = version, patch = new { status } }, ct);
    }

    public async Task<string> CompleteAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        var (task, notHeld) = await HeldAsync(source, reference, ct).ConfigureAwait(false);
        if (task is null) return $"left as it is: {notHeld}";
        if (task.Status != "doing")
        {
            // The agent moved it itself (blocked, done, back to todo): its word stands; only the lease goes.
            await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
            return $"left {task.Status}, as the agent set it";
        }
        var done = await MoveAsync(reference, task, "done", ct).ConfigureAwait(false);
        if (!done.IsError)
        {
            await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
            return "done";
        }
        // worktrack would not close it (an unfinished workflow). Back in todo it would be run again from the start, so it waits.
        var why = Short(done.Reason);
        await CommentAsync(reference,
            $"BeagleTerm: the agent session finished (exit 0), but worktrack would not close the task: {why}. It waits here so that it is not run again.",
            ct).ConfigureAwait(false);
        var waits = await MoveAsync(reference, await ReadAsync(reference, ct).ConfigureAwait(false), "blocked", ct).ConfigureAwait(false);
        await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
        return $"{(waits.IsError ? "left doing" : "blocked")}: worktrack would not close it ({why})";
    }

    public async Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, string holder, string why, CancellationToken ct)
    {
        var (task, notHeld) = await HeldAsync(source, reference, ct).ConfigureAwait(false);
        if (task is null) return $"not held: {notHeld}";
        // The status first: once the lease is gone, a task still doing would be anyone's to take as abandoned.
        var back = task.Status == "doing" ? await MoveAsync(reference, task, "todo", ct).ConfigureAwait(false) : null;
        await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
        if (back is { IsError: true }) throw new SourceUnreachableException($"worktrack refused the release: {Short(back.Reason)}");
        await CommentAsync(reference, $"BeagleTerm gave the task back: {why}.", ct).ConfigureAwait(false);
        return back is null ? $"released, left {task.Status}" : "released, back to todo";
    }

    /// <summary>Lets this session's lease go, when it has one; at worst it lapses by its own expiry.</summary>
    private async Task ReleaseLeaseAsync(string reference, CancellationToken ct)
    {
        try { await CallAsync("task_release", new { id = reference }, ct).ConfigureAwait(false); }
        catch (SourceUnreachableException) { }
    }

    /// <summary>A note on the task; best effort, never fails the act it reports.</summary>
    private async Task CommentAsync(string reference, string body, CancellationToken ct)
    {
        try { await CallAsync("task_comment", new { id = reference, body }, ct).ConfigureAwait(false); }
        catch (SourceUnreachableException) { }
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) =>
        $"\n\n---\nBeagleTerm claimed worktrack task {reference} (workspace {Workspace(source)}) for this session and keeps its lease "
        + "while you run. When you exit, BeagleTerm marks the task done if you exited normally, and gives it back otherwise. "
        + "You can comment on the task or change it through your own worktrack without claiming it.";

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s
            : null;

    private static DateTime? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, out var d) ? d.UtcDateTime : null;

    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 200 ? line : line[..199] + "…";
    }

    public void Dispose() => (_mcp as IDisposable)?.Dispose();
}
