using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// A bash-mode path is completed the bash way (<see cref="BashModeCompletion"/>, over ps-bash's
/// <c>BashPathCompletion</c>): the audit found <c>ls /us</c> Tab and <c>cat /etc/hostn</c> Tab completed nothing in bash
/// mode. Pure filesystem work over a private tree; the cwd and home are passed in, never the process's.
/// </summary>
public sealed class BashModeCompletionTests : IDisposable
{
    private readonly string _root = TestTemp.CreateSubdirectory("bash-tab-").FullName;
    private readonly string _home;

    public BashModeCompletionTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "my dir", "inner"));
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "my dir", "notes.txt"), "");
        File.WriteAllText(Path.Combine(_root, "alpha.txt"), "");
        File.WriteAllText(Path.Combine(_root, "alps.txt"), "");
        _home = TestTemp.CreateSubdirectory("bash-tab-home-").FullName;
        Directory.CreateDirectory(Path.Combine(_home, "projects"));
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _home })
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private (bool Handled, BeagleTerm.PowerShell.Types.TabCompletionResult? Result) Complete(string line)
        => BashModeCompletion.TryComplete(line, line.Length, _root, _home);

    private string[] Texts(string line) => Complete(line).Result!.Completions.Select(c => c.CompletionText).ToArray();

    /// <summary>The tree's root as a bash-mode line spells it (forward slashes on every platform).</summary>
    private string Abs => _root.Replace('\\', '/').TrimEnd('/');

    [Fact]
    public void Absolute_DirectoryEndsInASlash_AndReplacesTheTypedWord()
    {
        var line = $"ls {Abs}/sr";
        var (handled, result) = Complete(line);
        Assert.True(handled);
        Assert.Equal(3, result!.ReplacementIndex);
        Assert.Equal(line.Length - 3, result.ReplacementLength);
        var item = Assert.Single(result.Completions);
        Assert.Equal($"{Abs}/src/", item.CompletionText);
        Assert.Equal("src/", item.ListItemText);
        Assert.Equal("providerContainer", item.ResultType);
    }

    [Fact]
    public void Relative_IsTheSessionsCwd_AndAFileIsFollowedByASpace()
    {
        Assert.Equal(["alpha.txt "], Texts("cat alph"));
        Assert.Equal("providerItem", Complete("cat alph").Result!.Completions[0].ResultType);
    }

    [Fact]
    public void Tilde_IsHome()
    {
        Assert.Equal(["~/"], Texts("cd ~"));
        Assert.Equal(["~/projects/"], Texts("cd ~/pro"));
    }

    [Fact]
    public void Spaces_AreEscaped_OrKeptInsideTheQuote()
    {
        Assert.Equal(["my\\ dir/"], Texts("ls my"));
        Assert.Equal(["\"my dir/"], Texts("ls \"my"));
        Assert.Equal(["my\\ dir/inner/", "my\\ dir/notes.txt "], Texts("ls my\\ dir/"));
    }

    [Fact]
    public void NoMatch_IsAnswered_WithNothing()
    {
        // A path word with no match is bash's to answer (nothing); the runspace is not asked to guess.
        var (handled, result) = Complete("ls nowhere-at-all");
        Assert.True(handled);
        Assert.Null(result);
    }

    [Fact]
    public void ManyMatches_AreListed_InOrder_UpToTheCap()
    {
        Assert.Equal(["alpha.txt ", "alps.txt "], Texts("cat al"));
        for (int i = 0; i < BashModeCompletion.MaxItems + 5; i++)
            File.WriteAllText(Path.Combine(_root, $"bulk{i:D4}"), "");
        Assert.Equal(BashModeCompletion.MaxItems, Texts("cat bulk").Length);
    }

    [Fact]
    public void AfterARedirect_IsAPath()
    {
        Assert.Equal(["alpha.txt "], Texts("echo hi >alph"));
        Assert.Equal(["alpha.txt "], Texts("sort < alph"));
    }

    [Theory]
    [InlineData("ech")]
    [InlineData("ls -l")]
    [InlineData("echo $HO")]
    [InlineData("")]
    public void NotAPathWord_IsLeftToTheRunspace(string line)
    {
        Assert.False(Complete(line).Handled);
    }
}
