using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The single specification of the path-traversal guard.
///
/// The guard used to exist twice — byte-equivalent copies in TransferMessageHandler and
/// ViewMessageHandler — with a trio of tests against each. Two implementations of a security
/// check is a latent hole: harden one and the other keeps accepting what the first now rejects,
/// while its own green tests report that all is well. The logic now lives in
/// <see cref="PathSafety"/> and is specified here, once.
///
/// The per-handler tests are deliberately KEPT rather than folded in. They assert something
/// different and still worth asserting: that each handler actually CALLS the guard. A handler
/// that quietly stopped calling it would pass every test in this file.
/// </summary>
public class PathSafetyTests
{
    [Theory]
    // Forward-slash forms — the originals covered these.
    [InlineData("../../etc/passwd")]
    [InlineData("/home/../../../etc/passwd")]
    [InlineData("foo/../../bar")]
    [InlineData("..")]
    [InlineData("../")]
    [InlineData("a/../b")]
    // Backslash forms. Neither original trio covered these, yet they are the Windows-native
    // spelling of the same attack and the guard normalises separators precisely to catch them.
    [InlineData("..\\..\\etc\\passwd")]
    [InlineData("C:\\Users\\..\\..\\Windows\\System32")]
    [InlineData("foo\\..\\bar")]
    // Mixed separators, which is what a path assembled from both a URI and a Windows root
    // actually looks like.
    [InlineData("foo/..\\bar")]
    [InlineData("foo\\../bar")]
    public void RejectsParentDirectoryComponents(string path)
    {
        Assert.True(PathSafety.PathContainsTraversal(path), $"should reject: {path}");
    }

    [Theory]
    // Truncation attacks: a native API may stop at the NUL and silently drop everything after
    // it, so a path that looks safe to a later check is not the path that gets opened.
    [InlineData("file.txt\0.exe")]
    [InlineData("\0")]
    [InlineData("/home/user/file\0")]
    public void RejectsNullBytes(string path)
    {
        Assert.True(PathSafety.PathContainsTraversal(path), $"should reject: {path}");
    }

    [Theory]
    [InlineData("/home/user/file.txt")]
    [InlineData("C:\\Users\\user\\file.txt")]
    [InlineData("relative/path/file.txt")]
    [InlineData("file.txt")]
    [InlineData("")]
    // ".." as a SUBSTRING is not a traversal component. A guard that rejected these would be
    // unusable on ordinary filenames, and over-rejection is how a security check gets loosened
    // later by someone with a legitimate file it refuses to open.
    [InlineData("..hidden")]
    [InlineData("file..txt")]
    [InlineData("/home/user/my..dir/file.txt")]
    [InlineData("...")]
    public void AllowsPathsWithoutTraversal(string path)
    {
        Assert.False(PathSafety.PathContainsTraversal(path), $"should allow: {path}");
    }

    /// <summary>
    /// Both handlers must resolve to the same answer, since they now share one implementation.
    /// This is the regression guard against the duplication coming back: reintroduce a private
    /// copy in either handler and this starts failing as soon as the copies drift.
    /// </summary>
    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\etc\\passwd")]
    [InlineData("file.txt\0.exe")]
    [InlineData("/home/user/file.txt")]
    [InlineData("..hidden")]
    public void BothHandlersAgreeWithTheCanonicalGuard(string path)
    {
        var expected = PathSafety.PathContainsTraversal(path);
        Assert.Equal(expected, ViewMessageHandler.PathContainsTraversal(path));
        Assert.Equal(expected, TransferMessageHandler.PathContainsTraversal(path));
    }
}
