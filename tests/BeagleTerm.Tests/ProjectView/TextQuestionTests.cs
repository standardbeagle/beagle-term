using BeagleTerm.SessionServer.Posts;
using Xunit;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>Which closing messages ask the user something; the shapes are those agents really end their turns on.</summary>
public sealed class TextQuestionTests
{
    [Theory]
    [InlineData("All 412 tests pass. Should I merge it?", "Should I merge it?")]
    [InlineData("Nothing has been changed yet. Do you want me to start the fix on a branch?", "Do you want me to start the fix on a branch?")]
    // The question is followed by the recommendation.
    [InlineData("**Start new workers to finish both?** I recommend yes. They pick up from those worktrees.", "Start new workers to finish both?")]
    [InlineData("**Your call:** should the picker add it to the console, or keep opening a tab?", "Your call:** should the picker add it to the console, or keep opening a tab?")]
    [InlineData("The gate is green. Merge and deploy?", "Merge and deploy?")]
    [InlineData("Waiting on you:\n1. Can I retire the old skill?\n2. The two commands on the host are yours to run.", "Can I retire the old skill?")]
    public void AClosingQuestionIsFound(string said, string question) => Assert.Equal(question, TextQuestion.Find(said));

    [Theory]
    [InlineData(null)]
    [InlineData("Done. The gate is green.")]
    [InlineData("Why the 502? The host had died, and it is running again.")]
    [InlineData("The page is at http://127.0.0.1:5273/?you=1 now.")]
    [InlineData("The test asserts `should we retry?` is shown.")]
    [InlineData("The button now says \"Do you want to continue?\" as you asked.")]
    [InlineData("Fixed:\n```\nprompt('Are you sure?')\n```\nIt is pushed.")]
    [InlineData("> Should I merge it?\nYes: merged.")]
    public void AMessageThatAsksNothingIsLeftAlone(string? said) => Assert.Null(TextQuestion.Find(said));

    [Fact]
    public void AQuestionFarAboveTheEndIsNotTheClosingOne() =>
        Assert.Null(TextQuestion.Find("Why did you see it fail? " + new string('x', TextQuestion.TailChars) + " It is fixed."));

    [Fact]
    public void TheNudgeNamesTheQuestionAndTheCardTools()
    {
        var nudge = TextQuestion.Nudge("Shall I merge it?");
        Assert.Contains("Shall I merge it?", nudge);
        Assert.Contains("notice_post", nudge);
        Assert.Contains("interview_ask", nudge);
    }
}
