using System.Globalization;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>GitHub's own points for the login, as an answer reported them, and what that answer cost of them.</summary>
internal readonly record struct GitHubPoints(int Remaining, int Limit, DateTimeOffset ResetAt, int Cost = 0);

/// <summary>What one full answer said: the work, or the state that says why there is none.</summary>
internal sealed record GitHubRead(string State, GitHubWork? Work, GitHubPoints? Points)
{
    /// <summary>Where the open pull requests go on; null when these were all.</summary>
    public string? After { get; init; }
}

/// <summary>The one query a repository's work is read with, and what its answer means.</summary>
internal static class GitHubAnswer
{
    internal const int MaxNames = 10;
    /// <summary>How many open pull requests one read goes through: 50 whole and three more pages in brief. Past it an answer says "at least".</summary>
    internal const int MaxOpen = 350;

    /// <summary>One read of a busy repository costs 4 of the 5000 points a login has each hour.</summary>
    internal const string Query = """
        query($owner:String!,$name:String!){
          rateLimit{cost remaining limit resetAt}
          repository(owner:$owner,name:$name){
            nameWithOwner url defaultBranchRef{name}
            open:pullRequests(states:OPEN,first:50,orderBy:{field:UPDATED_AT,direction:DESC}){totalCount pageInfo{hasNextPage endCursor} nodes{
              number title url isDraft createdAt updatedAt headRefName headRefOid baseRefName isCrossRepository mergeable reviewDecision
              author{login} labels(first:10){nodes{name}}
              mergeQueueEntry{position state enqueuedAt estimatedTimeToMerge}
              closingIssuesReferences(first:20){totalCount nodes{number title url closed milestone{title dueOn}}}
              first:commits(first:1){nodes{commit{authoredDate committedDate}}}
              commits(last:1){nodes{commit{statusCheckRollup{contexts(first:100){
                checkRunCountsByState{state count} statusContextCountsByState{state count}
                nodes{__typename ... on CheckRun{name status conclusion} ... on StatusContext{context state}}
              }}}}}
            }}
            merged:pullRequests(states:MERGED,first:50,orderBy:{field:UPDATED_AT,direction:DESC}){nodes{
              number title headRefName headRefOid baseRefName isCrossRepository createdAt mergedAt commits(first:1){nodes{commit{authoredDate committedDate}}}
            }}
            issues(states:OPEN,first:50,orderBy:{field:UPDATED_AT,direction:DESC}){totalCount nodes{
              number title url createdAt updatedAt author{login} labels(first:10){nodes{name}} assignees(first:5){nodes{login}}
              milestone{title dueOn}
            }}
          }
        }
        """;

    /// <summary>
    /// The open pull requests past the first 50, with what says how far each is, whether it is late and whether anybody is
    /// on it. 4 points for each hundred.
    /// </summary>
    internal const string FurtherQuery = """
        query($owner:String!,$name:String!,$after:String!){
          rateLimit{cost remaining limit resetAt}
          repository(owner:$owner,name:$name){
            open:pullRequests(states:OPEN,first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC}){totalCount pageInfo{hasNextPage endCursor} nodes{
              number title url isDraft createdAt updatedAt headRefName headRefOid baseRefName isCrossRepository mergeable reviewDecision author{login}
              mergeQueueEntry{position state enqueuedAt estimatedTimeToMerge}
              closingIssuesReferences(first:20){totalCount nodes{number title url closed milestone{title dueOn}}}
              first:commits(first:1){nodes{commit{authoredDate committedDate}}}
              commits(last:1){nodes{commit{statusCheckRollup{contexts(first:1){checkRunCountsByState{state count} statusContextCountsByState{state count}}}}}}
            }}
          }
        }
        """;

    /// <summary>
    /// Reads <c>gh api graphql</c>'s answer. GitHub answers with data AND errors when it hides a part (a sign-on the login
    /// has not done, say): that is the work, marked partial. With any other error
    /// the lists may lack what GitHub failed to read, so they are not taken. Null: the text is no answer at all.
    /// </summary>
    internal static GitHubRead? Parse(string json, string host)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var errors = Get(root, "errors") is { ValueKind: JsonValueKind.Array } e
                ? e.EnumerateArray().Select(x => Text(x, "type") ?? "").ToList() : [];
            var data = Get(root, "data");
            var points = data is { } d && Get(d, "rateLimit") is { ValueKind: JsonValueKind.Object } r && Time(r, "resetAt") is { } reset
                ? new GitHubPoints(Int(r, "remaining"), Int(r, "limit"), DateTimeOffset.FromUnixTimeMilliseconds(reset), Int(r, "cost")) : (GitHubPoints?)null;
            if (errors.All(Hidden) && data is { } got && Get(got, "repository") is { ValueKind: JsonValueKind.Object } repo)
                return new GitHubRead(GitHubWorkStates.Ok, Work(repo, host, partial: errors.Count > 0), points) { After = AfterOf(repo) };
            if (errors.Contains("RATE_LIMITED")) return new GitHubRead(GitHubWorkStates.RateLimited, null, points);
            if (errors.Count == 0) return null;
            return new GitHubRead(errors.All(Hidden) ? GitHubWorkStates.NotFound : GitHubWorkStates.Error, null, points);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static string? AfterOf(JsonElement repo) =>
        Get(repo, "open") is { } open && Get(open, "pageInfo") is { } page && Bool(page, "hasNextPage") ? Text(page, "endCursor") : null;

    /// <summary>GitHub would not show a part to this login, now or on the next read.</summary>
    private static bool Hidden(string error) => error is "FORBIDDEN" or "INSUFFICIENT_SCOPES" or "NOT_FOUND";

    private static GitHubWork Work(JsonElement repo, string host, bool partial)
    {
        var open = Get(repo, "open");
        var issues = Get(repo, "issues");
        return new GitHubWork(GitHubWorkStates.Ok, Host: host, Repo: Text(repo, "nameWithOwner"), Url: Text(repo, "url"),
            Partial: partial, PullRequestsTotal: Total(open), IssuesTotal: Total(issues),
            DefaultBranch: Get(repo, "defaultBranchRef") is { } branch ? Text(branch, "name") : null)
        {
            PullRequests = Nodes(open).Select(PullRequest).ToList(),
            Issues = Nodes(issues).Select(Issue).ToList(),
            Merged = Nodes(Get(repo, "merged")).Select(Merged).OfType<GitHubMergedPullRequest>()
                .OrderByDescending(m => m.MergedAt).ToList(),
        };
    }

    private static GitHubPullRequest PullRequest(JsonElement p) => new(
        Int(p, "number"), Text(p, "title") ?? "", Text(p, "url") ?? "", Login(p), Bool(p, "isDraft"),
        Time(p, "createdAt") ?? 0, Time(p, "updatedAt") ?? 0, Text(p, "headRefName") ?? "", Text(p, "headRefOid") ?? "",
        Bool(p, "isCrossRepository"),
        Text(p, "mergeable") switch { "MERGEABLE" => "yes", "CONFLICTING" => "conflicts", _ => "unknown" },
        Text(p, "reviewDecision") switch
        {
            "APPROVED" => "approved", "CHANGES_REQUESTED" => "changes-requested", "REVIEW_REQUIRED" => "required", _ => null,
        },
        Labels(p), Checks(p), QueuePlace(p),
        Nodes(Get(p, "closingIssuesReferences"))
            .Select(ClosedBy).ToList(),
        Total(Get(p, "closingIssuesReferences")), MadeAt(Commit(p, "first"))) { Base = Text(p, "baseRefName") };

    /// <summary>The date of an issue that is closed already is nobody's any more.</summary>
    private static GitHubIssueRef ClosedBy(JsonElement i)
    {
        var milestone = Get(i, "closed") is not { ValueKind: JsonValueKind.True } && Get(i, "milestone") is { ValueKind: JsonValueKind.Object } m ? m : (JsonElement?)null;
        return new GitHubIssueRef(Int(i, "number"), Text(i, "title") ?? "", Text(i, "url") ?? "",
            milestone is { } t ? Text(t, "title") : null, milestone is { } u ? Time(u, "dueOn") : null);
    }

    private static GitHubIssue Issue(JsonElement i)
    {
        var milestone = Get(i, "milestone") is { ValueKind: JsonValueKind.Object } m ? m : (JsonElement?)null;
        return new GitHubIssue(Int(i, "number"), Text(i, "title") ?? "", Text(i, "url") ?? "", Login(i),
            Time(i, "createdAt") ?? 0, Time(i, "updatedAt") ?? 0, Labels(i),
            Nodes(Get(i, "assignees")).Select(a => Text(a, "login")).OfType<string>().ToList(),
            milestone is { } t ? Text(t, "title") : null, milestone is { } u ? Time(u, "dueOn") : null);
    }

    private static GitHubMergedPullRequest? Merged(JsonElement p) => Time(p, "mergedAt") is not { } mergedAt ? null
        : new(Int(p, "number"), Text(p, "title") ?? "", Text(p, "headRefName") ?? "",
            MadeAt(Commit(p, "commits")), Time(p, "createdAt") ?? 0, mergedAt, Bool(p, "isCrossRepository"))
            { Base = Text(p, "baseRefName"), HeadCommit = Text(p, "headRefOid") };

    private static GitHubMergeQueuePlace? QueuePlace(JsonElement p) =>
        Get(p, "mergeQueueEntry") is not { ValueKind: JsonValueKind.Object } q ? null
            : new(Int(q, "position"), (Text(q, "state") ?? "").ToLowerInvariant().Replace('_', '-'), Time(q, "enqueuedAt") ?? 0,
                Get(q, "estimatedTimeToMerge") is { ValueKind: JsonValueKind.Number } s ? s.GetInt64() * 1000 : null);

    private enum Outcome { Passed, Failed, Cancelled, Skipped, Running }

    /// <summary>
    /// A state GitHub adds later counts as running: neither a pass nor a failure is claimed for it. STARTUP_FAILURE, TIMED_OUT
    /// and ACTION_REQUIRED (a run that waits for somebody's approval) all keep a pull request from merging, as a failure does.
    /// </summary>
    private static Outcome OutcomeOf(string? state) => state switch
    {
        "SUCCESS" => Outcome.Passed,
        "FAILURE" or "ERROR" or "TIMED_OUT" or "STARTUP_FAILURE" or "ACTION_REQUIRED" => Outcome.Failed,
        // STALE: GitHub gave up on a check that never finished.
        "CANCELLED" or "STALE" => Outcome.Cancelled,
        "SKIPPED" or "NEUTRAL" => Outcome.Skipped,
        _ => Outcome.Running,
    };

    /// <summary>Not finished and known to wait for its start. An outside check says "pending" of both, so that one may run.</summary>
    private static bool Waits(string? state, bool isRun) => isRun ? state is "QUEUED" or "WAITING" or "PENDING" or "REQUESTED" : state is "EXPECTED";

    private static GitHubChecks Checks(JsonElement p)
    {
        if (Commit(p, "commits") is not { } commit || Get(commit, "statusCheckRollup") is not { ValueKind: JsonValueKind.Object } rollup
            || Get(rollup, "contexts") is not { ValueKind: JsonValueKind.Object } contexts) return GitHubChecks.None;

        // The counts are GitHub's own, over every check; the names are from the first 100.
        var counts = new int[5];
        var waiting = 0;
        foreach (var list in new[] { "checkRunCountsByState", "statusContextCountsByState" })
            foreach (var c in Items(Get(contexts, list)))
            {
                counts[(int)OutcomeOf(Text(c, "state"))] += Int(c, "count");
                if (Waits(Text(c, "state"), isRun: list == "checkRunCountsByState")) waiting += Int(c, "count");
            }
        List<string> failed = [], running = [];
        foreach (var n in Nodes(contexts))
        {
            var isRun = Text(n, "__typename") == "CheckRun";
            var name = Text(n, isRun ? "name" : "context") ?? "";
            var state = !isRun ? Text(n, "state") : Text(n, "status") == "COMPLETED" ? Text(n, "conclusion") : null;
            var into = OutcomeOf(state) switch { Outcome.Failed => failed, Outcome.Running => running, _ => null };
            if (into is { Count: < MaxNames } && name.Length > 0) into.Add(name);
        }
        int Of(Outcome o) => counts[(int)o];
        // A cancelled or abandoned check gave no verdict, so with nothing failed or running it is not a pass.
        var stateOf = Of(Outcome.Failed) > 0 ? "failed" : Of(Outcome.Running) > 0 ? "running"
            : Of(Outcome.Cancelled) > 0 ? "cancelled" : Of(Outcome.Passed) + Of(Outcome.Skipped) > 0 ? "passed" : "none";
        return new GitHubChecks(stateOf, Of(Outcome.Passed), Of(Outcome.Failed), Of(Outcome.Cancelled), Of(Outcome.Skipped),
            Of(Outcome.Running), failed, running) { InProgress = Of(Outcome.Running) - waiting };
    }

    /// <summary>
    /// When a commit was made. A rebase commits it anew and leaves the author's date, so that one counts, as it does for a branch
    /// without a pull request (<see cref="BranchStarts.First"/>); where it is missing or later, when it was committed.
    /// </summary>
    private static long? MadeAt(JsonElement? commit) =>
        commit is { } c && Time(c, "committedDate") is { } committed ? Math.Min(Time(c, "authoredDate") ?? committed, committed) : null;

    /// <summary>The one commit a list was asked for.</summary>
    private static JsonElement? Commit(JsonElement p, string list) =>
        Nodes(Get(p, list)).Select(c => Get(c, "commit")).FirstOrDefault(c => c is { ValueKind: JsonValueKind.Object });

    private static List<string> Labels(JsonElement of) => Nodes(Get(of, "labels")).Select(l => Text(l, "name")).OfType<string>().ToList();
    /// <summary>Null for a deleted account.</summary>
    private static string? Login(JsonElement of) => Get(of, "author") is { ValueKind: JsonValueKind.Object } a ? Text(a, "login") : null;
    private static int Total(JsonElement? of) => of is { ValueKind: JsonValueKind.Object } o ? Int(o, "totalCount") : 0;
    private static IEnumerable<JsonElement> Nodes(JsonElement? of) => of is { ValueKind: JsonValueKind.Object } o ? Items(Get(o, "nodes")) : [];
    /// <summary>GitHub leaves a null where it hides one.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement? of) => of is { ValueKind: JsonValueKind.Array } a
        ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];
    private static JsonElement? Get(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) ? v : null;
    private static string? Text(JsonElement of, string name) => Get(of, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static int Int(JsonElement of, string name) => Get(of, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : 0;
    private static bool Bool(JsonElement of, string name) => Get(of, name) is { ValueKind: JsonValueKind.True };
    private static long? Time(JsonElement of, string name) =>
        DateTimeOffset.TryParse(Text(of, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : null;
}
