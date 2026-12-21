using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's rule for what a listed terminal says about where it works (<see cref="TerminalPlaceFacts"/>): the
/// branch of its checkout, and a short folder label when it is in no project. Clients lead their cards with these.
/// </summary>
public class TerminalPlaceFactsTests
{
    [Fact]
    public void BranchOf_IsTheBranch_DetachedForADetachedHead_NullOutsideARepository()
    {
        Assert.Equal("main", TerminalPlaceFacts.BranchOf(new RepoIdentity(RepoIdentityStates.Repo, "/r", "/r", "main")));
        Assert.Equal("detached", TerminalPlaceFacts.BranchOf(new RepoIdentity(RepoIdentityStates.Repo, "/r", "/r", null, Detached: true)));
        Assert.Null(TerminalPlaceFacts.BranchOf(RepoIdentity.NoRepo));
        Assert.Null(TerminalPlaceFacts.BranchOf(RepoIdentity.Failed));
        Assert.Null(TerminalPlaceFacts.BranchOf(null));
    }

    [Theory]
    [InlineData("/srv/scratch/notes", "/home/me", "scratch/notes")]
    [InlineData("/srv/scratch/notes/", "/home/me", "scratch/notes")]
    [InlineData("/srv", "/home/me", "srv")]
    [InlineData("/", "/home/me", "/")]
    [InlineData("/home/me", "/home/me", "~")]
    [InlineData("/home/me/", "/home/me", "~")]
    [InlineData("/home/me/notes", "/home/me", "~/notes")]
    [InlineData("/home/me/work/core/notes", "/home/me", "core/notes")]
    [InlineData("/home/meadow/notes", "/home/me", "meadow/notes")]
    [InlineData(@"C:\Users\me\src\notes", @"C:\Users\me", "src/notes")]
    [InlineData(@"D:\scratch", @"C:\Users\me", "scratch")]
    [InlineData(@"C:\", @"C:\Users\me", @"C:\")]
    [InlineData("/srv/scratch/notes", null, "scratch/notes")]
    public void FolderLabel_IsTheLastTwoSegments_OrRelativeToHome(string cwd, string? home, string expected) =>
        Assert.Equal(expected, TerminalPlaceFacts.FolderLabel(cwd, home));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void FolderLabel_OfNoFolder_IsNull(string? cwd) => Assert.Null(TerminalPlaceFacts.FolderLabel(cwd, "/home/me"));
}
