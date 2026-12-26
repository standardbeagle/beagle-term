using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Looks once a minute how the errands stand that wait (<see cref="PostStore.ErrandWaits"/>): whether the time of one is up, and, for a
/// GitHub workflow run, whether it still waits for its approval. It only reads, with the login the user gave <c>gh</c>; it never
/// approves. What cannot be read changes nothing but <see cref="PostErrand.Watched"/>: the user can then say that it is done.
/// </summary>
internal sealed class ErrandWatch(PostStore store, IGitHubCli github, TimeProvider? time = null) : IDisposable
{
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>Runs looked at in one round, the ones that wait longest first; each takes at most three requests.</summary>
    internal const int MaxLooks = 20;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly CancellationTokenSource _ended = new();
    private ITimer? _timer;
    private int _looking;
    private long _lookedAt = long.MinValue;

    /// <summary>However often something is posted, the place is not asked more often than this.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(30);

    internal void Start() =>
        _timer ??= _time.CreateTimer(CallbackGuard.ForTimer("errand watch", m => ServerLog.Log(m), () => _ = LookSafelyAsync()), null, TimeSpan.Zero, Every);

    /// <summary>An errand was posted: looks now, or <see cref="Gap"/> after the last requests.</summary>
    internal void Soon()
    {
        var last = Volatile.Read(ref _lookedAt);
        var wait = last == long.MinValue ? TimeSpan.Zero : Gap - _time.GetElapsedTime(last);
        _timer?.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Every);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _ended.Cancel();
    }

    private async Task LookSafelyAsync()
    {
        try { await LookAsync(_ended.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ServerLog.Log($"errand watch failed: {ex.GetType().Name}"); }
    }

    /// <summary>One round; none while the last one still runs, or before the daemon has settled.</summary>
    internal async Task LookAsync(CancellationToken ct)
    {
        if (!store.Settled() || Interlocked.Exchange(ref _looking, 1) == 1) return;
        try
        {
            var waiting = store.List(filter: PostStore.ErrandWaits).OrderBy(n => n.CreatedAt).ToList();
            var runs = waiting.Where(n => n.Errand!.GitHubRun() is not null).Take(MaxLooks).ToList();
            if (runs.Count > 0) Volatile.Write(ref _lookedAt, _time.GetTimestamp());
            foreach (var n in runs)
                store.ErrandSeen(n.Id, n.Errand!, await LookAtRunAsync(n.Errand!, ct).ConfigureAwait(false));
            // After the look: what was done in time is done.
            foreach (var n in store.List(filter: PostStore.ErrandWaits).Where(n => n.Errand!.Until <= store.UtcNow))
                store.ErrandSeen(n.Id, n.Errand!, n.Errand! with { State = PostErrand.RanOut });
        }
        finally { Volatile.Write(ref _looking, 0); }
    }

    private async Task<PostErrand?> LookAtRunAsync(PostErrand errand, CancellationToken ct)
    {
        var (repo, run) = errand.GitHubRun()!.Value;
        if (await GetAsync($"repos/{repo}/actions/runs/{run}", ct).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Object } r
            || Text(r, "status") is not { } status) return errand with { Watched = false };
        // Run again under its own number: it asks for its approval again.
        if (r.TryGetProperty("run_attempt", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var attempt) && attempt != errand.Attempt)
            errand = errand with { Attempt = attempt, Asked = errand.Attempt is null && errand.Asked, ToRun = errand.Attempt is null && errand.ToRun };
        var approvals = 0;
        var approved = false;
        if (status != "completed")
        {
            if (await GetAsync($"repos/{repo}/actions/runs/{run}/pending_deployments", ct).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Array } p)
                return errand with { Watched = false };
            approvals = p.EnumerateArray().Count(HasReviewers);
        }
        // Seen waiting for the first time: what was reviewed before is not this approval. Waiting no longer: approved, or rejected or
        // cancelled, whether the run has ended since or other jobs still run.
        var asksNow = approvals > 0 && errand is not { Asked: true, ToRun: false };
        if (asksNow || (approvals == 0 && errand is { Asked: true, ToRun: false }))
        {
            if (await GetAsync($"repos/{repo}/actions/runs/{run}/approvals", ct).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Array } said)
                return errand with { Watched = false };
            if (asksNow) errand = errand with { Reviews = said.GetArrayLength() };
            else approved = said.GetArrayLength() > errand.Reviews && OnlyApproved(said);
        }
        return Judge(errand, status, Text(r, "conclusion"), approvals, approved);
    }

    /// <summary>A deployment that waits for people; others wait for a time or for another service.</summary>
    private static bool HasReviewers(JsonElement deployment) => deployment.ValueKind == JsonValueKind.Object
        && deployment.TryGetProperty("reviewers", out var who) && who.ValueKind == JsonValueKind.Array && who.GetArrayLength() > 0;

    /// <summary>Whether none of the people who reviewed said no. A "no" may be an earlier attempt's: the run's end then tells.</summary>
    private static bool OnlyApproved(JsonElement reviews) =>
        reviews.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Object && Text(v, "state") == "approved");

    /// <summary>
    /// What a run says of its approval; null: it was given. A run also has the status <c>waiting</c> for a time or for another service, so
    /// the deployments that wait for people (<paramref name="approvals"/>) say it. When they stop waiting, it counts as given only where its
    /// reviews say so (<paramref name="approved"/>); else it stands until the run has ended, and the user may say that it is done. A run
    /// that was approved and then failed was approved all the same.
    /// </summary>
    internal static PostErrand? Judge(PostErrand errand, string status, string? conclusion, int approvals, bool approved)
    {
        // "Approve and run": GitHub starts nothing before somebody lets it.
        if (status == "completed" && conclusion == "action_required") return errand with { Watched = true, Asked = true, ToRun = true };
        if (status == "completed")
            return approved || conclusion is "success" or "neutral" or "skipped" || (errand.ToRun && conclusion is "failure" or "timed_out") ? null
                : errand with { State = PostErrand.Failed, Watched = true, Said = conclusion switch
                {
                    "cancelled" => "The run was cancelled", "timed_out" => "The run took too long", _ => "The run failed or was rejected",
                } };
        if (approvals > 0) return errand with { Watched = true, Asked = true, ToRun = false };
        // Not seen waiting yet: the run has not come to its approval.
        if (!errand.Asked) return errand with { Watched = true };
        return errand.ToRun || approved ? null : errand with { Watched = false };
    }

    private async Task<JsonElement?> GetAsync(string path, CancellationToken ct)
    {
        if (await github.RunAsync(["api", "--hostname", "github.com", "--method", "GET", path], ct).ConfigureAwait(false) is not { ExitCode: 0, Complete: true } answer) return null;
        try
        {
            using var doc = JsonDocument.Parse(answer.Stdout);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
