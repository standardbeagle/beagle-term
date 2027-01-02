using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The rule for "Ready to run", without a clock, a store or git (docs/design/backlog/READY.md).</summary>
public class BacklogReadinessTests
{
    private static readonly DateTime Now = new(2026, 5, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SharedFiles Shared = SharedFiles.For([new("docs/states/", "Generate them again.")]);

    private static WorkPlan Plan(string[] touches, string[]? reliesOn = null, string[]? dependsOn = null, string[]? questions = null) => new()
    {
        Revision = 1, Summary = "s", Touches = touches, ReliesOn = reliesOn ?? [], DependsOn = dependsOn ?? [], Questions = questions ?? [],
        CheckedCommit = "c1", CheckedAt = Now, WrittenBy = "claude", WrittenAt = Now,
    };

    private static PlannedItem Item(string id, WorkPlan? plan, bool holds = false, bool landed = false, string repository = "r", string[]? changed = null) =>
        new(id, repository, plan, holds, changed ?? [], landed);

    /// <summary>That many files of <c>src</c>.</summary>
    private static string[] Files(int count) => [.. Enumerable.Range(0, count).Select(i => $"src/{i}.cs")];
    private const int TooMany = BacklogReadiness.MaxCommonFiles + 1;

    private static ReadyVerdict Weigh(PlannedItem item, params PlannedItem[] others) => BacklogReadiness.Weigh(item, [item, .. others], Shared);

    [Theory]
    [InlineData("./src/a.cs", "src/a.cs")]
    [InlineData("src\\sub\\", "src/sub")]
    [InlineData(".", "")]
    [InlineData("/etc/passwd", null)]
    [InlineData("C:/x", null)]
    [InlineData("src/../../x", null)]
    [InlineData("src/*.cs", null)]
    [InlineData("  ", null)]
    public void Normalize_KeepsOnlyPathsInsideTheRepository(string path, string? expected) => Assert.Equal(expected, WorkArea.Normalize(path));

    [Theory]
    [InlineData("src", "src/a.cs", true)]
    [InlineData("src/a.cs", "SRC/A.cs", true)]
    [InlineData("src/a", "src/ab", false)]
    [InlineData("", "anything", true)]
    public void Meets_IsTheSamePathOrAFolderAroundIt(string a, string b, bool meets)
    {
        Assert.Equal(meets, WorkArea.Meets(a, b));
        Assert.Equal(meets, WorkArea.Meets(b, a));
    }

    [Fact]
    public void NoPlan_OpenQuestion_AndChangedCode_EachKeepAnItemEntered()
    {
        Assert.Equal(NotReady.NoPlan, Weigh(Item("a", null)).Why);
        Assert.Equal(new ReadyVerdict(NotReady.Question, null, "Which?"), Weigh(Item("a", Plan(["src"], questions: ["Which?"]))));
        var changed = Item("a", Plan(["src"]) with { ChangedSince = ["src/a.cs"] });
        Assert.Equal(new ReadyVerdict(NotReady.CodeChanged, null, "src/a.cs"), Weigh(changed));
        // Where nobody may look for now, it goes all the same; whoever starts it tells its agent.
        Assert.True(Weigh(changed with { ChecksSpent = true }).IsReady);
        // What else is in the way is said first: a look would be out of date by the time that is gone.
        Assert.Equal(NotReady.Overlaps, Weigh(changed, Item("b", Plan(Files(TooMany)), holds: true)).Why);
        Assert.Equal(NotReady.WaitsFor, Weigh(changed with { Plan = changed.Plan! with { DependsOn = ["b"] } }, Item("b", Plan(["lib"]))).Why);
        // One about to be looked at again keeps its files from those behind it.
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: TooMany), Weigh(Item("a", Plan(["src"])), Item("b", Plan(Files(TooMany))) with { Claims = true }));
    }

    [Fact]
    public void AnItemWaitsBehindWhatWasPutBack_HoweverFarUp_AndNotBehindWhatHoldsNobody()
    {
        static List<string> Before(PlannedItem item, params PlannedItem[] others) =>
            BacklogReadiness.PutBackBefore(item, others.Append(item).ToDictionary(i => i.Id));
        var back = Item("x", Plan(["x"])) with { Held = true, PutBack = true };
        var direct = Item("a", Plan(["a"], dependsOn: ["x"]));
        var second = Item("b", Plan(["b"], dependsOn: ["a"]));
        Assert.Equal(["x"], Before(direct, back));
        Assert.Equal(["x"], Before(second, direct, back));
        // By the overview's word, before it has a plan: behind what it waits for, and never for the put-back one itself.
        Assert.Equal(["x"], Before(Item("c", null) with { Needs = ["a"] }, direct, back));
        Assert.Empty(Before(Item("c", null) with { Needs = ["x"] }, back));
        Assert.Empty(Before(Item("c", null) with { Needs = ["a"], PlanAsked = true }, direct, back));
        // The nearest first, and on through one that is put back itself.
        Assert.Equal(["a", "x"], Before(second, direct with { Held = true, PutBack = true }, back));

        Assert.Empty(Before(direct, back with { PutBack = false })); // held for a move
        Assert.Empty(Before(direct, back with { Landed = true }));
        Assert.Empty(Before(direct, back with { GivenUp = true }));
        Assert.Empty(Before(second, direct with { Holds = true }, back)); // it is at work already
        // A circle, which no plan may make and an overview can, ends.
        Assert.Equal(["x"], Before(direct with { Plan = Plan(["a"], dependsOn: ["b", "x"]) }, second, back));
    }

    [Fact]
    public void WhatOneOnlyReliesOn_HoldsNeitherBack_HoweverMuchTheOtherChangesThere()
    {
        var (reads, writes) = (Item("a", Plan(["lib/a.cs"], reliesOn: ["src"])), Item("b", Plan(Files(10))));
        Assert.True(Weigh(reads, writes with { Holds = true }).IsReady);
        Assert.True(Weigh(writes, reads with { Holds = true }).IsReady);
        // Once that is on main, the plan is out of date all the same.
        Assert.Equal(["src/0.cs"], BacklogReadiness.Against(reads.Plan!, "c2", ["src/0.cs"], Shared, Now).ChangedSince);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(BacklogReadiness.MaxCommonFiles, true)]
    [InlineData(TooMany, false)]
    public void AFewCommonFiles_HoldNothingBack_AndMoreDo(int common, bool ready)
    {
        var (a, b) = (Item("a", Plan(["lib/a.cs", .. Files(common)])), Item("b", Plan(["lib/b.cs", .. Files(common)]), holds: true));
        var expected = ready ? ReadyVerdict.Ready : new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: common);
        Assert.Equal(expected, Weigh(a, b));
        // Named once more by what its agent has changed, it is the same file.
        Assert.Equal(expected, Weigh(a, b with { Changed = Files(common) }));
        // A folder around them is no more than the files the other one names in it.
        Assert.Equal(expected, Weigh(Item("a", Plan(["src"])), b));
    }

    [Fact]
    public void AnItemThatMayChangeAnyFile_GoesBesideNoOtherThatChangesOne()
    {
        var (all, one) = (Item("a", Plan([""])), Item("b", Plan(["src/a.cs"])));
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: 1), Weigh(all, one with { Holds = true }));
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "a"), Weigh(one, all with { Holds = true }));
        // Git could not say what its agent changed.
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "c"), Weigh(one, Item("c", Plan(["lib"]), holds: true, changed: [""])));
    }

    [Fact]
    public void AFolderThatBothName_IsOnePath_UntilMoreOfItIsKnownToBeCommon()
    {
        var a = Item("a", Plan(["src"]));
        Assert.True(Weigh(a, Item("b", Plan(["src"]), holds: true)).IsReady);
        Assert.True(Weigh(a, Item("b", Plan(["src"]), holds: true, changed: Files(BacklogReadiness.MaxCommonFiles))).IsReady);
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: TooMany), Weigh(a, Item("b", Plan(["src"]), holds: true, changed: Files(TooMany))));
    }

    [Fact]
    public void Overlap_IsOnlyWithWhatHoldsFiles_InTheSameRepository()
    {
        var a = Item("a", Plan(["src"]));
        Assert.True(Weigh(a, Item("b", Plan(Files(TooMany)))).IsReady);
        Assert.True(Weigh(a, Item("b", Plan(Files(TooMany)), holds: true, repository: "other")).IsReady);
        Assert.Equal(NotReady.Overlaps, Weigh(a, Item("b", Plan(Files(TooMany)), holds: true)).Why);
    }

    [Fact]
    public void WhatAnAgentChangedOutsideItsPlan_CountsToo()
    {
        var b = Item("b", Plan(["lib"]), holds: true, changed: Files(TooMany));
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: TooMany), Weigh(Item("a", Plan(["src"])), b));
    }

    [Fact]
    public void WorkWithoutAPlan_HoldsTheWholeRepository() =>
        Assert.Equal(new ReadyVerdict(NotReady.UnplannedWork, "b"), Weigh(Item("a", Plan(["src"])), Item("b", null, holds: true)));

    [Fact]
    public void WorkThatChangesNothing_WaitsForNobodysFiles_AndNobodyForIt_UntilItChangesOne()
    {
        var report = Item("a", Plan([]) with { ChangesNothing = true });
        Assert.True(Weigh(report, Item("b", Plan([""]), holds: true), Item("c", null, holds: true)).IsReady);
        Assert.True(Weigh(Item("b", Plan([""])), report with { Holds = true }).IsReady);

        var wrote = report with { Holds = true, Changed = Files(TooMany) };
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "a", CommonFiles: TooMany), Weigh(Item("b", Plan(["src"])), wrote));
        Assert.Equal(new ReadyVerdict(NotReady.Overlaps, "b", CommonFiles: TooMany), Weigh(wrote, Item("b", Plan(["src"]), holds: true)));
        // What it says it needs first, it waits for.
        Assert.Equal(new ReadyVerdict(NotReady.WaitsFor, "b"), Weigh(report with { Plan = report.Plan! with { DependsOn = ["b"] } }, Item("b", Plan(["lib"]))));
    }

    [Fact]
    public void ANeededItem_MustHaveLanded_AndMustBeKnown()
    {
        var a = Item("a", Plan(["src"], dependsOn: ["b"]));
        Assert.Equal(new ReadyVerdict(NotReady.WaitsFor, "b"), Weigh(a, Item("b", Plan(["lib"]))));
        Assert.True(Weigh(a, Item("b", Plan(["src"]), landed: true)).IsReady);
        Assert.Equal(new ReadyVerdict(NotReady.NeedsMissing, "b"), Weigh(a));
        Assert.Equal(new ReadyVerdict(NotReady.NeedsMissing, "b"), Weigh(a, Item("b", Plan(["lib"])) with { GivenUp = true }));
    }

    [Fact]
    public void SharedFiles_NeitherOverlapNorMakeAPlanWrong()
    {
        string[] pages = [.. Enumerable.Range(0, TooMany).Select(i => $"docs/states/{i}.md")];
        var a = Item("a", Plan(["src/a.cs", "web/package-lock.json", .. pages]));
        Assert.True(Weigh(a, Item("b", Plan(["src/b.cs", "web/package-lock.json", .. pages]), holds: true)).IsReady);
        var against = BacklogReadiness.Against(Plan(["web", "docs/states"]), "c2", ["web/package-lock.json", "docs/states/y.md"], Shared, Now.AddHours(1));
        Assert.Empty(against.ChangedSince);
        Assert.Equal("c2", against.CheckedCommit);
        // The folder around a shared file is not shared.
        Assert.Equal(NotReady.Overlaps, Weigh(Item("a", Plan(["docs"])), Item("b", Plan(["docs/a.md", "docs/b.md", "docs/c.md", "docs/d.md"]), holds: true)).Why);
        Assert.Equal("Mine.", SharedFiles.For([new("CHANGELOG.md", "Mine.")]).Of("CHANGELOG.md")!.Merge);
        // A folder at the root has no slash in it once the one at its end is taken off.
        var generated = SharedFiles.For([new("generated", "Generate it again.")]);
        Assert.NotNull(generated.Of("generated/api/a.ts"));
        Assert.Null(generated.Of("generated-by-hand/a.ts"));
    }

    [Fact]
    public void ANewerMain_KeepsAPlanItDoesNotReach_AndMarksOneItDoes()
    {
        var plan = Plan(["src"], reliesOn: ["config.json"]);
        var kept = BacklogReadiness.Against(plan, "c2", ["docs/a.md"], Shared, Now.AddHours(1));
        Assert.Equal(("c2", Now.AddHours(1)), (kept.CheckedCommit, kept.CheckedAt));
        var wrong = BacklogReadiness.Against(plan, "c2", ["docs/a.md", "config.json"], Shared, Now);
        Assert.Equal("c1", wrong.CheckedCommit);
        Assert.Equal(["config.json"], wrong.ChangedSince);
        Assert.Equal(["config.json", "src/a.cs"], BacklogReadiness.Against(wrong, "c3", ["src/a.cs"], Shared, Now).ChangedSince);
        // Nothing but a look clears the mark, whatever main does next.
        Assert.Equal(wrong, BacklogReadiness.Against(wrong, "c3", ["docs/b.md"], Shared, Now));
    }

    [Fact]
    public void AFileSharedAfterThePlanWasMarked_NoLongerCounts()
    {
        var plan = Plan(["src", "docs"]) with { ChangedSince = ["docs/states/x.md"] };
        Assert.True(Weigh(Item("a", plan)).IsReady);
        var both = plan with { ChangedSince = ["docs/states/x.md", "src/a.cs"] };
        Assert.Equal(new ReadyVerdict(NotReady.CodeChanged, null, "src/a.cs"), Weigh(Item("a", both)));

        var fits = BacklogReadiness.Against(plan, "c2", ["docs/states/x.md"], Shared, Now.AddHours(1));
        Assert.Equal(("c2", 0), (fits.CheckedCommit, fits.ChangedSince.Count));
        var still = BacklogReadiness.Against(both, "c2", ["docs/states/x.md", "src/a.cs"], Shared, Now);
        Assert.Equal("c1", still.CheckedCommit);
        Assert.Equal(["src/a.cs"], still.ChangedSince);
        // Git could not say which files changed: that is not a shared one.
        Assert.Equal(NotReady.CodeChanged, Weigh(Item("a", plan with { ChangedSince = [""] })).Why);
    }

    [Fact]
    public void AnAgentLooksAgain_OnlySoOften()
    {
        var checks = new PlanChecks(3, TimeSpan.FromHours(24), TimeSpan.FromMinutes(30));
        Assert.Equal(Now, checks.NextAt([], Now));
        Assert.Equal(Now.AddMinutes(20), checks.NextAt([Now.AddMinutes(-10)], Now));
        DateTime[] three = [Now.AddHours(-20), Now.AddHours(-5), Now.AddHours(-1)];
        Assert.Equal(Now.AddHours(4), checks.NextAt(three, Now));
        Assert.True(checks.NextAt(three, Now.AddHours(4)) <= Now.AddHours(4));
    }
}
