using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class HistoryApplyQuestionTests
{
    private static readonly string[] Hashes = [.. "abcd".Select(c => new string(c, 40))];

    private static HistoryPreviewRow Row(int i, string outcome, bool onRemote = false, params HistoryAnswer[] answered) =>
        new(Hashes[i], $"Commit {i}", $"Commit {i}\n\nBody {i}.\n", "Ann", outcome, [], [], onRemote) { Answered = answered };

    private static HistoryPreview Preview(string answerText = "both\n") => new()
    {
        Branch = "feature", Onto = "main", CommitCount = 4, NewOnBase = 2, FileCount = 32,
        Files = [.. Enumerable.Range(0, 32).Select(i => new HistoryPreviewFile("M", $"file{i}"))],
        Rows =
        [
            Row(0, HistoryRowOutcome.Same, onRemote: true),
            Row(1, HistoryRowOutcome.Replayed, onRemote: true, new HistoryAnswer("a.txt", "1", "2", "3", HistoryAnswer.Written)),
            Row(2, HistoryRowOutcome.Replayed, answered: new HistoryAnswer("b.txt", "1", "2", "3", HistoryAnswer.Below)),
            Row(3, HistoryRowOutcome.Dropped),
        ],
        Steps = [[Hashes[0]], [Hashes[1], Hashes[2]]],
        Messages = [new HistoryMessage(Hashes[1], "New title\n\nNew body.")],
        Answers = [new HistoryAnswer("a.txt", "1", "2", "3", HistoryAnswer.Written, answerText)],
    };

    private static (string Title, string Detail)? For(HistoryPreview p, bool ownDraft = false) => HistoryApplyQuestion.For(
        new HistoryProposal(new("id", "Claude", "Tidy up", "main", 4, 2, false, 32, 2), "feature", "h", "o", new HistoryPlan([], [], [], []), []),
        p, "Claude", ownDraft);

    [Fact]
    public void SaysEverythingThatAllowCovers()
    {
        var (title, detail) = For(Preview(), ownDraft: true)!.Value;
        Assert.Equal("Apply the proposed history to feature?", title);
        foreach (var part in new[]
        {
            "4 commits become 2.", "Final files: 32 files different.", "2 commits it does not have yet", "**1 commit of these is already on a remote.**",
            "a draft of your own", "Commit 0\n    not changed", "New title\n\nNew body.\n    from bbbbbbb Commit 1\n    from ccccccc Commit 2",
            "ddddddd Commit 3 (dropped)", "M file29\nand 2 more", "a.txt, in bbbbbbb Commit 1", "both", "b.txt, in ccccccc Commit 2",
            "with the file as it was before this commit.",
        })
            Assert.Contains(part, detail);
        Assert.DoesNotContain("a draft of your own", For(Preview())!.Value.Detail);
    }

    [Fact]
    public void IsNotAskedWhenItCannotShowAll()
    {
        Assert.NotNull(For(Preview(new string('x', 40_000))));
        Assert.Null(For(Preview(new string('x', HistoryApplyQuestion.MaxBytes))));
    }

    [Theory]
    [InlineData("plain", "```text\nplain\n```\n")]
    [InlineData("a\n````\n**b**", "`````text\na\n````\n**b**\n`````\n")]
    [InlineData("a\u202Eb\u200Bc\u001B[2J\r\nd\te", "```text\na\uFFFDb\uFFFDc\uFFFD[2J\nd\te\n```\n")]
    public void TextFromOutsideStaysText(string text, string shown) => Assert.Equal(shown, HistoryApplyQuestion.Fenced(text));
}
