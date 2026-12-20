using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="SessionCommandHistory"/>: the session's history and the bash-mode expansion the command bar's lines go
/// through (ps-bash's HistoryExpander, which ps-bash tests in depth). These pin what the bar relies on: which lines are
/// expanded, which are left alone, and what a reference to nothing does.
/// </summary>
public class SessionCommandHistoryTests
{
    private static SessionCommandHistory With(params string[] seed) => new(() => seed);

    private static string Expand(SessionCommandHistory h, string line)
    {
        var expanded = h.Expand(line, out var error);
        Assert.Null(error);
        return expanded!;
    }

    [Fact]
    public void BangBang_IsThePreviousLine()
        => Assert.Equal("git status", Expand(With("ls -la", "git status"), "!!"));

    [Fact]
    public void BangDollar_IsThePreviousLinesLastWord()
        => Assert.Equal("vim notes.txt", Expand(With("cat notes.txt"), "vim !$"));

    [Fact]
    public void BangN_IsEntryN_CountingFromOne()
        => Assert.Equal("ls -la", Expand(With("ls -la", "git status"), "!1"));

    [Fact]
    public void BangPrefix_IsTheNewestLineStartingWithIt()
        => Assert.Equal("git push", Expand(With("git status", "ls", "git push", "echo"), "!git"));

    [Theory]
    [InlineData("echo 'wow!!'")]          // single quotes: literal, as in bash
    [InlineData("[ $a != $b ]")]          // `!=` in an expression
    [InlineData("if (!($x)) { 1 }")]      // `!(`
    [InlineData("echo \"done!\"")]        // a `!` before the closing quote
    [InlineData("! grep -q x f")]         // pipeline negation
    [InlineData("echo \\!!")]             // escaped
    [InlineData("echo hi")]               // nothing to expand
    public void LinesWithoutAReference_AreLeftAlone(string line)
        => Assert.Equal(line, Expand(With("previous"), line));

    [Fact]
    public void AReferenceToNothing_IsAnError_AndNoLine()
    {
        var h = With("ls");
        Assert.Null(h.Expand("!nosuch", out var error));
        Assert.Equal("!nosuch: event not found", error);
        Assert.Null(With().Expand("!!", out error));
        Assert.Equal("!!: event not found", error);
    }

    [Fact]
    public void Add_AppendsInOrder_SkippingBlankLines_AndExpandsAgainstThem()
    {
        var h = With("seeded");
        h.Add("echo one");
        h.Add("   ");
        h.Add("echo two");
        Assert.Equal(new[] { "seeded", "echo one", "echo two" }, h.Snapshot());
        Assert.Equal("echo two", Expand(h, "!!"));
        Assert.Equal("echo one", Expand(h, "!-2"));
    }

    [Fact]
    public void Seed_IsReadOnce_OnFirstUse()
    {
        var reads = 0;
        var h = new SessionCommandHistory(() => { reads++; return ["a"]; });
        Assert.Equal(0, reads);
        h.Add("b");
        _ = h.Snapshot();
        _ = h.List;
        Assert.Equal(1, reads);
        Assert.Equal(new[] { "a", "b" }, h.Snapshot());
    }

    [Fact]
    public void AnUnreadableSeed_StartsEmpty_RatherThanFailing()
    {
        var h = new SessionCommandHistory(() => throw new IOException("disk"));
        h.Add("x");
        Assert.Equal(new[] { "x" }, h.Snapshot());
    }

    [Fact]
    public void TheListIsBounded_OldestGoFirst()
    {
        var h = With();
        for (var i = 0; i < SessionCommandHistory.MaxEntries + 10; i++) h.Add($"cmd {i}");
        var all = h.Snapshot();
        Assert.Equal(SessionCommandHistory.MaxEntries, all.Length);
        Assert.Equal("cmd 10", all[0]);
    }

    [Fact]
    public void List_IsTheSameObjectTheBuiltinIsGiven()
    {
        var h = With("a");
        var list = h.List;
        h.Add("b");
        Assert.Same(list, h.List);
        Assert.Equal(new[] { "a", "b" }, list);
    }
}
