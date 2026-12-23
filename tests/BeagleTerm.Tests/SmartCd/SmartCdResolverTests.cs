using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.SmartCd;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>What the words after <c>cd</c> mean: an exact project name first, then frecency, then fuzzy projects.</summary>
public class SmartCdResolverTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ProjectEntry Project(string name, params string[] roots) => new(
        Key: $"origin:example/{name}", Kind: ProjectRegistry.KindGit, Name: name, OriginUrl: null, MainRoot: roots[0], Folder: null,
        Checkouts: roots.Select((r, i) => new ProjectCheckout(r, roots[0], "main", false, i > 0, T0.AddMinutes(i))).ToList(),
        FirstSeen: T0, LastActive: T0, Pinned: false);

    private static List<(ProjectEntry, SmartCdHost?)> Local(params ProjectEntry[] projects) =>
        projects.Select(p => (p, (SmartCdHost?)null)).ToList();

    private static readonly SmartCdHost Devbox = new("me@devbox:22", "workspace", "workspace://me@devbox", "devbox");

    private static SmartCdCandidate Frecent(string path, double score) => new(path, SmartCdSources.Frecency, score);

    private static Func<SmartCdCandidate, double> Scores(params (string Path, double Score)[] known) =>
        c => known.FirstOrDefault(k => k.Path == c.Path).Score;

    [Fact]
    public void SameHost_ExactProjectName_GoesToItsCheckout()
    {
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), Local(Project("agnt", "/w/core/agnt")), interactive: false);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal("/w/core/agnt", r.Target!.Path);
        Assert.Equal(SmartCdSources.Project, r.Target.Source);
    }

    [Fact]
    public void ExactProjectName_BeatsAFuzzyFrecencyMatch()
    {
        // zoxide would pick /w/agnt-docs (it is visited more); the project named exactly "agnt" wins.
        var r = SmartCdResolver.Decide(["agnt"], [Frecent("/w/agnt-docs", 40)], Scores(("/w/agnt-docs", 40)),
            Local(Project("agnt", "/w/core/agnt"), Project("agnt-docs", "/w/agnt-docs")), interactive: false);
        Assert.Equal("/w/core/agnt", r.Target!.Path);
    }

    private static SmartCdCandidate Above(string path) => new(path, SmartCdSources.Above, 0);

    [Fact]
    public void AFolderAbove_ComesAfterAnExactProject_AndBeforeFrecencyAndFuzzyProjects()
    {
        var fuzzy = Local(Project("personal-site", "/w/personal-site"));
        // Even a much-visited folder of exactly that name elsewhere: where the user is decides.
        var r = SmartCdResolver.Decide(["personal"], [Frecent("/x/personal", 90)], Scores(), fuzzy, false, above: [Above("/w/personal")]);
        Assert.Equal((SmartCdVerdict.Go, "/w/personal", SmartCdSources.Above), (r.Verdict, r.Target!.Path, r.Target.Source));

        var exact = SmartCdResolver.Decide(["personal"], [], Scores(), Local(Project("personal", "/p/personal")), false, above: [Above("/w/personal")]);
        Assert.Equal("/p/personal", exact.Target!.Path);
    }

    [Fact]
    public void AFolderBelowTheRoot_YieldsToAVisitedOneOfExactlyThatName()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var tmp = Above(Path.Combine(root, "tmp"));
        Assert.Equal("/w/a/Tmp", SmartCdResolver.Decide(["tmp"], [Frecent("/w/a/Tmp", 1)], Scores(), [], false, above: [tmp]).Target!.Path);
        Assert.Equal(tmp.Path, SmartCdResolver.Decide(["tmp"], [Frecent("/w/tmpfiles", 90)], Scores(), [], false, above: [tmp]).Target!.Path);
        Assert.Equal(tmp.Path, SmartCdResolver.Decide(["tmp"], [], Scores(), [], false, above: [tmp]).Target!.Path);
    }

    [Fact]
    public void AFolderAbove_ComesBeforeAProjectOnlyOnAnotherHost()
    {
        var remote = new List<(ProjectEntry, SmartCdHost?)> { (Project("personal", "/home/me/personal"), Devbox) };
        var r = SmartCdResolver.Decide(["personal"], [], Scores(), remote, false, above: [Above("/w/personal")]);
        Assert.Equal((SmartCdVerdict.Go, "/w/personal"), (r.Verdict, r.Target!.Path));
        Assert.Null(r.Target.Host);
        var picker = SmartCdResolver.Decide(["personal"], [], Scores(), remote, true, above: [Above("/w/personal")]);
        Assert.Equal([null, Devbox], picker.Candidates.Select(c => c.Host));

        // Checked out here too: a project, as before. Directly below the root: the other host's project.
        var both = Local(Project("personal", "/p/personal"));
        both.AddRange(remote);
        Assert.Equal(SmartCdVerdict.Pick, SmartCdResolver.Decide(["personal"], [], Scores(), both, false, above: [Above("/w/personal")]).Verdict);
        var belowRoot = Above(Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "personal"));
        Assert.Equal(Devbox, SmartCdResolver.Decide(["personal"], [], Scores(), remote, false, above: [belowRoot]).Target!.Host);
    }

    [Fact]
    public void ThePicker_ListsTheFoldersAbove_AfterTheProjectOfThatName()
    {
        var r = SmartCdResolver.Decide(["agnt"], [Frecent("/x/agnt", 9)], Scores(), Local(Project("agnt", "/w/agnt")), true,
            above: [Above("/w/agnt/"), Above("/agnt")]);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal(["/w/agnt", "/agnt", "/x/agnt"], r.Candidates.Select(c => c.Path));
    }

    [Fact]
    public void SeveralWorktrees_NearEqual_AreOfferedNotGuessed()
    {
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(("/w/agnt", 4), ("/w/agnt-wt", 3)),
            Local(Project("agnt", "/w/agnt", "/w/agnt-wt")), interactive: false);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal(["/w/agnt", "/w/agnt-wt"], r.Candidates.Select(c => c.Path));
    }

    [Fact]
    public void SeveralWorktrees_OneClearlyMostVisited_IsGoneTo()
    {
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(("/w/agnt", 2), ("/w/agnt-wt", 12)),
            Local(Project("agnt", "/w/agnt", "/w/agnt-wt")), interactive: false);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal("/w/agnt-wt", r.Target!.Path);
    }

    [Fact]
    public void AnAmbiguousName_TwoDifferentProjects_IsOffered()
    {
        var other = Project("agnt", "/x/agnt") with { Key = "origin:other/agnt" };
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), Local(Project("agnt", "/w/agnt"), other), interactive: false);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void WithoutAProjectName_TheBestFrecencyMatchWins_AsZ()
    {
        var r = SmartCdResolver.Decide(["src"], [Frecent("/w/a/src", 10), Frecent("/w/b/src", 9)], Scores(), [], interactive: false);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal("/w/a/src", r.Target!.Path);
    }

    [Fact]
    public void FuzzyProject_IsTheLastResort()
    {
        var r = SmartCdResolver.Decide(["gnt"], [], Scores(), Local(Project("agnt", "/w/core/agnt")), interactive: false);
        Assert.Equal("/w/core/agnt", r.Target!.Path);
    }

    [Fact]
    public void Nothing_IsNone()
    {
        var r = SmartCdResolver.Decide(["nope"], [], Scores(), Local(Project("agnt", "/w/core/agnt")), interactive: false);
        Assert.Equal(SmartCdVerdict.None, r.Verdict);
    }

    [Fact]
    public void Interactive_AlwaysOffers_EverySourceOnce()
    {
        var r = SmartCdResolver.Decide(["agnt"], [Frecent("/w/core/agnt", 8), Frecent("/w/agnt-docs", 2)], Scores(("/w/core/agnt", 8)),
            Local(Project("agnt", "/w/core/agnt")), interactive: true);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal(["/w/core/agnt", "/w/agnt-docs"], r.Candidates.Select(c => c.Path));
    }

    [Fact]
    public void AnUnusableCheckout_IsNeverOffered()
    {
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), Local(Project("agnt", "/w/agnt", "/w/gone-wt")), interactive: false,
            usable: c => c.Path != "/w/gone-wt");
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal("/w/agnt", r.Target!.Path);
    }

    [Fact]
    public void ThePicker_IsBounded()
    {
        var roots = Enumerable.Range(0, 20).Select(i => $"/w/agnt-{i}").ToArray();
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), Local(Project("agnt", roots)), interactive: false);
        Assert.Equal(SmartCdResolver.MaxChoices, r.Candidates.Count);
    }

    // ---- other hosts ----------------------------------------------------------------------------

    [Fact]
    public void CrossHost_AProjectOnlyOnAnotherHost_IsGoneTo_ThereNotHere()
    {
        var projects = Local(Project("web", "/w/web"));
        projects.Add((Project("agnt", "/home/me/work/core/agnt"), Devbox));
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), projects, interactive: false);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal(Devbox, r.Target!.Host);
        Assert.Equal("/home/me/work/core/agnt", r.Target.Path);
    }

    [Fact]
    public void CrossHost_TheSameProjectOnTwoHosts_NeitherClearlyMoreVisited_IsOffered()
    {
        var projects = Local(Project("agnt", "/w/agnt"));
        projects.Add((Project("agnt", "/home/me/agnt"), Devbox));
        var r = SmartCdResolver.Decide(["agnt"], [], Scores(), projects, interactive: false);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal([null, Devbox], r.Candidates.Select(c => c.Host));
    }

    [Fact]
    public void CrossHost_TheCheckoutVisitedClearlyMore_Wins_WhereverItIs()
    {
        var projects = Local(Project("agnt", "/w/agnt"));
        projects.Add((Project("agnt", "/home/me/agnt"), Devbox));
        Func<SmartCdCandidate, double> scores = c => c.Host is null ? 1 : 12;
        var r = SmartCdResolver.Decide(["agnt"], [], scores, projects, interactive: false);
        Assert.Equal(Devbox, r.Target!.Host);
    }

    [Fact]
    public void CrossHost_ThisHostsFrecency_BeatsAnotherHostsFuzzyProject()
    {
        var projects = new List<(ProjectEntry, SmartCdHost?)> { (Project("agnt-tools", "/home/me/agnt-tools"), Devbox) };
        var r = SmartCdResolver.Decide(["agnt"], [Frecent("/w/agnt", 3)], Scores(), projects, interactive: false);
        Assert.Null(r.Target!.Host);
        Assert.Equal("/w/agnt", r.Target.Path);
    }

    [Fact]
    public void CrossHost_AnotherHostsFrecency_IsTheLastResort()
    {
        var r = SmartCdResolver.Decide(["notes"], [], Scores(), [], interactive: false,
            otherHostsFrecency: [new SmartCdCandidate("/home/me/notes", SmartCdSources.Frecency, 9, Host: Devbox)]);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal(Devbox, r.Target!.Host);
    }
}
