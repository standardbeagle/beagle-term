using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The worktrack adapter (DESIGN.md §8.2), over worktrack's own MCP server (<c>worktrack-mcp</c>, the binary installed on
/// the user's machines), never its database. Its lease model, as worktrack implements it:
///
/// <list type="bullet">
/// <item><b>Ready</b> is <c>task_search {workspace, claimableOnly}</c>: <c>todo</c> tasks, and <c>doing</c> ones whose lease
/// ran out, that nobody holds now.</item>
/// <item><b>Claim</b> is <c>task_claim {id, leaseHolder}</c>: the task moves to <c>doing</c> under a lease of the workspace's
/// <c>leaseTtlSeconds</c>. worktrack records the holder qualified by the MCP <b>session</b> that claimed it
/// (<c>holder#s:&lt;token&gt;</c>) and releases a session's leases when that session ends, so this adapter keeps ONE session
/// open for the daemon's life (<see cref="McpStdioClient"/>). Someone else's live lease answers <c>lease_held</c>.</item>
/// <item><b>Renew</b> is <c>lease_heartbeat {id, leaseHolder}</c>, every <c>heartbeatSeconds</c> at most. A lease lost
/// with an earlier session (a daemon restart) answers <c>lease_lost</c>; claiming again takes it back when nobody else
/// has it (worktrack adopts a dead session's lease for the same holder).</item>
/// <item><b>Complete</b> is <c>task_update {status: done, releaseLease}</c>. worktrack refuses to close a task whose
/// workflow is unfinished or whose commits have not landed; such a task is moved to <c>review</c> with the lease let go
/// and a comment saying why. A task the agent moved itself (review, blocked, done) is left as the agent set it.</item>
/// <item><b>Release</b> is <c>task_update {status: todo, releaseLease}</c>, plus a comment: the task is free again.</item>
/// </list>
///
/// The agent's prompt names the task and the session-qualified holder, which is worktrack's grant: an agent presenting it
/// through its own worktrack MCP acts under BeagleTerm's lease instead of being fenced out.
/// </summary>
internal sealed class WorktrackSource : IBacklogSource, IDisposable
{
    public const string KindName = "worktrack";
    internal const int PullLimit = BacklogSources.MaxImportPerPull;

    /// <summary>Refusals that mean the work is someone else's or no longer workable: skip the item, quietly.</summary>
    private static readonly HashSet<string> TakenCodes = new(StringComparer.Ordinal)
    {
        "lease_held", "landing_in_progress", "not_found", "task_not_found", "archived", "blocked", "scope_collision",
    };

    /// <summary>Refusals that mean the lease is gone (not the source).</summary>
    private static readonly HashSet<string> LostCodes = new(StringComparer.Ordinal)
    {
        "lease_lost", "lease_expired", "lease_released", "stale_epoch", "not_held",
    };

    private static readonly HashSet<string> NotWorkable = new(StringComparer.Ordinal) { "done", "cancelled", "backlog", "blocked", "review" };

    private readonly IMcpToolCaller _mcp;
    private readonly Func<string?> _defaultWebBase;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (TimeSpan Renew, DateTime At)> _policy = new(StringComparer.Ordinal);

    /// <param name="mcp">The worktrack MCP session; null: <c>worktrack-mcp</c> (or <c>BEAGLE_WORKTRACK_MCP</c>) on this host.</param>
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
        new("web", false, "the worktrack web UI's address, for links (default: the server worktrack-mcp syncs with)"),
    ];

    private static ProcessStartInfo StartInfo()
    {
        var command = Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_MCP") is { Length: > 0 } configured
            ? configured
            : "worktrack-mcp";
        return new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(AgentExecutableResolver.Resolve(command)));
    }

    /// <summary>
    /// The server <c>worktrack-mcp</c> syncs with (<c>apiUrl</c> in <c>~/.config/worktrack/mcp.json</c>), whose
    /// <c>/ui/tasks/&lt;id&gt;</c> is a task's page. Null when there is none.
    /// </summary>
    internal static string? WebBaseFromConfig()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "worktrack", "mcp.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64 * 1024) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("apiUrl", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        }
        catch (Exception) { return null; }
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

    private async Task<McpToolResult> CallAsync(string tool, object args, CancellationToken ct)
    {
        var result = await _mcp.CallToolAsync(tool, args, ct).ConfigureAwait(false);
        return result;
    }

    // ---- pull -------------------------------------------------------------------------------------------------------

    public async Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        var args = new Dictionary<string, object?>
        {
            ["workspace"] = Workspace(source),
            ["claimableOnly"] = true,
            ["limit"] = PullLimit,
            ["slim"] = false,
            ["order"] = "priority",
        };
        if (source.Setting("tag") is { } tags) args["tags"] = Tags(tags);
        var r = await CallAsync("task_search", args, ct).ConfigureAwait(false);
        if (r.IsError || r.Structured is not { } body)
            throw new SourceUnreachableException($"worktrack refused the search: {Short(r.Text)}");
        var items = new List<SourceItem>();
        if (body.TryGetProperty("items", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (Str(row, "id") is not { } id) continue;
                var title = Str(row, "title") ?? id;
                var url = TaskUrl(source, id);
                items.Add(new SourceItem(id, title, PromptOf(source, id, title, Str(row, "content"), url), url, PriorityOf(Str(row, "priority"))));
            }
        }
        var complete = !(body.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String);
        return new SourcePull(items, complete);
    }

    internal string? TaskUrl(BacklogSourceConfig source, string id)
    {
        var baseUrl = source.Setting("web") ?? _defaultWebBase();
        if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        return $"{baseUrl.TrimEnd('/')}/ui/tasks/{Uri.EscapeDataString(id)}";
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
        McpToolResult r;
        try
        {
            r = await CallAsync("task_claim", new { id = reference, leaseHolder = holder, workspace = Workspace(source) }, ct).ConfigureAwait(false);
        }
        catch (SourceUnreachableException ex) { return new SourceClaim.Unreachable(ex.Message); }
        if (r.IsError)
        {
            var code = r.Code;
            if (TakenCodes.Contains(code)) return new SourceClaim.Taken(code == "lease_held" ? "someone else holds it" : code.Replace('_', ' '));
            return new SourceClaim.Unreachable($"worktrack refused the claim: {Short(r.Text)}");
        }
        var task = r.Structured is { } s && s.TryGetProperty("task", out var t) ? t : r.Structured;
        var status = task is { } tk ? Str(tk, "status") : null;
        if (status is not null && NotWorkable.Contains(status))
        {
            // worktrack does not refuse a claim on a task in these states; this run must not work it. Give it back.
            await ReleaseLeaseOnlyAsync(source, reference, holder, ct).ConfigureAwait(false);
            return new SourceClaim.Taken($"it is {status}");
        }
        var renew = await RenewEveryAsync(source, ct).ConfigureAwait(false);
        await CommentAsync(source, reference, $"BeagleTerm started this as an agent session ({holder}).", ct).ConfigureAwait(false);
        return new SourceClaim.Claimed(new SourceLease(task is { } tk2 ? Str(tk2, "leaseHolder") : null,
            task is { } tk3 ? Date(tk3, "leaseExpiresAt") : null, renew));
    }

    public async Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        McpToolResult r;
        try
        {
            r = await CallAsync("lease_heartbeat", new { id = reference, leaseHolder = holder, workspace = Workspace(source) }, ct).ConfigureAwait(false);
        }
        catch (SourceUnreachableException ex) { return new SourceRenewal.Unreachable(ex.Message); }
        var renew = await RenewEveryAsync(source, ct).ConfigureAwait(false);
        if (!r.IsError)
            return new SourceRenewal.Renewed(new SourceLease(r.Structured is { } b ? Str(b, "leaseHolder") : null,
                r.Structured is { } b2 ? Date(b2, "leaseExpiresAt") : null, renew));
        if (!LostCodes.Contains(r.Code)) return new SourceRenewal.Unreachable($"worktrack refused the renewal: {Short(r.Text)}");
        // Lost with an earlier session (a restart): take it back if nobody else has.
        var again = await ClaimAsync(source, reference, holder, ct).ConfigureAwait(false);
        return again switch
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
        var now = _time.GetUtcNow().UtcDateTime;
        if (_policy.TryGetValue(workspace, out var cached) && now - cached.At < TimeSpan.FromMinutes(10)) return cached.Renew;
        var renew = TimeSpan.FromMinutes(5);
        try
        {
            var r = await CallAsync("workspace_get", new { name = workspace }, ct).ConfigureAwait(false);
            if (!r.IsError && r.Structured is { } w)
            {
                var ttl = w.TryGetProperty("leaseTtlSeconds", out var t) && t.TryGetInt32(out var tv) && tv > 0 ? tv : 3600;
                var hb = w.TryGetProperty("heartbeatSeconds", out var h) && h.TryGetInt32(out var hv) && hv > 0 ? hv : ttl / 3;
                renew = TimeSpan.FromSeconds(Math.Clamp(Math.Min(hb, ttl / 3), 60, 600));
            }
        }
        catch (SourceUnreachableException) { /* the default stands */ }
        _policy[workspace] = (renew, now);
        return renew;
    }

    // ---- the end ----------------------------------------------------------------------------------------------------

    private sealed record TaskState(string Status, long Version, bool HeldByUs);

    private async Task<TaskState> ReadAsync(string reference, string holder, CancellationToken ct)
    {
        var r = await CallAsync("task_get", new { id = reference }, ct).ConfigureAwait(false);
        if (r.IsError || r.Structured is not { } t)
            throw new SourceUnreachableException($"worktrack could not read {reference}: {Short(r.Text)}");
        var leaseHolder = Str(t, "leaseHolder");
        var held = leaseHolder is not null && Principal(leaseHolder) == holder;
        return new TaskState(Str(t, "status") ?? "", t.TryGetProperty("version", out var v) && v.TryGetInt64(out var vv) ? vv : 0, held);
    }

    /// <summary>The holder without worktrack's session qualifier.</summary>
    internal static string Principal(string holder)
    {
        var i = holder.IndexOf("#s:", StringComparison.Ordinal);
        return i < 0 ? holder : holder[..i];
    }

    private Task<McpToolResult> UpdateAsync(BacklogSourceConfig source, string reference, string holder, long version, object patch, CancellationToken ct) =>
        CallAsync("task_update", new
        {
            id = reference, version, patch, leaseHolder = holder, releaseLease = true, workspace = Workspace(source),
        }, ct);

    public async Task<string> CompleteAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        var task = await ReadAsync(reference, holder, ct).ConfigureAwait(false);
        if (!task.HeldByUs) return $"left {task.Status}: the lease was no longer BeagleTerm's";
        if (task.Status != "doing")
        {
            // The agent moved it itself (review, blocked, done …): its word stands; only the lease goes.
            await UpdateAsync(source, reference, holder, task.Version, new { }, ct).ConfigureAwait(false);
            return $"left {task.Status}, as the agent set it";
        }
        var done = await UpdateAsync(source, reference, holder, task.Version, new { status = "done" }, ct).ConfigureAwait(false);
        if (!done.IsError) return "done";
        var why = Short(done.Text);
        // worktrack would not close it (an unfinished workflow, commits not landed): hand it to a person in review.
        var fresh = await ReadAsync(reference, holder, ct).ConfigureAwait(false);
        var review = await UpdateAsync(source, reference, holder, fresh.Version, new { status = "review" }, ct).ConfigureAwait(false);
        if (review.IsError)
        {
            await UpdateAsync(source, reference, holder, fresh.Version, new { }, ct).ConfigureAwait(false);
            return $"left doing: worktrack would not close it ({why})";
        }
        await CommentAsync(source, reference,
            $"BeagleTerm: the agent session finished (exit 0), but worktrack would not close the task: {why}. Moved to review.", ct)
            .ConfigureAwait(false);
        return $"review: worktrack would not close it ({why})";
    }

    public async Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, string holder, string why, CancellationToken ct)
    {
        var task = await ReadAsync(reference, holder, ct).ConfigureAwait(false);
        if (!task.HeldByUs) return $"not held ({task.Status})";
        var r = await UpdateAsync(source, reference, holder, task.Version, task.Status == "doing" ? new { status = "todo" } : new { }, ct)
            .ConfigureAwait(false);
        if (r.IsError) r = await UpdateAsync(source, reference, holder, task.Version, new { }, ct).ConfigureAwait(false);
        if (r.IsError) throw new SourceUnreachableException($"worktrack refused the release: {Short(r.Text)}");
        await CommentAsync(source, reference, $"BeagleTerm gave the task back: {why}.", ct).ConfigureAwait(false);
        return task.Status == "doing" ? "released, back to todo" : $"released, left {task.Status}";
    }

    private async Task ReleaseLeaseOnlyAsync(BacklogSourceConfig source, string reference, string holder, CancellationToken ct)
    {
        try
        {
            var task = await ReadAsync(reference, holder, ct).ConfigureAwait(false);
            if (task.HeldByUs) await UpdateAsync(source, reference, holder, task.Version, new { }, ct).ConfigureAwait(false);
        }
        catch (SourceUnreachableException) { /* it lapses with the lease's own expiry */ }
    }

    /// <summary>A note on the task; best effort, never fails the act it reports.</summary>
    private async Task CommentAsync(BacklogSourceConfig source, string reference, string body, CancellationToken ct)
    {
        try { await CallAsync("task_comment_add", new { id = reference, body, workspace = Workspace(source) }, ct).ConfigureAwait(false); }
        catch (SourceUnreachableException) { }
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease)
    {
        var note = $"\n\n---\nBeagleTerm claimed worktrack task {reference} (workspace {Workspace(source)}) for this session and keeps its lease "
            + "while you run. When you exit, BeagleTerm marks the task done if you exited normally, and gives it back otherwise.";
        if (lease.Grant is { Length: > 0 } grant)
            note += $" To act on the task through the worktrack MCP yourself, pass workspace \"{Workspace(source)}\" and leaseHolder \"{grant}\".";
        return note;
    }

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
