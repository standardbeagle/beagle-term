using System.Text;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Backlog;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>What GitHub is asked, how often, and what is said when it cannot be read. <c>gh</c> is a fake that answers as gh 2.46 did.</summary>
public sealed class GitHubReposTests
{
    private const string Origin = "github.com/acme/web";
    private const string Passed = """{"checkRunCountsByState":[{"state":"SUCCESS","count":3},{"state":"SKIPPED","count":1}],"statusContextCountsByState":[],"nodes":[]}""";

    private static string Pr(string contexts = Passed, string extra = "", string mergeable = "MERGEABLE") => $$$$"""
        {"number":12,"title":"Fix login","url":"https://github.com/acme/web/pull/12","isDraft":false,"createdAt":"2026-12-01T10:00:00Z",
         "updatedAt":"2026-12-02T10:00:00Z","headRefName":"fix/login","headRefOid":"abc","baseRefName":"develop","isCrossRepository":false,"mergeable":"{{{{mergeable}}}}",
         "reviewDecision":"APPROVED","author":null,"labels":{"nodes":[{"name":"bug"}]},"mergeQueueEntry":null,
         "closingIssuesReferences":{"totalCount":30,"nodes":[{"number":4,"title":"Login fails","url":"u","closed":false,"milestone":{"title":"1.0","dueOn":"2027-01-01T00:00:00Z"}},null,{"number":5,"title":"Done","url":"v","closed":true,"milestone":{"title":"0.9","dueOn":"2026-01-01T00:00:00Z"}}]},{{{{extra}}}}
         "first":{"nodes":[{"commit":{"committedDate":"2026-12-01T08:00:00Z"}}]},
         "commits":{"nodes":[{"commit":{"statusCheckRollup":{"contexts":{{{{contexts}}}}}}}]}}
        """;

    private static string Work(string prs, int remaining = 4900, string errors = "", int cost = 4, string? after = null) => $$$$"""
        {"data":{"rateLimit":{"cost":{{{{cost}}}},"remaining":{{{{remaining}}}},"limit":5000,"resetAt":"2026-12-23T13:00:00Z"},"repository":{"nameWithOwner":"acme/web","url":"https://github.com/acme/web","defaultBranchRef":{"name":"main"},
         "open":{"totalCount":70,"pageInfo":{"hasNextPage":{{{{(after is null ? "false" : "true")}}}},"endCursor":"{{{{after}}}}"},"nodes":[{{{{prs}}}}]},
         "merged":{"nodes":[{"number":9,"title":"Old","headRefName":"old","headRefOid":"def","baseRefName":"trial","isCrossRepository":true,"createdAt":"2026-12-01T00:00:00Z","mergedAt":"2026-12-01T03:00:00Z",
           "commits":{"nodes":[{"commit":{"committedDate":"2026-11-30T23:00:00Z"}}]}}]},
         "issues":{"totalCount":1,"nodes":[{"number":4,"title":"Login fails","url":"u","createdAt":"2026-12-01T00:00:00Z","updatedAt":"2026-12-01T00:00:00Z",
           "author":{"login":"ann"},"labels":{"nodes":[]},"assignees":{"nodes":[{"login":"bo"}]},"milestone":{"title":"1.0","dueOn":"2027-01-01T00:00:00Z"}}]}}}{{{{errors}}}}}
        """;

    internal sealed class Gh : IGitHubCli
    {
        private readonly Lock _gate = new();
        private readonly List<IReadOnlyList<string>> _calls = [];
        public string Body = Work(Pr());
        public string ETag = "W/\"one\"";
        public Func<IReadOnlyList<string>, CliAnswer?>? Instead;
        public bool Installed = true;

        public Task<CliAnswer?> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            lock (_gate) _calls.Add(args);
            if (!Installed) return Task.FromResult<CliAnswer?>(null);
            if (Instead?.Invoke(args) is { } answer) return Task.FromResult<CliAnswer?>(answer);
            if (args[1] == "graphql") return Task.FromResult<CliAnswer?>(new(Body, "", 0));
            return Task.FromResult<CliAnswer?>(args.Contains("If-None-Match: " + ETag)
                ? new("HTTP/2.0 304 Not Modified\r\nEtag: " + ETag + "\r\n\r\n", "gh: HTTP 304\n", 1)
                : new("HTTP/2.0 200 OK\r\nContent-Type: application/json\r\nEtag: " + ETag + "\r\n\r\n[{\"body\":\"\\nEtag: W/\\\"fake\\\"\"}]", "", 0));
        }

        public int Reads { get { lock (_gate) return _calls.Count(c => c[1] == "graphql"); } }
        public int Calls { get { lock (_gate) return _calls.Count; } }
        public IReadOnlyList<string> Last { get { lock (_gate) return _calls[^1]; } }
    }

    private readonly Gh _gh = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly GitHubRepos _repos;

    public GitHubReposTests() => _repos = new GitHubRepos(_gh, _time);

    private Task<GitHubWork> Get(string? origin = Origin, bool refresh = false) =>
        _repos.GetAsync(origin, refresh, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task TheAnswerIsReadIntoTheContract()
    {
        var work = await Get();
        Assert.Equal((GitHubWorkStates.Ok, "acme/web", 70, 1, false), (work.State, work.Repo, work.PullRequestsTotal, work.IssuesTotal, work.Partial));
        var pr = Assert.Single(work.PullRequests);
        Assert.Equal((12, null, "yes", "approved", "fix/login"), (pr.Number, pr.Author, pr.Mergeable, pr.Review, pr.Branch));
        Assert.Equal(("passed", 3, 1), (pr.Checks.State, pr.Checks.Passed, pr.Checks.Skipped));
        // The date of an issue that is closed is gone with it.
        Assert.Equal([(4, "1.0", new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()), (5, null, null)],
            pr.Closes.Select(i => (i.Number, i.Milestone, i.DueAt)));
        Assert.Equal(30, pr.ClosesTotal);
        Assert.Equal("main", work.DefaultBranch);
        Assert.True(work.Merged[0].FromFork);
        Assert.Equal(("develop", "trial", "def"), (pr.Base, work.Merged[0].Base, work.Merged[0].HeadCommit));
        Assert.Equal((long)TimeSpan.FromHours(2).TotalMilliseconds, work.PullRequests[0].CreatedAt - work.PullRequests[0].FirstCommitAt!.Value);
        Assert.Equal((long)TimeSpan.FromHours(4).TotalMilliseconds, work.Merged[0].MergedAt - work.Merged[0].FirstCommitAt!.Value);
        Assert.Equal(("1.0", "bo"), (work.Issues[0].Milestone, work.Issues[0].Assignees[0]));
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds(), work.ReadAt);
    }

    [Theory]
    [InlineData("SUCCESS", "FAILURE", "COMPLETED", "failed")]
    [InlineData("SUCCESS", "TIMED_OUT", "COMPLETED", "failed")]
    [InlineData("FAILURE", "IN_PROGRESS", "IN_PROGRESS", "failed")]
    [InlineData("SUCCESS", "IN_PROGRESS", "IN_PROGRESS", "running")]
    [InlineData("SUCCESS", "SOMETHING_NEW", "COMPLETED", "running")]
    [InlineData("SUCCESS", "CANCELLED", "COMPLETED", "cancelled")]
    [InlineData("SUCCESS", "STALE", "COMPLETED", "cancelled")]
    [InlineData("SUCCESS", "NEUTRAL", "COMPLETED", "passed")]
    public async Task ChecksAreSummedUp_AndNothingUnfinishedIsCalledAPass(string one, string other, string status, string state)
    {
        _gh.Body = Work(Pr($$"""
            {"checkRunCountsByState":[{"state":"{{other}}","count":1}],"statusContextCountsByState":[{"state":"{{one}}","count":1}],
             "nodes":[{"__typename":"CheckRun","name":"unit","status":"{{status}}","conclusion":{{(status == "COMPLETED" ? $"\"{other}\"" : "null")}}},
                      {"__typename":"StatusContext","context":"deploy","state":"{{one}}"}]}
            """));
        var checks = (await Get()).PullRequests[0].Checks;
        Assert.Equal(state, checks.State);
        if (state == "failed") Assert.Equal(one == "FAILURE" ? "deploy" : "unit", Assert.Single(checks.FailedNames));
        if (state == "running") Assert.Equal("unit", Assert.Single(checks.RunningNames));
    }

    [Fact]
    public async Task AMinuteIsShared_ThenAnUnchangedRepositoryCostsNoRead_UntilFiveMinutesArePast()
    {
        await Get();
        await Get();
        Assert.Equal(2, _gh.Calls); // the question and the read

        _time.Advance(GitHubRepos.Fresh);
        var confirmed = await Get();
        Assert.Equal(1, _gh.Reads);
        Assert.Equal((long)TimeSpan.FromMinutes(1).TotalMilliseconds, confirmed.CheckedAt!.Value - confirmed.ReadAt!.Value);

        _time.Advance(GitHubRepos.FullEvery);
        await Get();
        Assert.Equal(2, _gh.Reads);
    }

    private const string OpenCommit = "\"committedDate\":\"2026-12-01T08:00:00Z\"";
    private const string MergedCommit = "\"committedDate\":\"2026-11-30T23:00:00Z\"";
    private static string Dates(string? authored, string committed) => (authored is null ? "" : $"\"authoredDate\":\"{authored}\",") + $"\"committedDate\":\"{committed}\"";
    private static long Ms(string at) => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("2026-11-20T08:00:00Z", "2026-11-30T08:00:00Z", "2026-11-20T08:00:00Z")]
    [InlineData(null, "2026-11-30T08:00:00Z", "2026-11-30T08:00:00Z")]
    [InlineData("2026-12-05T08:00:00Z", "2026-11-30T08:00:00Z", "2026-11-30T08:00:00Z")]
    public async Task AFirstCommit_CountsFromItsAuthorDate_InOpenAndMergedAlike(string? authored, string committed, string start)
    {
        _gh.Body = Work(Pr()).Replace(OpenCommit, Dates(authored, committed)).Replace(MergedCommit, Dates(authored, committed));
        var work = await Get();
        Assert.Equal((Ms(start), Ms(start)), (work.PullRequests[0].FirstCommitAt, work.Merged[0].FirstCommitAt));
        Assert.Equal(3, Regex.Count(GitHubAnswer.Query + GitHubAnswer.FurtherQuery, "commit{authoredDate committedDate}"));
    }

    [Fact]
    public async Task ARebasedBranch_BeganWhenItDid_BeforeAndAfterItsPullRequestIsOpened()
    {
        const string made = "2026-12-01T08:00:00Z", rebased = "2026-12-20T08:00:00Z";
        var branch = BranchStarts.First($"{Ms(made) / 1000} {Ms(rebased) / 1000}");
        _gh.Body = Work(Pr()).Replace(OpenCommit, Dates(made, rebased)).Replace("\"createdAt\":\"2026-12-01T10:00:00Z\"", "\"createdAt\":\"2026-12-21T10:00:00Z\"");
        var work = await Get();
        var piece = new WorkPiece("pr:12", "Fix login", "pull-request", null, null) { PullRequests = [new WorkPullRequest(12, "itself")] };
        Assert.Equal(Ms(made), branch);
        Assert.Equal(branch, FinishTimes.With([piece], work, LateWork.MergedBranches(work), Ms("2026-12-22T00:00:00Z"))[0].Finish!.StartedAt);
    }

    /// <summary>What a query asks of each open pull request, by path. The fake answers whatever is asked, so only the text shows what is missing.</summary>
    private static HashSet<string> AskedOfEach(string query)
    {
        var stack = new List<string>();
        var asked = new HashSet<string>();
        var last = "";
        foreach (Match token in Regex.Matches(Regex.Replace(query, @"\([^)]*\)", ""), @"\.\.\. on \w+|[\w:]+|[{}]"))
        {
            if (token.Value == "}") stack.RemoveAt(stack.Count - 1);
            else if (token.Value == "{") stack.Add(last);
            else asked.Add(string.Concat(stack.Select(s => s + "/")) + (last = token.Value));
        }
        const string each = "query/repository/open:pullRequests/nodes/";
        return [.. asked.Where(a => a.StartsWith(each, StringComparison.Ordinal)).Select(a => a[each.Length..])];
    }

    [Fact]
    public void FurtherPages_AreAskedForAllThatStageAndLatenessUse()
    {
        var (first, further) = (AskedOfEach(GitHubAnswer.Query), AskedOfEach(GitHubAnswer.FurtherQuery));
        Assert.Contains("closingIssuesReferences/nodes/milestone/dueOn", first);
        Assert.Empty(further.Except(first));
        // In brief means without the labels and without the checks' names.
        Assert.All(first.Except(further), a => Assert.True(a.StartsWith("labels", StringComparison.Ordinal) || a.Contains("/contexts/nodes", StringComparison.Ordinal), a));
        Assert.NotEmpty(first.Except(further));
    }

    [Fact]
    public async Task EveryOpenPullRequestIsRead_ThoseOnFurtherPagesInBrief()
    {
        _gh.Body = Work(Pr(), after: "c1");
        _gh.Instead = a => !a.Contains("after=c1") ? null : new(Work(Pr() + "," + Pr().Replace("\"number\":12,", "\"number\":13,")), "", 0);
        var work = await Get();
        Assert.Equal([(12, false), (13, true)], work.PullRequests.Select(p => (p.Number, p.Brief)));
        Assert.Equal(("passed", 1, 1), (work.PullRequests[1].Checks.State, work.Issues.Count, work.Merged.Count));
        Assert.Equal(2, _gh.Reads);
    }

    [Fact]
    public async Task ReadingFurtherPages_EndsAtItsBound_OrAtOneThatFails_AndTheTotalSaysSo()
    {
        var page = 0;
        _gh.Body = Work(Pr(), after: "c0");
        string Page() => Work(string.Join(",", Enumerable.Range(1000 * ++page, 100).Select(n => Pr().Replace("\"number\":12,", $"\"number\":{n},"))), after: "c" + page);
        _gh.Instead = a => a.Any(x => x.StartsWith("after=", StringComparison.Ordinal)) ? new(Page(), "", 0) : null;
        Assert.Equal(GitHubAnswer.MaxOpen, (await Get()).PullRequests.Count);
        Assert.Equal(4, page);

        _gh.Instead = PageFails;
        var work = await Get("github.com/acme/other");
        Assert.Equal((GitHubWorkStates.Ok, 1, 70), (work.State, work.PullRequests.Count, work.PullRequestsTotal));
        // What an earlier read found stays until the page can be read.
        _time.Advance(GitHubRepos.FurtherEvery);
        Assert.Equal(GitHubAnswer.MaxOpen, (await Get(refresh: true)).PullRequests.Count);
    }

    private static CliAnswer? PageFails(IReadOnlyList<string> args) =>
        args.Any(x => x.StartsWith("after=", StringComparison.Ordinal)) ? new("", "gh: HTTP 502", 1) : null;

    private static string Numbered(int number) => Pr().Replace("\"number\":12,", $"\"number\":{number},");

    [Fact]
    public async Task FurtherPages_AreReadEveryTenMinutesAtMost_AndKeptInBetween_WithoutWhatWasMerged()
    {
        _gh.Body = Work(Pr(), after: "c1");
        // The fixture's merged pull request is number 9.
        _gh.Instead = a => a.Contains("after=c1") ? new(Work(Numbered(13) + "," + Numbered(9)), "", 0) : null;
        var first = await Get();
        Assert.Equal((2, 3), (_gh.Reads, first.PullRequests.Count));

        // Another one comes to the front and pushes 12 off the first page.
        _gh.Body = Work(Numbered(14), after: "c1");
        _time.Advance(TimeSpan.FromMinutes(1));
        var then = await Get(refresh: true);
        Assert.Equal(3, _gh.Reads);
        Assert.Equal([(14, null), (12, first.ReadAt), (13, first.ReadAt)], then.PullRequests.Select(p => (p.Number, p.ReadAt)));

        _time.Advance(GitHubRepos.FurtherEvery - TimeSpan.FromMinutes(1));
        then = await Get(refresh: true);
        Assert.Equal(5, _gh.Reads);
        Assert.Equal([14, 13, 9], then.PullRequests.Select(p => p.Number));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACheckPastTheFirstPage_ThatNeverMoves_IsStalledAfterAnHour_AlsoWhereTheFirstPageIsReadInBetween(bool somebodyWaits)
    {
        _gh.Body = Work(Pr(), after: "c1");
        var waiting = Pr(Checks(queued: 1, inProgress: 0)).Replace("\"number\":12,", "\"number\":13,");
        _gh.Instead = a => a.Contains("after=c1") ? new(Work(waiting), "", 0) : null;
        var began = NowMs;
        for (var minute = 0; minute <= 60; minute++)
        {
            // Something else changes shortly before the further pages are due.
            if (minute % 10 == 9) _gh.ETag = $"W/\"at{minute}\"";
            if (somebodyWaits) await Get();
            else await Background();
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        var work = _repos.Peek(Origin)!;
        var pr = work.PullRequests.Single(p => p.Number == 13);
        Assert.Equal((began, true), (pr.StillSince, WorkStages.IsStalled(pr, work)));
    }

    [Fact]
    public async Task AListCutByAFailure_IsReadAgainSoon()
    {
        _gh.Body = Work(Pr(), after: "c1");
        _gh.Instead = PageFails;
        await Background();
        Assert.Equal(2, _gh.Reads);
        _gh.Instead = a => a.Contains("after=c1") ? new(Work(Numbered(13)), "", 0) : null;
        _time.Advance(GitHubRepos.BackgroundUnderWayEvery);
        await Background();
        Assert.Equal((4, 2), (_gh.Reads, _repos.Peek(Origin)!.PullRequests.Count));
        _time.Advance(GitHubRepos.BackgroundUnderWayEvery);
        await Background();
        Assert.Equal(4, _gh.Reads);
    }

    private Task Background(string origin = Origin, bool refresh = false) => _repos.BackgroundAsync(origin, refresh).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task NobodyWaiting_AnUnchangedRepository_IsTrustedForAnHour_ButNotForSomebodyWhoWaits()
    {
        await Background();
        for (var minutes = 0; minutes < 55; minutes += 5)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await Background();
        }
        Assert.Equal(1, _gh.Reads);
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds(), _repos.Peek(Origin)!.CheckedAt);
        // Asked in the same minute by somebody who waits: checks are at most five minutes old for them.
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds(), (await Get()).ReadAt);
        Assert.Equal(2, _gh.Reads);

        _time.Advance(GitHubRepos.BackgroundFullEvery);
        await Background();
        Assert.Equal(3, _gh.Reads);
        // A change is read at once.
        _gh.ETag = "W/\"two\"";
        _time.Advance(GitHubRepos.Fresh);
        await Background();
        Assert.Equal(4, _gh.Reads);
    }

    [Fact]
    public async Task NobodyWaiting_ARunningCheckIsReadEveryThreeMinutes()
    {
        _gh.Body = Work(Pr("""{"checkRunCountsByState":[{"state":"QUEUED","count":1}],"statusContextCountsByState":[],"nodes":[]}"""));
        await Background();
        for (var minute = 0; minute < 6; minute++)
        {
            _time.Advance(GitHubRepos.Fresh);
            await Background();
        }
        Assert.Equal(3, _gh.Reads);
    }

    [Fact]
    public async Task ACheckThatNeverMoves_IsReadLessAndLess_AndAfterAnHourIsNotUnderWay()
    {
        _gh.Body = Work(Pr("""{"checkRunCountsByState":[{"state":"QUEUED","count":1}],"statusContextCountsByState":[],"nodes":[]}"""));
        var began = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await Background();
        for (var minute = 0; minute < 120; minute++)
        {
            _time.Advance(GitHubRepos.Fresh);
            await Background();
            var github = _repos.Peek(Origin)!;
            // Until then no read is so old that it could not be said to run.
            if (minute < 60) Assert.True(_time.GetUtcNow().ToUnixTimeMilliseconds() - github.ReadAt < WorkStages.MovesOnFor.TotalMilliseconds);
        }
        // After 0, 3, 6, 12, 22, 32, 42, 52 and 62 minutes.
        Assert.Equal(9, _gh.Reads);
        var still = _repos.Peek(Origin)!;
        Assert.Equal((began, true), (still.PullRequests[0].StillSince, WorkStages.IsStalled(still.PullRequests[0], still)));

        _gh.Body = Work(Pr("""{"checkRunCountsByState":[{"state":"QUEUED","count":1},{"state":"SUCCESS","count":1}],"statusContextCountsByState":[],"nodes":[]}"""));
        still = await Get();
        Assert.Equal((still.ReadAt, false), (still.PullRequests[0].StillSince, WorkStages.IsStalled(still.PullRequests[0], still)));
    }

    private static string Checks(int queued, int inProgress) => $$"""
        {"checkRunCountsByState":[{"state":"QUEUED","count":{{queued}}},{"state":"IN_PROGRESS","count":{{inProgress}}}],"statusContextCountsByState":[],"nodes":[]}
        """;

    /// <summary>Reads every ten minutes and says how the pull request stands after that.</summary>
    private async Task<(long? Since, bool Stalled)> ReadFor(TimeSpan time)
    {
        for (var read = 0; read < time.TotalMinutes / 10; read++)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            await Get(refresh: true);
        }
        var work = _repos.Peek(Origin)!;
        return (work.PullRequests[0].StillSince, WorkStages.IsStalled(work.PullRequests[0], work));
    }

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    [Fact]
    public async Task AGapWithoutReads_SaysNothingAboutWhatHappenedInIt_UnlessItWasStalledBefore()
    {
        _gh.Body = Work(Pr(Checks(1, 0)));
        await Get();
        _time.Advance(TimeSpan.FromHours(15));
        var began = NowMs;
        Assert.Equal((began, false), await AfterARead());
        Assert.Equal((began, false), await ReadFor(TimeSpan.FromMinutes(50)));
        Assert.Equal((began, true), await ReadFor(TimeSpan.FromMinutes(10)));
        _time.Advance(TimeSpan.FromHours(15));
        Assert.Equal((began, true), await AfterARead());
    }

    private async Task<(long? Since, bool Stalled)> AfterARead()
    {
        await Get(refresh: true);
        return await ReadFor(TimeSpan.Zero);
    }

    [Fact]
    public async Task ACheckThatStartsAfterALongWait_HasMoved()
    {
        _gh.Body = Work(Pr(Checks(1, 0)));
        await Get();
        Assert.False((await ReadFor(TimeSpan.FromMinutes(50))).Stalled);
        _gh.Body = Work(Pr(Checks(0, 1)));
        Assert.Equal((NowMs + 600_000, false), await ReadFor(TimeSpan.FromMinutes(10)));
        Assert.False((await ReadFor(TimeSpan.FromMinutes(20))).Stalled);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    public async Task AJobThatRuns_IsStalledOnlyPastTheSixHoursGitHubGivesIt(int queued, int inProgress)
    {
        _gh.Body = Work(Pr(Checks(queued, inProgress)));
        var began = NowMs;
        await Get();
        Assert.Equal((began, false), await ReadFor(TimeSpan.FromHours(2)));
        Assert.Equal((began, false), await ReadFor(TimeSpan.FromMinutes(230)));
        Assert.Equal((began, true), await ReadFor(TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("checkRunCountsByState", "QUEUED", 0)]
    [InlineData("checkRunCountsByState", "WAITING", 0)]
    [InlineData("checkRunCountsByState", "IN_PROGRESS", 1)]
    [InlineData("checkRunCountsByState", "SOMETHING_NEW", 1)]
    [InlineData("statusContextCountsByState", "EXPECTED", 0)]
    [InlineData("statusContextCountsByState", "PENDING", 1)]
    [InlineData("checkRunCountsByState", "SUCCESS", 0)]
    public async Task WhatMayRun_IsToldFromWhatWaitsForItsStart(string list, string state, int inProgress)
    {
        var other = list[0] == 'c' ? "statusContextCountsByState" : "checkRunCountsByState";
        _gh.Body = Work(Pr($$"""{"{{list}}":[{"state":"{{state}}","count":1}],"{{other}}":[],"nodes":[]}"""));
        Assert.Equal(inProgress, (await Get()).PullRequests[0].Checks.InProgress);
    }

    [Fact]
    public async Task APageThatKeepsFailing_LeavesItsPullRequestsTheAgeTheyHave_AndTheAnswerSaysIt()
    {
        _gh.Body = Work(Pr(), after: "c1");
        _gh.Instead = a => a.Contains("after=c1") ? new(Work(Numbered(13)), "", 0) : null;
        var first = await Get();
        Assert.DoesNotContain("readAt", JsonSerializer.Serialize(first.PullRequests));
        _gh.Instead = PageFails;
        for (var read = 0; read < 3; read++)
        {
            _time.Advance(GitHubRepos.FurtherEvery);
            await Get(refresh: true);
        }
        var work = _repos.Peek(Origin)!;
        Assert.Equal([(12, null), (13, first.ReadAt)], work.PullRequests.Select(p => (p.Number, p.ReadAt)));
        Assert.Contains($"\"readAt\":{first.ReadAt}", JsonSerializer.Serialize(work.PullRequests[1]));
        // What is said of one of them elsewhere is as old as it is.
        var (_, agents) = NeedsYou.Decide(new([], [], []), [new NeedsYou.Work("k", "web", work, [])]);
        Assert.Equal([(12, work.ReadAt), (13, first.ReadAt)], agents.OrderBy(a => a.Number).Select(a => (a.Number!.Value, a.ReadAt)));
    }

    [Theory]
    [InlineData("2026-12-02T10:00:00Z", 1)]
    [InlineData("2026-12-23T11:58:00Z", 2)]
    public async Task WhetherItCanMerge_IsWaitedForOnlyAfterAPush(string updated, int reads)
    {
        _gh.Body = Work(Pr(mergeable: "UNKNOWN").Replace("2026-12-02T10:00:00Z", updated));
        await Background();
        _time.Advance(TimeSpan.FromMinutes(1));
        await Get();
        Assert.Equal(reads, _gh.Reads);
    }

    [Fact]
    public async Task NobodyWaiting_ARefreshRightAfterARead_OnlyAsksWhetherAnythingChanged()
    {
        await Background(refresh: true);
        await Background(refresh: true);
        Assert.Equal((1, 3), (_gh.Reads, _gh.Calls));
        _gh.ETag = "W/\"two\"";
        await Background(refresh: true);
        Assert.Equal(2, _gh.Reads);
        _time.Advance(GitHubRepos.RefreshGap);
        await Background(refresh: true);
        Assert.Equal(3, _gh.Reads);
    }

    [Fact]
    public async Task ReadsNobodyWaitsFor_HaveABudgetOfTheirOwn_AndOneHeldBackSaysSo()
    {
        await Background();
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background("github.com/acme/b");
        var (reads, calls) = (_gh.Reads, _gh.Calls);

        // One that was never read is not even asked about; one that was stays as it is, with its age.
        await Background("github.com/acme/c");
        Assert.Equal((reads, calls), (_gh.Reads, _gh.Calls));
        var held = _repos.Peek("github.com/acme/c")!;
        Assert.Equal((GitHubWorkStates.RateLimited, null, false), (held.State, held.ReadAt, string.IsNullOrEmpty(held.Text)));
        _gh.ETag = "W/\"two\"";
        _time.Advance(TimeSpan.FromMinutes(10));
        await Background();
        held = _repos.Peek(Origin)!;
        Assert.Equal((GitHubWorkStates.RateLimited, 1, reads), (held.State, held.PullRequests.Count, _gh.Reads));
        Assert.Equal(_time.GetUtcNow().AddMinutes(-10).ToUnixTimeMilliseconds(), held.ReadAt);
        Assert.Equal(_time.GetUtcNow().AddMinutes(50).ToUnixTimeMilliseconds(), held.ResumesAt);

        // Whoever waits is served, that same minute.
        Assert.Equal((GitHubWorkStates.Ok, _time.GetUtcNow().ToUnixTimeMilliseconds()), ((await Get()).State, (await Get()).ReadAt));

        _time.Advance(TimeSpan.FromMinutes(50));
        await Background("github.com/acme/c");
        Assert.Equal(GitHubWorkStates.Ok, _repos.Peek("github.com/acme/c")!.State);
    }

    [Fact]
    public async Task HeldBack_ARepositoryKnownToHaveChanged_IsNotAskedAgainUntilItCanBeRead()
    {
        await Background();
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background("github.com/acme/b");
        _gh.ETag = "W/\"two\"";
        _time.Advance(TimeSpan.FromMinutes(10));
        await Background();
        var (reads, calls) = (_gh.Reads, _gh.Calls);
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(GitHubRepos.Fresh);
            await Background();
        }
        Assert.Equal((reads, calls, GitHubWorkStates.RateLimited), (_gh.Reads, _gh.Calls, _repos.Peek(Origin)!.State));

        // Whoever waits is served, and after that it is asked about as before.
        Assert.Equal(GitHubWorkStates.Ok, (await Get()).State);
        Assert.Equal(reads + 1, _gh.Reads);
        calls = _gh.Calls;
        _time.Advance(GitHubRepos.Fresh);
        await Background();
        Assert.Equal((reads + 1, calls + 1, GitHubWorkStates.Ok), (_gh.Reads, _gh.Calls, _repos.Peek(Origin)!.State));
    }

    [Fact]
    public async Task HeldBack_WhatIsWrongWithTheLogin_IsStillSaid()
    {
        await Background();
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background("github.com/acme/b");
        _gh.ETag = "W/\"two\"";
        _time.Advance(TimeSpan.FromMinutes(10));
        await Background();
        Assert.Equal(GitHubWorkStates.RateLimited, _repos.Peek(Origin)!.State);
        _gh.Installed = false;
        Assert.Equal(GitHubWorkStates.NotInstalled, (await Get()).State);
        _time.Advance(GitHubRepos.Fresh);
        await Background();
        Assert.Equal(GitHubWorkStates.NotInstalled, _repos.Peek(Origin)!.State);
    }

    [Fact]
    public async Task HeldBack_ARepositoryKnownToHaveChanged_IsReadOnceThereIsRoomAgain()
    {
        await Background();
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background("github.com/acme/b");
        _gh.ETag = "W/\"two\"";
        _time.Advance(TimeSpan.FromMinutes(10));
        await Background();
        var reads = _gh.Reads;
        _time.Advance(TimeSpan.FromMinutes(50));
        await Background();
        Assert.Equal((reads + 1, GitHubWorkStates.Ok), (_gh.Reads, _repos.Peek(Origin)!.State));
    }

    [Fact]
    public async Task LookingAgainAtWhatDidNotChange_LeavesHalfTheBudgetToTheOthers()
    {
        await Background();
        _time.Advance(GitHubRepos.BackgroundFullEvery);
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background();
        Assert.Equal((2, GitHubWorkStates.RateLimited), (_gh.Reads, _repos.Peek(Origin)!.State));
        await Background("github.com/acme/b");
        Assert.Equal(GitHubWorkStates.Ok, _repos.Peek("github.com/acme/b")!.State);
    }

    [Fact]
    public async Task BusyRepositories_LeaveAQuarterOfTheBudget_ToThoseNeverReadOrNotForLong()
    {
        await Background("github.com/acme/quiet");
        _time.Advance(GitHubRepos.LongUnread);
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 4);
        // Something changes there every time.
        for (var i = 0; i < 6; i++)
        {
            _gh.ETag = $"W/\"{i}\"";
            await Background("github.com/acme/busy");
            _time.Advance(GitHubRepos.Fresh);
        }
        Assert.Equal((4, GitHubWorkStates.RateLimited), (_gh.Reads, _repos.Peek("github.com/acme/busy")!.State));
        _gh.Body = Work(Pr());
        await Background("github.com/acme/quiet");
        await Background("github.com/acme/new");
        Assert.Equal((GitHubWorkStates.Ok, GitHubWorkStates.Ok), (_repos.Peek("github.com/acme/quiet")!.State, _repos.Peek("github.com/acme/new")!.State));
        Assert.Equal(6, _gh.Reads);
    }

    [Fact]
    public async Task ARepositoryInWhichNothingChanged_IsNotHeldBackWithoutEnd()
    {
        await Background();
        _time.Advance(GitHubRepos.LongUnchanged - GitHubRepos.Fresh);
        _gh.Body = Work(Pr(), cost: GitHubRepos.BackgroundPoints / 2);
        await Background("github.com/acme/a");
        await Background();
        Assert.Equal(GitHubWorkStates.RateLimited, _repos.Peek(Origin)!.State);
        _time.Advance(GitHubRepos.Fresh);
        await Background();
        Assert.Equal(GitHubWorkStates.Ok, _repos.Peek(Origin)!.State);
    }

    [Fact]
    public async Task WhenTheLoginRunsLow_OnlyThoseWhoWaitStillRead()
    {
        _gh.Body = Work(Pr(), remaining: 2 * GitHubRepos.KeepPoints - 1);
        await Background();
        await Background("github.com/acme/other");
        Assert.Equal((1, GitHubWorkStates.RateLimited), (_gh.Reads, _repos.Peek("github.com/acme/other")!.State));
        Assert.Equal(GitHubWorkStates.Ok, (await Get("github.com/acme/other")).State);
        _gh.Body = Work(Pr());
        _time.Advance(TimeSpan.FromHours(1)); // GitHub filled it up
        await Background("github.com/acme/third");
        Assert.Equal(GitHubWorkStates.Ok, _repos.Peek("github.com/acme/third")!.State);
    }

    [Fact]
    public async Task AChange_ARefresh_AndARunningCheck_EachReadAgain()
    {
        await Get();
        _time.Advance(GitHubRepos.Fresh);
        _gh.ETag = "W/\"two\"";
        _gh.Body = Work(Pr("""{"checkRunCountsByState":[{"state":"QUEUED","count":1}],"statusContextCountsByState":[],"nodes":[]}"""));
        await Get();
        Assert.Equal(2, _gh.Reads);
        _time.Advance(GitHubRepos.Fresh); // unchanged, but a check was under way
        _gh.Body = Work(Pr());
        await Get();
        Assert.Equal(3, _gh.Reads);
        await Get(refresh: true);
        Assert.Equal(4, _gh.Reads);
    }

    [Fact]
    public async Task ACheckRunAgain_WhichChangesNoPullRequest_ShowsWithinFiveMinutes_AndReadAtSaysHowOldChecksAre()
    {
        await Get();
        _gh.Body = Work(Pr("""{"checkRunCountsByState":[{"state":"FAILURE","count":1}],"statusContextCountsByState":[],"nodes":[]}"""));
        _time.Advance(GitHubRepos.Fresh);
        var before = await Get();
        Assert.Equal(("passed", true), (before.PullRequests[0].Checks.State, before.ReadAt < before.CheckedAt));
        _time.Advance(GitHubRepos.FullEvery - GitHubRepos.Fresh);
        Assert.Equal("failed", (await Get()).PullRequests[0].Checks.State);
    }

    [Fact]
    public async Task APullRequestJustChangedWithoutChecks_IsReadAgain_ForTheyMayBeAboutToStart()
    {
        const string none = """{"checkRunCountsByState":[],"statusContextCountsByState":[],"nodes":[]}""";
        _gh.Body = Work(Pr(none).Replace("2026-12-02T10:00:00Z", "2026-12-23T11:59:00Z"));
        await Get();
        _time.Advance(GitHubRepos.Fresh);
        await Get();
        Assert.Equal(2, _gh.Reads);
        _time.Advance(GitHubRepos.ChecksStartWithin); // that long without any: it has none
        await Get();
        var reads = _gh.Reads;
        _time.Advance(GitHubRepos.Fresh);
        await Get();
        Assert.Equal(reads, _gh.Reads);
    }

    [Fact]
    public async Task MergedPullRequests_AreInTheOrderTheyWereMerged()
    {
        const string old = """{"number":9,"title":"Old",""";
        _gh.Body = Work(Pr()).Replace(old, """{"number":8,"title":"Older","headRefName":"o","createdAt":"2026-11-01T00:00:00Z","mergedAt":"2026-11-02T00:00:00Z"},""" + old);
        Assert.Equal([9, 8], (await Get()).Merged.Select(m => m.Number));
    }

    [Fact]
    public async Task TheAllowanceOfTheQuestion_IsKeptToo()
    {
        _gh.Instead = a => a[1] == "graphql" ? null
            : new("HTTP/2.0 200 OK\r\nX-Ratelimit-Limit: 5000\r\nX-Ratelimit-Remaining: 900\r\nX-Ratelimit-Reset: "
                + _time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds() + "\r\n\r\n[]", "", 0);
        await Get();
        var paused = await Get(refresh: true);
        Assert.Equal((GitHubWorkStates.RateLimited, (long?)_time.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds()), (paused.State, paused.ResumesAt));
    }

    [Fact]
    public async Task AClockThatIsWrong_HoldsNothingBackForLongerThanAnHour()
    {
        _gh.Body = Work(Pr(), remaining: 900).Replace("2026-12-23T13:00:00Z", "2027-12-23T13:00:00Z");
        await Get();
        Assert.Equal(_time.GetUtcNow().Add(GitHubRepos.MaxPause).ToUnixTimeMilliseconds(), (await Get(refresh: true)).ResumesAt);
    }

    [Fact]
    public async Task AnEntityTagIsTakenFromTheHeadersOnly()
    {
        await Get();
        _time.Advance(GitHubRepos.Fresh);
        await Get();
        Assert.Contains("If-None-Match: W/\"one\"", _gh.Last);
    }

    [Fact]
    public async Task TheUsersPointsAreKept_ForEveryRepository_AndForRefresh_UntilGitHubFillsThemUp()
    {
        _gh.Body = Work(Pr(), remaining: 900);
        Assert.Equal(GitHubWorkStates.Ok, (await Get()).State);
        var calls = _gh.Calls;
        var refreshed = await Get(refresh: true);
        Assert.Equal((GitHubWorkStates.RateLimited, 1), (refreshed.State, refreshed.PullRequests.Count));
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 13, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), refreshed.ResumesAt);
        Assert.Equal(GitHubWorkStates.RateLimited, (await Get("github.com/acme/other")).State);
        Assert.Equal(calls, _gh.Calls);

        _gh.Body = Work(Pr());
        _time.Advance(TimeSpan.FromHours(1));
        var back = await Get();
        Assert.Equal((GitHubWorkStates.Ok, null, null), (back.State, back.Text, back.ResumesAt));
    }

    [Theory]
    [InlineData(4, "", "To get started with GitHub CLI, please run:  gh auth login", GitHubWorkStates.NotSignedIn)]
    [InlineData(1, "HTTP/2.0 401 Unauthorized\r\n\r\n{}", "gh: Bad credentials (HTTP 401)", GitHubWorkStates.NotSignedIn)]
    [InlineData(1, "HTTP/2.0 404 Not Found\r\n\r\n{}", "gh: Not Found (HTTP 404)", GitHubWorkStates.NotFound)]
    [InlineData(1, "HTTP/2.0 403 Forbidden\r\n\r\n{}", "gh: You have exceeded a secondary rate limit (HTTP 403)", GitHubWorkStates.RateLimited)]
    [InlineData(1, "", "error connecting to api.github.com /home/ann/secret", GitHubWorkStates.Error)]
    public async Task AFailure_SaysWhatToDo_KeepsTheLastLists_AndNeverShowsGhsOwnText(int exit, string stdout, string stderr, string state)
    {
        await Get();
        _time.Advance(GitHubRepos.Fresh);
        _gh.Instead = _ => new(stdout, stderr, exit);
        var work = await Get();
        Assert.Equal((state, 1), (work.State, work.PullRequests.Count));
        Assert.True(work.CheckedAt < _time.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.False(string.IsNullOrEmpty(work.Text));
        Assert.DoesNotContain("secret", work.Text);

        _gh.Instead = null;
        _time.Advance(GitHubRepos.PauseUnsaid);
        Assert.Equal((GitHubWorkStates.Ok, null), ((await Get()).State, (await Get()).Text));
    }

    [Fact]
    public async Task NoGh_AnUnreadableAnswer_AndAStoppedOne_AreSaid()
    {
        _gh.Installed = false;
        Assert.Equal(GitHubWorkStates.NotInstalled, (await Get()).State);
        _gh.Installed = true;
        _gh.Body = "<html>";
        Assert.Equal(GitHubWorkStates.Error, (await Get(refresh: true)).State);
        _gh.Body = Work(Pr());
        _gh.Instead = a => a[1] == "graphql" ? new(_gh.Body, "", -1, Complete: false) : null;
        Assert.Equal(GitHubWorkStates.Error, (await Get(refresh: true)).State);
    }

    [Fact]
    public async Task DataWithErrors_IsTheWork_MarkedPartial()
    {
        _gh.Body = Work(Pr(), errors: ""","errors":[{"type":"FORBIDDEN","message":"sso"}]""");
        var work = await Get();
        Assert.Equal((GitHubWorkStates.Ok, true, 1), (work.State, work.Partial, work.PullRequests.Count));
        _gh.Body = Work("", errors: ""","errors":[{"type":"FORBIDDEN"},{"message":"Something went wrong"}]""");
        work = await Get(refresh: true);
        Assert.Equal((GitHubWorkStates.Error, 1), (work.State, work.PullRequests.Count)); // the last lists, not the short ones
        _gh.Body = """{"data":{"repository":null},"errors":[{"type":"NOT_FOUND"}]}""";
        Assert.Equal(GitHubWorkStates.NotFound, (await Get(refresh: true)).State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/srv/git/web")]
    [InlineData("gitlab.com/group/sub/web")]
    [InlineData("github.com/acme/..")]
    [InlineData("-x.com/acme/web")]
    [InlineData("github.com/acme/web?x=1")]
    [InlineData("github.com/acme/web\n")]
    public async Task AnOriginThatIsNoGitHubRepository_IsNeverAskedAbout(string? origin)
    {
        Assert.Equal(GitHubWorkStates.NotGitHub, (await Get(origin)).State);
        Assert.Equal(0, _gh.Calls);
    }

    [Fact]
    public async Task AnotherHost_IsAskedOnlyWhenGhHasALoginForIt()
    {
        _gh.Instead = a => a[0] == "auth" ? new("", "You are not logged into any accounts on git.example.com", 1) : null;
        Assert.Equal(GitHubWorkStates.NotGitHub, (await Get("git.example.com/acme/web")).State);
        Assert.Equal((1, 0), (_gh.Calls, _gh.Reads));
        _gh.Instead = a => a[0] == "auth" ? new("", "", 0) : null;
        Assert.Equal(GitHubWorkStates.Ok, (await Get("git.example.com/acme/web", refresh: true)).State);
        Assert.Contains("git.example.com", _gh.Last);
        Assert.Equal(("github.com", "acme/web"), (GitHubRepos.Parse("ssh.github.com:443/acme/web")!.Value.Host, GitHubRepos.Parse("ssh.github.com:443/acme/web")!.Value.Full));
    }

    [Theory]
    [InlineData("git.example.com\n  X Timeout trying to log in to git.example.com account ann", true, GitHubWorkStates.Error)]
    [InlineData("git.example.com\n  X Failed to log in to git.example.com account ann\n  - The token is invalid.", true, GitHubWorkStates.NotSignedIn)]
    [InlineData("something else", true, GitHubWorkStates.Error)]
    [InlineData("", false, GitHubWorkStates.Error)]
    public async Task AnotherHost_ThatDoesNotAnswer_IsNotCalledOneWithoutALogin(string said, bool complete, string state)
    {
        _gh.Instead = a => a[0] == "auth" ? new("", said, 1, complete)
            : state == GitHubWorkStates.NotSignedIn ? new("HTTP/2.0 401 Unauthorized\r\n\r\n{}", "gh: Bad credentials (HTTP 401)", 1)
            : new("", "error connecting to git.example.com", 1);
        Assert.Equal(state, (await Get("git.example.com/acme/web")).State);
    }

    [Fact]
    public async Task ManyRepositories_ForgetTheOnesAskedLongestAgo()
    {
        await Get();
        for (var i = 0; i < GitHubRepos.MaxRepos; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            await Get($"github.com/acme/r{i}");
        }
        var before = _gh.Reads;
        await Get($"github.com/acme/r{GitHubRepos.MaxRepos - 1}");
        Assert.Equal(before, _gh.Reads);
        await Get();
        Assert.Equal(before + 1, _gh.Reads);
    }

    [Fact]
    public async Task TheMethod_FindsTheProject_AndRefusesPlainly()
    {
        var web = new ProjectEntry("origin:" + Origin, "git", "web", Origin, "/w/web", null, [], default, default, false);
        var sightings = new WorkSightings(null, _time);
        var (needsInput, earlier) = (false, true);
        var handler = new ProjectWorkRpcHandler(new HostWork(_gh, _time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>(
                [(new LiveTerminal("%1", "claude", "claude", needsInput ? "needs-input" : "working", default, null, "/w/web") { PlacedEarlier = earlier }, new ProjectRef(web.Key, "web", "git"),
                    new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "fix/login"))]),
            Asking = all => new([], [], [.. all.Select(t => new NeedsYou.Terminal(t.Terminal, t.Project))]),
            Sightings = sightings,
            Items = () => [.. Enumerable.Range(0, WorkPieces.MaxPieces + 5).Select(i => Queued(web.Key, i)), Queued("another", 1000)],
        })
        {
            Find = r => r switch { "web" => (web, []), "two" => (null, [web, web with { Key = "repo:/x" }]), _ => (null, []) },
        };
        static BacklogItem Queued(string project, int i) => new()
            { Id = $"bl_{i}", Project = project, ProjectName = "web", Agent = "claude", Prompt = "p", Title = "t" };
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        async Task<JsonElement> Call(object args)
        {
            var start = output.Length;
            await handler.HandleAsync("project.work", client, new JsonRpcRequest(1, "project.work", JsonSerializer.SerializeToElement(args)), CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray(), (int)start, (int)(output.Length - start))).RootElement.Clone();
        }

        var result = (await Call(new { project = "web" })).GetProperty("result");
        Assert.Equal("origin:" + Origin, result.GetProperty("key").GetString());
        Assert.Equal(12, result.GetProperty("github").GetProperty("pullRequests")[0].GetProperty("number").GetInt32());
        Assert.Equal("not-installed", result.GetProperty("tasks").GetProperty("state").GetString());
        // The branch joins the terminal and the pull request; a list cut short still says how many there are.
        var pieces = result.GetProperty("pieces");
        Assert.Equal("branch:fix/login", pieces[0].GetProperty("id").GetString());
        Assert.Equal(12, pieces[0].GetProperty("pullRequests")[0].GetProperty("number").GetInt32());
        Assert.Equal((WorkPieces.MaxPieces, WorkPieces.MaxPieces + 6), (pieces.GetArrayLength(), result.GetProperty("piecesTotal").GetInt32()));
        // Placing an agent is a sighting of it, but not where only an earlier answer of its folder places it.
        Assert.Empty(sightings.Of(web.Key));
        earlier = false;
        pieces = (await Call(new { project = "web" })).GetProperty("result").GetProperty("pieces");
        Assert.Equal(["%1 fix/login"], sightings.Of(web.Key).Select(s => $"{s.ProcessId} {s.Branch}"));
        Assert.Equal(0, pieces[0].GetProperty("earlier").GetArrayLength());
        Assert.Equal(("merge", "working"), (pieces[0].GetProperty("stage").GetProperty("at").GetString(), pieces[0].GetProperty("stage").GetProperty("state").GetString()));
        needsInput = true;
        var again = (await Call(new { project = "web", refresh = true })).GetProperty("result");
        Assert.Equal("waits-for-user", again.GetProperty("pieces")[0].GetProperty("stage").GetProperty("state").GetString());
        Assert.Equal(2, _gh.Reads);
        foreach (var (args, reason) in new (object, string)[] { (new { project = "x" }, "not-found"), (new { project = "two" }, "ambiguous"), (new { project = "" }, "bad-request"), (new { }, "bad-request") })
            Assert.Equal(reason, (await Call(args)).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }
}
