using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The worktrack adapter (DESIGN.md §8.2), over worktrack's own MCP server (<c>worktrack mcp</c>, the program installed on
/// the user's machines, with the login it already has), never its database. Its lease model, as worktrack implements it:
///
/// <list type="bullet">
/// <item><b>Ready</b> is <c>task_search {workspace, status: [todo]}</c>. The search does not say what blocks a task; a claim
/// does, and a task refused for that is left out of the pulls for <see cref="NotReadyFor"/>.</item>
/// <item><b>Claim</b> is <c>task_claim {workspace, id}</c>: that task or a refusal with the reason. It moves to <c>doing</c>
/// under a lease of the workspace's <c>leaseTtl</c>, held by the MCP <b>session</b> that claimed it, so this adapter keeps ONE
/// session open for the daemon's life (<see cref="McpStdioClient"/>). A session that ends in order gives its leases back; one
/// that is killed does not, and worktrack then refuses the task as <c>leased</c> until that lease runs out.</item>
/// <item><b>Renew</b> is <c>task_heartbeat {id}</c>, every <c>heartbeatInterval</c>. A session that does not hold the lease (a
/// daemon restart, a lapse) is refused; claiming the task again takes it back when nobody else has it.</item>
/// <item><b>Complete</b> closes the task and releases the lease: <c>task_close</c> for a task without a workflow, which worktrack
/// closes no other way, and a move to <c>done</c> for one with. worktrack refuses that while the workflow is unfinished; such a
/// task becomes <c>blocked</c> with a comment saying why, so that no run takes it again. A task the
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

    /// <summary>
    /// Refusals that settle that a task is no longer this host's when its lease is asked for again. By any other the task has
    /// only become unready (it got an open child, say): nobody else has it, and it still shows as this host's work.
    /// </summary>
    private static readonly HashSet<string> GoneCodes = new(StringComparer.Ordinal) { "leased", "task_closed", "not_in_workspace" };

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

    /// <summary>The refusal of <c>done</c> while the task's workflow has steps to go (or when it has none at all).</summary>
    private const string WorkflowNotEnded = "workflow_not_ended";

    private const string VersionConflict = "version_conflict";

    private readonly IMcpToolCaller _mcp;
    private readonly Func<string?> _defaultWebBase;
    private string? _webBase;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (LeasePolicy Policy, DateTime At)> _policy = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _notReadyUntil = new(StringComparer.Ordinal);

    /// <summary>Tasks already told why they were not closed: the note is written once however often the end is tried.</summary>
    private readonly ConcurrentDictionary<string, bool> _toldWhy = new(StringComparer.Ordinal);

    /// <summary>Until when this worktrack is not asked for a chosen task: it handed out another one instead.</summary>
    private DateTime _tooOldUntil;

    /// <summary>How long that lasts: each try takes a task that nobody here wants, and gives it back.</summary>
    internal static readonly TimeSpan TooOldFor = TimeSpan.FromMinutes(30);

    /// <param name="mcp">The worktrack MCP session; null: <c>worktrack mcp</c> on this host.</param>
    /// <param name="defaultWebBase">The worktrack web UI's base URL for links when a source names none.</param>
    public WorktrackSource(IMcpToolCaller? mcp = null, Func<string?>? defaultWebBase = null, TimeProvider? time = null)
    {
        _mcp = mcp ?? new McpStdioClient(StartInfo, KindName);
        _defaultWebBase = defaultWebBase ?? WorktrackCli.ServerAddress;
        _time = time ?? TimeProvider.System;
    }

    public string Kind => KindName;

    public IReadOnlyList<SourceSetting> Settings { get; } =
    [
        new("workspace", true, "the worktrack workspace whose ready tasks this project runs"),
        new("tag", false, "only tasks carrying every one of these tags (comma-separated)"),
        new("web", false, "the worktrack web UI's address, for links (default: the server this machine's worktrack uses)"),
    ];

    /// <summary>
    /// <c>worktrack mcp</c> (<c>BEAGLE_WORKTRACK_MCP</c> names another program), under the name <c>beagleterm</c>. The program
    /// reads its own login: only the PATH of the machine's token file is passed on, and only when nothing names one yet.
    /// </summary>
    internal static ProcessStartInfo StartInfo()
    {
        var command = Environment.GetEnvironmentVariable("BEAGLE_WORKTRACK_MCP") is { Length: > 0 } configured ? configured : "worktrack";
        var info = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(AgentExecutableResolver.Resolve(command)));
        info.ArgumentList.Add("mcp");
        info.ArgumentList.Add("--author");
        info.ArgumentList.Add("beagleterm");
        if (WorktrackCli.TokenFile() is { } token) info.Environment[WorktrackCli.TokenFileVariable] = token;
        return info;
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
        var dismissed = source.Dismissed.ToHashSet(StringComparer.Ordinal); // they would take the places of work that can be imported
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
                if (Str(row, "id") is not { } id || !HasTags(row, tags) || dismissed.Contains(id) || IsNotReady(id)) continue;
                ready.Add(ItemOf(source, id, row));
            }
            after = Str(body, "next");
            if (after is null) break;
        }
        // worktrack answers in id order, which is age; the most urgent are the ones to import when there is not room for all. The
        // others are named too: what is imported already follows its task.
        var items = ready.OrderByDescending(i => BacklogPriority.Weight(i.Priority)).ToList();
        return new SourcePull(items, Complete: after is null && ready.Count <= PullLimit);
    }

    /// <summary>A task as worktrack gives it, by a search or by itself.</summary>
    private SourceItem ItemOf(BacklogSourceConfig source, string id, JsonElement task)
    {
        var title = Str(task, "title") ?? id;
        var url = TaskUrl(source, id);
        return new SourceItem(id, title, PromptOf(source, id, title, Str(task, "body"), url), url, PriorityOf(Str(task, "priority")), TagsOf(task));
    }

    private static bool HasTags(JsonElement row, List<string> wanted)
    {
        if (wanted.Count == 0) return true;
        var has = TagsOf(row).ToHashSet(StringComparer.Ordinal);
        return wanted.All(has.Contains);
    }

    private static List<string> TagsOf(JsonElement row) =>
        row.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            ? tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList() : [];

    private bool IsNotReady(string id)
    {
        if (!_notReadyUntil.TryGetValue(id, out var until)) return false;
        if (until > Now) return true;
        _notReadyUntil.TryRemove(id, out _);
        return false;
    }

    internal string? TaskUrl(BacklogSourceConfig source, string id)
    {
        // The last one known while its file can't be read: the address is part of the prompt, and another prompt drops the plan.
        var baseUrl = source.Setting("web") ?? (_webBase = _defaultWebBase() ?? _webBase);
        if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        return $"{baseUrl.TrimEnd('/')}/ui/t/{Uri.EscapeDataString(id)}";
    }

    /// <summary>Waiting items are compared with this text: another wording here drops the plan of every one of them once.</summary>
    private static string PromptOf(BacklogSourceConfig source, string id, string title, string? body, string? url)
    {
        var footer = $"\n\nWorktrack task {id} in workspace {Workspace(source)}{(url is null ? "" : ": " + url)}";
        var room = BacklogRpcHandler.MaxPromptChars - footer.Length - title.Length - 2;
        var text = (body ?? "").Trim();
        text = BacklogSources.Cut(text, room);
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

    public async Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct)
    {
        var policy = await PolicyAsync(source, ct).ConfigureAwait(false); // before the claim: nothing after it may lose it
        // Answered by worktrack at all? A claim to one that is not there cannot have been granted, and leaves nothing to give back.
        try { await CallAsync("task_get", new { id = reference }, ct).ConfigureAwait(false); }
        catch (SourceUnreachableException ex) { return new SourceClaim.Unreachable(ex.Message); }
        SourceClaim claim;
        try
        {
            (claim, _) = await TakeAsync(source, reference, OursUntil(last, policy), ct).ConfigureAwait(false);
            // Once more, under the lease: it may have been changed since the last pull, and the agent starts with this text.
            if (claim is SourceClaim.Claimed ours) claim = ours with { Item = ItemOf(source, reference, await TaskAsync(reference, ct).ConfigureAwait(false)) };
        }
        catch (Exception ex) when (ex is SourceUnreachableException or OperationCanceledException)
        {
            // Asked and not answered: worktrack may have granted it, to a session that may be gone. Or granted, and the task could not be read.
            return new SourceClaim.Unreachable(ex is OperationCanceledException ? "worktrack did not answer in time" : ex.Message, Now + policy.Ttl);
        }
        if (claim is SourceClaim.Claimed)
        {
            try { await CommentAsync(reference, $"BeagleTerm started this as an agent session ({holder}).", ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SourceUnreachableException or OperationCanceledException) { /* the claim stands without the note */ }
        }
        return claim;
    }

    /// <summary>
    /// Until when a lease the backlog still counts as held can stand in worktrack without this session holding it. One whose
    /// expiry is not known was put on record before the call that made it, which may have taken all the time a call has.
    /// </summary>
    private static DateTime? OursUntil(BacklogLease? lease, LeasePolicy policy) =>
        lease is { IsHeld: true } ? lease.ExpiresAt ?? (lease.RenewedAt ?? lease.ClaimedAt) + BacklogSources.CallTimeout + policy.Ttl : null;

    /// <summary>Takes the lease on exactly this task, or says why not (with worktrack's code); throws when worktrack did not answer.</summary>
    /// <param name="oursUntil">Until when a lease on it may be this host's own, left by a session that ended without giving it
    /// back (a kill, a crash): worktrack then answers <c>leased</c> until it runs out, which is a reason to ask again.</param>
    private async Task<(SourceClaim Claim, string? Code)> TakeAsync(BacklogSourceConfig source, string reference, DateTime? oursUntil, CancellationToken ct)
    {
        if (_tooOldUntil > Now) return (TooOld, null);
        var policy = await PolicyAsync(source, ct).ConfigureAwait(false);
        var r = await CallAsync("task_claim", new { workspace = Workspace(source), id = reference }, ct).ConfigureAwait(false);
        if (r.IsError)
        {
            var code = r.Code;
            if (TooOldCodes.Contains(code)) return (TooOld, code);
            // An answer that is none of its refusals (its server failed half-way, say) does not settle that nothing was granted.
            if (!TakenCodes.TryGetValue(code, out var why))
                return (new SourceClaim.Unreachable($"worktrack refused the claim: {Short(r.Reason)}", Now + policy.Ttl), code);
            if (code == "leased")
            {
                // By this very session, when the answer to an earlier claim was lost.
                var beat = await CallAsync("task_heartbeat", new { id = reference }, ct).ConfigureAwait(false);
                if (!beat.IsError)
                    return (new SourceClaim.Claimed(new SourceLease(null, beat.Body is { } b ? Date(b, "expiresAt") : null, policy.Renew)), null);
                if (oursUntil + ExpiryGrace > Now)
                    return (new SourceClaim.Unreachable("worktrack still keeps the lease of this host's last session on it"), code);
            }
            if (NotReadyCodes.Contains(code)) _notReadyUntil[reference] = Now + NotReadyFor;
            return (new SourceClaim.Taken(why), code);
        }
        if (r.Body is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("lease", out var lease)
            || lease.ValueKind != JsonValueKind.Object)
            return (new SourceClaim.Unreachable("worktrack answered the claim without a lease", Now + policy.Ttl), null);
        if (Str(lease, "taskId") is { } got && got != reference)
        {
            // Never another task than the one asked for: this run's prompt is not about it.
            _tooOldUntil = Now + TooOldFor;
            await HandBackAsync(got).ConfigureAwait(false);
            return (TooOld, null);
        }
        return (new SourceClaim.Claimed(new SourceLease(null, Date(lease, "expiresAt"), policy.Renew)), null);
    }

    private static readonly TimeSpan HandBackTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Puts back a task that was not asked for: ready again for whoever it is meant for, before its lease goes. In its own
    /// time: a claim that ran out of time must not leave somebody's task taken.
    /// </summary>
    private async Task HandBackAsync(string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(HandBackTimeout);
            var ct = cts.Token;
            for (var again = false; ; again = true)
            {
                var task = await ReadAsync(reference, ct).ConfigureAwait(false);
                if (task.Status != "doing") break;
                var back = await MoveAsync(reference, task, "todo", ct).ConfigureAwait(false);
                if (!back.IsError) break;
                if (again || back.Code != VersionConflict) throw new SourceUnreachableException(Short(back.Reason));
            }
        }
        catch (Exception ex) when (ex is SourceUnreachableException or OperationCanceledException)
        {
            ServerLog.Log($"backlog: worktrack handed out {reference} instead of the task asked for, and it could not be put back: {ex.Message}");
        }
        using var release = new CancellationTokenSource(HandBackTimeout);
        try { await ReleaseLeaseAsync(reference, release.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* it lapses by its own expiry */ }
    }

    /// <summary>Added to a lease's expiry before it is taken for run out: worktrack's clock is another machine's.</summary>
    internal static readonly TimeSpan ExpiryGrace = TimeSpan.FromSeconds(30);

    private static SourceClaim.Unreachable TooOld => new("this worktrack cannot claim a chosen task yet; update it");

    public async Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
    {
        try
        {
            var r = await CallAsync("task_heartbeat", new { id = reference }, ct).ConfigureAwait(false);
            if (!r.IsError)
                return new SourceRenewal.Renewed(new SourceLease(null, r.Body is { } b ? Date(b, "expiresAt") : null,
                    (await PolicyAsync(source, ct).ConfigureAwait(false)).Renew));
            if (!LostCodes.Contains(r.Code)) return new SourceRenewal.Unreachable($"worktrack refused the renewal: {Short(r.Reason)}");
            // Lost with an earlier session (a restart) or lapsed. A task still being worked is taken back if nobody else has it;
            // one the agent moved on (done, blocked, back to todo) is not, which a claim would undo.
            var task = await ReadAsync(reference, ct).ConfigureAwait(false);
            if (task.Status != "doing") return new SourceRenewal.Lost($"it is {task.Status}");
            var oursUntil = OursUntil(lease, await PolicyAsync(source, ct).ConfigureAwait(false));
            return await TakeAsync(source, reference, oursUntil, ct).ConfigureAwait(false) switch
            {
                (SourceClaim.Claimed c, _) => new SourceRenewal.Renewed(c.Lease),
                (SourceClaim.Taken t, { } code) when GoneCodes.Contains(code) => new SourceRenewal.Lost(t.Why),
                // Nobody else's: still this run's work, and asked for again until worktrack hands it out or the run ends.
                (SourceClaim.Taken t, _) => new SourceRenewal.Unreachable($"worktrack does not renew it now: {t.Why}"),
                (SourceClaim.Unreachable u, _) => new SourceRenewal.Unreachable(u.Why),
                _ => new SourceRenewal.Unreachable("no answer"),
            };
        }
        catch (SourceUnreachableException ex) { return new SourceRenewal.Unreachable(ex.Message); }
    }

    private sealed record LeasePolicy(TimeSpan Renew, TimeSpan Ttl);

    /// <summary>The workspace's lease: how long it lasts, and how often to renew it — its heartbeat, never past a third of the lease (cached ten minutes).</summary>
    private async Task<LeasePolicy> PolicyAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        var workspace = Workspace(source);
        if (_policy.TryGetValue(workspace, out var cached) && Now - cached.At < TimeSpan.FromMinutes(10)) return cached.Policy;
        try
        {
            var r = await CallAsync("workspace_list", new { }, ct).ConfigureAwait(false);
            if (!r.IsError && r.Body is { ValueKind: JsonValueKind.Array } all)
            {
                foreach (var w in all.EnumerateArray())
                {
                    if (Str(w, "name") != workspace || Span(Str(w, "leaseTtl")) is not { } ttl) continue;
                    var policy = new LeasePolicy(Span(Str(w, "heartbeatInterval")) is { } beat && beat < ttl / 3 ? beat : ttl / 3, ttl);
                    _policy[workspace] = (policy, Now);
                    return policy;
                }
            }
        }
        catch (SourceUnreachableException) { /* the default stands, and the next renewal asks again */ }
        return DefaultPolicy;
    }

    /// <summary>Until the workspace's own is known: renewed often enough for the shortest lease worktrack is set up with (2 minutes).</summary>
    private static readonly LeasePolicy DefaultPolicy = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));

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
        var t = await TaskAsync(reference, ct).ConfigureAwait(false);
        return new TaskState(Str(t, "status") ?? "", t.TryGetProperty("version", out var v) && v.TryGetInt64(out var vv) ? vv : 0);
    }

    private async Task<JsonElement> TaskAsync(string reference, CancellationToken ct)
    {
        var r = await CallAsync("task_get", new { id = reference }, ct).ConfigureAwait(false);
        if (r.IsError || r.Body is not { ValueKind: JsonValueKind.Object } body)
            throw new SourceUnreachableException($"worktrack could not read {reference}: {Short(r.Reason)}");
        return body.TryGetProperty("task", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : body;
    }

    /// <summary>
    /// The task under this session's lease: held already, or taken back after a restart or a lapse; else why it cannot be taken
    /// back. Only a task still <c>doing</c> is taken back; one the agent moved on is answered as it is, and so is one worktrack
    /// hands out to nobody now (it got an open child, say): without a lease on it, worktrack takes a write from anyone.
    /// <para>
    /// It is read BEFORE the heartbeat that proves the lease. A session lost after that carries no lease, and worktrack then
    /// takes a write from anyone; but another worker's claim makes a new version, so a write at the version read here is
    /// refused rather than made to their task.
    /// </para>
    /// </summary>
    private async Task<(TaskState? Task, string? Why)> HeldAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
    {
        for (var taken = false; ; taken = true)
        {
            var task = await ReadAsync(reference, ct).ConfigureAwait(false);
            var beat = await CallAsync("task_heartbeat", new { id = reference }, ct).ConfigureAwait(false);
            if (!beat.IsError) return (task, null);
            if (taken || !LostCodes.Contains(beat.Code))
                throw new SourceUnreachableException($"worktrack refused the renewal: {Short(beat.Reason)}");
            if (task.Status != "doing") return (task, null);
            var oursUntil = OursUntil(lease, await PolicyAsync(source, ct).ConfigureAwait(false));
            switch (await TakeAsync(source, reference, oursUntil, ct).ConfigureAwait(false))
            {
                case (SourceClaim.Claimed, _): break;
                case (SourceClaim.Taken t, { } code) when GoneCodes.Contains(code): return (null, t.Why);
                case (SourceClaim.Taken, _): return (task, null);
                case (SourceClaim.Unreachable u, _): throw new SourceUnreachableException(u.Why);
            }
        }
    }

    private Task<McpToolResult> MoveAsync(string reference, TaskState task, string status, CancellationToken ct) =>
        CallAsync("task_update", new { id = reference, expectedVersion = task.Version, patch = new { status } }, ct);

    /// <summary>Whether a workflow was ever attached to it. worktrack closes a task with one when its steps have ended, and one without only by hand.</summary>
    private async Task<bool> HasWorkflowAsync(string reference, CancellationToken ct)
    {
        var r = await CallAsync("workflow_get", new { id = reference }, ct).ConfigureAwait(false);
        if (!r.IsError) return true;
        return r.Code == "not_found" ? false : throw new SourceUnreachableException($"worktrack could not read the workflow of {reference}: {Short(r.Reason)}");
    }

    public async Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            var (task, notHeld) = await HeldAsync(source, reference, lease, ct).ConfigureAwait(false);
            if (task is null) return $"left as it is: {notHeld}";
            if (task.Status != "doing")
            {
                // The agent moved it itself (blocked, done, back to todo), or an earlier try closed it and its answer was lost.
                await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
                return task.Status == "done" ? "already done" : $"left {task.Status}, as the agent set it";
            }
            var end = await HasWorkflowAsync(reference, ct).ConfigureAwait(false)
                ? await MoveAsync(reference, task, "done", ct).ConfigureAwait(false)
                : await CallAsync("task_close", new
                {
                    id = reference, expectedVersion = task.Version, reason = "the BeagleTerm agent session that worked on it finished (exit 0)",
                }, ct).ConfigureAwait(false);
            string became = "done";
            if (end is { IsError: true, Code: WorkflowNotEnded })
            {
                // Its workflow is unfinished. Back in todo it would be run again from the start, so it waits, and says why first.
                var why = Short(end.Reason);
                if (!_toldWhy.ContainsKey(reference))
                {
                    await CommentAsync(reference,
                        $"BeagleTerm: the agent session finished (exit 0), but worktrack would not close the task: {why}. It waits here so that it is not run again.",
                        ct).ConfigureAwait(false);
                    _toldWhy[reference] = true;
                }
                end = await MoveAsync(reference, task, "blocked", ct).ConfigureAwait(false);
                became = $"blocked: worktrack would not close it ({why})";
            }
            if (!end.IsError)
            {
                _toldWhy.TryRemove(reference, out _);
                await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
                return became;
            }
            if (again || end.Code != VersionConflict) throw new SourceUnreachableException($"worktrack refused to end it: {Short(end.Reason)}");
        }
    }

    public async Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            var (task, notHeld) = await HeldAsync(source, reference, lease, ct).ConfigureAwait(false);
            if (task is null) return $"not held: {notHeld}";
            if (task.Status == "doing")
            {
                // The status first: once the lease is gone, a task still doing would be anyone's to take as abandoned.
                var back = await MoveAsync(reference, task, "todo", ct).ConfigureAwait(false);
                if (back.IsError)
                {
                    if (!again && back.Code == VersionConflict) continue;
                    throw new SourceUnreachableException($"worktrack refused the release: {Short(back.Reason)}");
                }
            }
            await ReleaseLeaseAsync(reference, ct).ConfigureAwait(false);
            if (task.Status != "doing") return $"released, left {task.Status}"; // moved on by the agent, or never taken: nothing to say there
            try { await CommentAsync(reference, $"BeagleTerm gave the task back: {why}.", ct).ConfigureAwait(false); }
            catch (SourceUnreachableException) { /* it is back; only the note is missing */ }
            return "released, back to todo";
        }
    }

    /// <summary>Lets this session's lease go, when it has one; at worst it lapses by its own expiry.</summary>
    private async Task ReleaseLeaseAsync(string reference, CancellationToken ct)
    {
        try { await CallAsync("task_release", new { id = reference }, ct).ConfigureAwait(false); }
        catch (SourceUnreachableException) { }
    }

    /// <summary>A note on the task; throws when it was not recorded.</summary>
    private async Task CommentAsync(string reference, string body, CancellationToken ct)
    {
        var r = await CallAsync("task_comment", new { id = reference, body }, ct).ConfigureAwait(false);
        if (r.IsError) throw new SourceUnreachableException($"worktrack did not take the comment: {Short(r.Reason)}");
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) =>
        $"\n\n---\nBeagleTerm claimed worktrack task {reference} (workspace {Workspace(source)}) for this session and keeps its lease "
        + "while you run. Once you have said that it is solved, or your work is on main, BeagleTerm marks the task done when you end. "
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
