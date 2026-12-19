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

    private static List<(ProjectEntry, string?, string?)> Local(params ProjectEntry[] projects) =>
        projects.Select(p => (p, (string?)null, (string?)null)).ToList();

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
}
