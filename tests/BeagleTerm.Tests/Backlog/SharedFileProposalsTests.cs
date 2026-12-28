using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Which documents main's history proposes as shared files.</summary>
public class SharedFileProposalsTests
{
    private static IEnumerable<IReadOnlyList<string>> Commits(int count, params string[] paths) => Enumerable.Repeat<IReadOnlyList<string>>(paths, count);

    private static string[] Proposed(IEnumerable<IReadOnlyList<string>> commits, params SharedPath[] own) =>
        [.. SharedFileProposals.From(commits, SharedFiles.For(own)).Select(p => p.File.Path)];

    [Fact]
    public void A_document_changed_often_enough_is_proposed_however_many_other_commits_there_are()
    {
        var often = Commits(SharedFileProposals.Least, "docs/DESIGN.md");
        Assert.Equal(["docs/DESIGN.md"], Proposed([.. often, .. Commits(1000, "src/a.cs")]));
        Assert.Empty(Proposed(Commits(SharedFileProposals.Least - 1, "docs/DESIGN.md")));
        // One commit counts once.
        Assert.Empty(Proposed(Commits(SharedFileProposals.Least - 1, "docs/DESIGN.md", "docs/DESIGN.md")));
    }

    [Theory]
    [InlineData("v2/DESIGN.md", true)]
    [InlineData("guide.adoc", true)]
    [InlineData("docs/diagram.svg", true)]
    [InlineData("src/a.cs", false)]
    [InlineData("requirements.txt", false)]
    [InlineData("src/docs/a.cs", false)]
    public void Only_documents_are_proposed(string path, bool proposed) =>
        Assert.Equal(proposed, Proposed(Commits(SharedFileProposals.Least, path)).Length == 1);

    [Fact]
    public void What_is_shared_already_is_not_proposed_and_the_most_changed_comes_first()
    {
        var commits = Commits(SharedFileProposals.Least, "a.md", "docs/states/x.md", "CHANGELOG.md").Concat(Commits(SharedFileProposals.Least + 1, "b.md")).ToList();
        Assert.Equal(["b.md", "a.md"], Proposed(commits, new SharedPath("docs/states", "Write it again")));
        Assert.Equal(SharedFileProposals.Least + 1, SharedFileProposals.From(commits, SharedFiles.For([]))[0].Changes);
        Assert.Equal(SharedFileProposals.Most, Proposed(Commits(SharedFileProposals.Least, [.. Enumerable.Range(0, 30).Select(i => $"docs/{i}.md")])).Length);
    }
}
