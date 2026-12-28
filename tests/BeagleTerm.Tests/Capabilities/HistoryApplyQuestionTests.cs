using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class HistoryApplyQuestionTests
{
    private static readonly string[] Hashes = [.. "abcd".Select(c => new string(c, 40))];

    private static HistoryPreviewRow Row(int i, string outcome, bool onRemote = false, params HistoryAnswer[] answered) =>
        new(Hashes[i], $"Commit {i}", $"Commit {i}\n\nBody {i}.\n", i == 2 ? "Bob" : "Ann", outcome, [], [], onRemote) { Answered = answered };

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

    private static HistoryResult Result(string message = "New title\n\nNew body.") => new("folder", Hashes[0],
        [new HistoryNewCommit("tree", message, Reworded: true, "Ann", "ann@example.com", "1 +0000", [Hashes[1], Hashes[2]])]);

    private static (string Title, string Detail)? For(HistoryPreview p, HistoryResult? result = null, bool ownDraft = false, string terminal = "Claude", string title = "Tidy up") =>
        HistoryApplyQuestion.For("/work/app",
            new HistoryProposal(new("id", "Claude", title, "main", 4, 2, false, 32, 2), "feature", "h", "o", new HistoryPlan([], [], [], []), []),
            p, result ?? Result(), terminal, ownDraft);

    [Fact]
    public void SaysEverythingThatAllowCovers()
    {
        var (title, detail) = For(Preview(), ownDraft: true)!.Value;
        Assert.Equal("Apply the proposed history to feature?", title);
        foreach (var part in new[]
        {
            "4 commits become 2.", "Final files: 32 files different.", "2 commits it does not have yet", "**1 commit of these is already on a remote.**",
            "a draft of your own", "1 commit not changed:\n\n```commits\naaaaaaa Commit 0\n```", "**New commit 2 of 2**\n\n```message\nNew title\n\nNew body.\n```",
            "```commits\nAnn <ann@example.com>\nbbbbbbb Commit 1\nccccccc Commit 2 (by Bob)\n```", "commit-msg hook",
            "dropped: ddddddd Commit 3", "M file29\n```\n\n**And 2 more**", "a.txt\nbbbbbbb Commit 1", "```file\nboth\n", "b.txt\nccccccc Commit 2",
            "The file stays as it was before this commit.",
        })
            Assert.Contains(part, detail);
        Assert.DoesNotContain("a draft of your own", For(Preview())!.Value.Detail);
    }

    [Fact]
    public void ATest_IsAskedForWithItsCommandsCommitsAndTheFilesTheAgentWrote()
    {
        var p = Preview() with { ResultCommits = [new("t0", [Hashes[0]]), new("tree", [Hashes[1], Hashes[2]])] };
        var result = Result() with { Kept = [new(Hashes[0], "t0", "Commit 0", [Hashes[0]])] };
        var proposal = new HistoryProposal(new("id", "Claude", "Tidy up", "main", 4, 2, false, 32, 2), "feature", "h", "o", new HistoryPlan([], [], [], []), []);
        var sly = "npm test" + new string(' ', 300) + "; echo ``` \u202e done";
        var (title, detail) = HistoryApplyQuestion.ForTest("/work/app", proposal, p, result, new(sly, "npm ci"), "Claude", known: 1);
        Assert.Equal("Test 1 commit of a proposed history?", title);
        foreach (var part in new[]
        {
            "````command\n" + sly.Replace('\u202e', '\ufffd') + "\n````", "```command\nnpm ci\n```", "folder:   /work/app", "branch:   feature",
            "aaaaaaa Commit 0\nnew     New title\n", "1 commit of them has a result", "**The agent wrote these files itself**", "```files\na.txt\n```",
        })
            Assert.Contains(part, detail);
        Assert.DoesNotContain("b.txt", detail);
    }

    [Fact]
    public void NamesTheBranchesThatMoveAlong_AndThoseThatStay()
    {
        var p = Preview() with
        {
            Stack =
            [
                new("lower", Hashes[1], Hashes[1], Elsewhere: false, Moves: true, Gains: 1, Loses: 0),
                new("gone", Hashes[1], null, Elsewhere: false, Moves: true, Gains: 0, Loses: 2),
                new("backup", Hashes[3], Hashes[2], Elsewhere: false, Moves: false, Gains: 0, Loses: 0),
                new("open", Hashes[2], Hashes[2], Elsewhere: true, Moves: false, Gains: 0, Loses: 0),
            ],
        };
        var detail = For(p)!.Value.Detail;
        Assert.Contains("""
            ```branches
            lower (gets 1 commit it does not have now)
            gone (nothing is left of its commits, no longer has 2 commits it has now)
            ```
            """.ReplaceLineEndings("\n"), detail);
        Assert.Contains("```branches\nbackup\nopen (open in another worktree)\n```", detail);
        Assert.Equal(["lower", "gone"], HistoryApplyQuestion.Along(p).Select(b => b.Name));
        Assert.DoesNotContain("```branches", For(Preview())!.Value.Detail);
    }

    [Theory]
    [InlineData(HistoryAnswer.Below, null, "3")]
    [InlineData(HistoryAnswer.Commit, "2", null)]
    public void AnAnswerThatRemovesTheFile_SaysSo(string take, string? below, string? commit)
    {
        var p = Preview();
        var detail = For(p with { Rows = [.. p.Rows.Select((r, i) => i == 2 ? r with { Answered = [new HistoryAnswer("b.txt", "1", below, commit, take)] } : r)] })!.Value.Detail;
        Assert.Contains("**The file is removed.**", detail);
    }

    [Fact]
    public void IsNotAskedWhenItCannotShowAll()
    {
        Assert.NotNull(For(Preview(new string('x', 40_000))));
        Assert.Null(For(Preview(new string('x', HistoryApplyQuestion.MaxBytes))));
    }

    /// <summary>What a commit, a branch or a terminal is called can only ever be inside a block, on its own line.</summary>
    [Fact]
    public void NobodyElsesTextIsOutsideABlock()
    {
        const string bad = "x $$ **y**\u2028    not changed `z`";
        var p = Preview(bad);
        var (title, detail) = For(p with
        {
            Branch = bad, Onto = bad, Files = [new HistoryPreviewFile("M", bad)],
            Rows = [.. p.Rows.Select(r => r with { Subject = bad, Author = bad, Answered = [.. r.Answered.Select(a => a with { Path = bad })] })],
            Answers = [.. p.Answers.Select(a => a with { Path = bad })],
        }, Result(bad), terminal: bad, title: bad)!.Value;
        Assert.DoesNotContain('\u2028', title);
        string? fence = null;
        foreach (var line in detail.Split('\n'))
        {
            if (fence is null && line.StartsWith("```", StringComparison.Ordinal)) fence = new string('`', line.Length - line.TrimStart('`').Length);
            else if (line == fence) fence = null;
            else if (fence is null) Assert.DoesNotContain("$$", line);
        }
        Assert.Null(fence);
    }

    [Theory]
    [InlineData("plain", "```message\nplain\n```\n")]
    [InlineData("a\n````\n**b**", "`````message\na\n````\n**b**\n`````\n")]
    [InlineData("a\u202Eb\u200Bc\u001B[2J\r\nd\te", "```message\na\uFFFDb\uFFFDc\uFFFD[2J\nd\te\n```\n")]
    [InlineData("a\U000E0041b\u3164c\u2800d\uFE00", "```message\na\uFFFDb\uFFFDc\uFFFDd\uFFFD\n```\n")]
    [InlineData("caf\u00E9 \u2764\uFE0F \U0001F680", "```message\ncaf\u00E9 \u2764\uFE0F \U0001F680\n```\n")]
    public void TextFromOutsideStaysText(string text, string shown) => Assert.Equal(shown, HistoryApplyQuestion.Fenced("message", text));
}
