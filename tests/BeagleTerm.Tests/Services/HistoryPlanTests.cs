using BeagleTerm.PowerShell.Git;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>A draft must survive the branch moving under it, and must never lose a commit by doing so.</summary>
public sealed class HistoryPlanTests
{
    [Theory]
    [InlineData("a b c", "", "a b c", "a b c", "")]
    [InlineData("b a+c", "", "a b c", "b a+c", "")]
    // Newer than all the plan knows: last.
    [InlineData("b a", "", "a b c d", "b a c d", "")]
    // Appeared in the middle: after the commit it follows, wherever that is now.
    [InlineData("c a", "", "a x y c", "c a x y", "")]
    [InlineData("b+a c", "", "a x b c", "b+a x c", "")]
    // The commit it follows was dropped, or there is none: after the one before that, or first.
    [InlineData("c a", "b", "a b x c", "c a x", "b")]
    [InlineData("c", "a", "a x c", "x c", "a")]
    [InlineData("b", "", "x b", "x b", "")]
    // Left the branch.
    [InlineData("a+x x2 b", "x3", "a b", "a b", "")]
    [InlineData("", "a b", "a b", "", "a b")]
    // Everything is new: the plan says nothing about it.
    [InlineData("p q", "r", "a b", "a b", "")]
    public void For_FitsThePlanToTheBranchAsItIsNow(string steps, string dropped, string range, string expected, string stillDropped)
    {
        var plan = new HistoryPlan([.. Words(steps).Select(s => (IReadOnlyList<string>)s.Split('+'))], Words(dropped));

        var result = plan.For(Words(range));

        Assert.Equal(expected, string.Join(' ', result.Steps.Select(s => string.Join('+', s))));
        Assert.Equal(stillDropped, string.Join(' ', result.Dropped));
        Assert.Equal(Words(range).Order(), result.Commits.Order());
    }

    [Theory]
    [InlineData("a b", "", true)]
    [InlineData("b a", "", false)]
    [InlineData("a+b", "", false)]
    [InlineData("a", "b", false)]
    public void ChangesNothing_IsTheBranchAsItIs(string steps, string dropped, bool expected) =>
        Assert.Equal(expected, new HistoryPlan(
            [.. Words(steps).Select(s => (IReadOnlyList<string>)s.Split('+'))], Words(dropped)).ChangesNothing(["a", "b"]));

    [Fact]
    public void AMessage_StaysWithItsCommit_AndGoesWhenThatLeftTheBranch()
    {
        var plan = new HistoryPlan([["b", "a"]], ["c"], [new("a", "A"), new("b", "B"), new("c", "C"), new("x", "X")]);

        Assert.Equal(["a", "b", "c"], plan.For(["a", "b", "c", "d"]).Messages.Select(m => m.Hash));
    }

    [Fact]
    public void ANewMessage_IsAChange_UnlessItsCommitIsGone()
    {
        Assert.False(new HistoryPlan([["a"]], [], [new("a", "A")]).ChangesNothing(["a"]));
        Assert.True(new HistoryPlan([["a"]], [], [new("x", "X")]).ChangesNothing(["a"]));
    }

    private static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void AChangedFile_StaysInThePlan_WhileItsCommitIsOnTheBranch()
    {
        var plan = new HistoryPlan([["a"]], ["b"], Uncommitted: [new("x.txt", "a"), new("y.txt", "b"), new("z.txt", "gone")]);

        Assert.Equal(["x.txt", "y.txt"], plan.For(["a", "b"]).Uncommitted.Select(u => u.Path));
        Assert.False(new HistoryPlan([["a"]], [], Uncommitted: [new("x.txt", "a")]).ChangesNothing(["a"]));
    }

    /// <summary><c>b</c> is split in three. The plan can know that, know it differently, or name the commit itself.</summary>
    [Theory]
    [InlineData("a b/1 b/2 b/3 c", "", "a b/1 b/2 b/3 c", "")]
    [InlineData("b/3 a+b/1 c", "b/2", "b/3 a+b/1 c", "b/2")]
    [InlineData("a b c", "", "a b/1 b/2 b/3 c", "")]
    [InlineData("c b a", "", "c a b/1 b/2 b/3", "")]
    [InlineData("a c b/1 b/2", "b/4", "a c b/1 b/2 b/3", "")]
    public void ASplitCommit_IsAllOfItsPieces(string steps, string dropped, string expected, string stillDropped)
    {
        var plan = new HistoryPlan([.. Words(steps).Select(s => (IReadOnlyList<string>)s.Split('+'))], Words(dropped), Splits: [InThree("b")]);

        var result = plan.For(["a", "b", "c"]);

        Assert.Equal(expected, string.Join(' ', result.Steps.Select(s => string.Join('+', s))));
        Assert.Equal(stillDropped, string.Join(' ', result.Dropped));
        Assert.Equal(["a", "b", "c"], result.Commits.Order());
        Assert.False(result.ChangesNothing(["a", "b", "c"]));
    }

    [Fact]
    public void AfterTheSplitCommitLeftTheBranch_NothingOfItIsLeft()
    {
        var result = new HistoryPlan([["a"], ["b/1"], ["b/2"], ["b/3"]], [], Splits: [InThree("b")]).For(["a"]);

        Assert.Equal("a", Assert.Single(Assert.Single(result.Steps)));
        Assert.Empty(result.Splits);
        Assert.True(result.ChangesNothing(["a"]));
    }

    [Theory]
    [InlineData("b", true, "b/3")]
    [InlineData("b/1", true, "b/1")]
    [InlineData("b/1", false, "b")]
    public void AChangedFile_StaysWithItsCommit_WhenThatIsSplitOrPutTogether(string into, bool split, string expected)
    {
        var plan = new HistoryPlan([["a"], ["b"]], [], Uncommitted: [new("x.txt", into)], Splits: split ? [InThree("b")] : []);

        Assert.Equal(expected, Assert.Single(plan.For(["a", "b"]).Uncommitted).Into);
    }

    [Fact]
    public void ASplit_IsTheSame_AfterItWasSaved()
    {
        var plan = new HistoryPlan([["b/1"], ["b/2"], ["b/3"]], [], Splits: [InThree("b")]);

        var read = System.Text.Json.JsonSerializer.Deserialize<HistoryPlan>(System.Text.Json.JsonSerializer.Serialize(plan))!;

        var split = Assert.Single(read.Splits);
        Assert.Equal(["b/1", "b/2", "b/3"], split.Names);
        Assert.Equal([0, 2], split.Pieces[0][0].Parts!);
        Assert.Null(split.Pieces[1][0].Parts);
    }

    private static HistorySplit InThree(string commit) => new(commit, [[new("x.txt", [0, 2])], [new("y.txt")]]);
}
