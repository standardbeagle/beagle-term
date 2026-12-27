using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer.Enhanced;
using Xunit;

namespace BeagleTerm.Tests.Enhanced;

/// <summary>Which typed lines a rule takes, and which key does what (docs/features/enhanced-commands.md).</summary>
public sealed class EnhancedCommandsTests
{
    private static readonly SessionCommandAliases Aliases = new(
        new Dictionary<string, string> { ["gs"] = "git status", ["gl"] = "git log --oneline", ["gp"] = "git status | cat", ["st"] = "gs" },
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["g"] = "git" });

    private static EnhancedMatch? Match(string line, bool bash = true, string? rules = null, bool windows = false) =>
        EnhancedCommands.Match(line, bash, EnhancedRules.Read(rules), () => Aliases, windows);

    /// <summary>A session's folder, always a full path: on Windows <c>/work</c> alone names no drive.</summary>
    private static readonly string Work = Path.GetFullPath("/work");

    /// <summary>The line that would run, from <see cref="Work"/>.</summary>
    private static string? Runs(string line, bool bash, string? rules = null) => Match(line, bash, rules)?.LineIn(Work, bash).Line;

    [Theory]
    [InlineData("git status", "Get-GitStatus")]
    [InlineData("  git   status  ", "Get-GitStatus")]
    [InlineData("git \"status\"", "Get-GitStatus")]
    [InlineData("'git' 'status'", "Get-GitStatus")]
    [InlineData("gs", "Get-GitStatus")]
    [InlineData("st", "Get-GitStatus")]
    [InlineData("git log", "Show-GitDag -Count 50")]
    [InlineData("gl", "Show-GitDag -Count 50")]
    [InlineData("gl -n 5", "Show-GitDag -Count 5")]
    [InlineData("git log -20 --all", "Show-GitDag -Count 20 -All")]
    [InlineData("git log --graph --max-count=7", "Show-GitDag -Count 7")]
    [InlineData("git blame src/a.cs", "Get-GitBlame -Path 'src/a.cs'")]
    [InlineData("git blame -L 3,9 -- 'it''s.txt'", "Get-GitBlame -Path 'its.txt' -StartLine 3 -EndLine 9")]
    [InlineData("git blame \"it's.txt\"", "Get-GitBlame -Path 'it''s.txt'")]
    [InlineData("git mergetool", "Get-GitMergeState")]
    [InlineData("git rebase --continue", "Get-GitMergeState")]
    [InlineData("git rebase", "Show-GitHistory -Onto '@{upstream}'")]
    [InlineData("git rebase main", "Show-GitHistory -Onto 'main'")]
    [InlineData("git rebase -i HEAD~3", "Show-GitHistory -Onto 'HEAD~3'")]
    [InlineData("git rebase --interactive --update-refs origin/main", "Show-GitHistory -Onto 'origin/main'")]
    public void Bash_LinesABuiltInRuleTakes(string line, string runs) => Assert.Equal(runs, Runs(line, bash: true));

    [Theory]
    [InlineData("git status", "Get-GitStatus")]
    [InlineData("git 'status'", "Get-GitStatus")]
    [InlineData("GIT status", "Get-GitStatus")]
    [InlineData("git.exe status", "Get-GitStatus")]
    [InlineData("g status", "Get-GitStatus")]
    [InlineData("gs", "Get-GitStatus")]
    [InlineData("git log -n 5", "Show-GitDag -Count 5")]
    [InlineData("git blame -L 3,9 a.txt", "Get-GitBlame -Path 'a.txt' -StartLine 3 -EndLine 9")]
    [InlineData("git blame 'it''s.txt'", "Get-GitBlame -Path 'it''s.txt'")]
    public void PowerShell_LinesABuiltInRuleTakes(string line, string runs) => Assert.Equal(runs, Runs(line, bash: false));

    [Theory]
    [InlineData("git status", true)]
    [InlineData("git status", false)]
    public void DashC_OpensTheViewThere(string status, bool bash)
    {
        var line = status.Replace("git", "git -C ../other -C sub");
        var root = Path.GetPathRoot(Work)!;
        var there = Path.Combine(root, "other", "sub");
        Assert.Equal($"Get-GitStatus -Directory '{there}'", Runs(line, bash));
    }

    [Theory]
    [InlineData("git status --porcelain")]
    [InlineData("git status -s")]
    [InlineData("git status src")]
    [InlineData("git -c color.ui=never status")]
    [InlineData("git --git-dir=/x/.git status")]
    [InlineData("git --no-pager log")]
    [InlineData("git -C ~/repo status")]
    [InlineData("git log --stat")]
    [InlineData("git log -p")]
    [InlineData("git log main..HEAD")]
    [InlineData("git log -- src")]
    [InlineData("git log -n 0")]
    [InlineData("git log -n 999999")]
    [InlineData("git blame")]
    [InlineData("git blame HEAD~2 a.txt")]
    [InlineData("git blame -w a.txt")]
    [InlineData("git diff")]
    [InlineData("git rebase --abort")]
    [InlineData("git rebase --root")]
    [InlineData("git rebase --exec make main")]
    [InlineData("git rebase --autosquash main")]
    [InlineData("git rebase --onto main topic")]
    [InlineData("git rebase --rebase-merges main")]
    [InlineData("git rebase main topic")]
    [InlineData("git rebase -")]
    [InlineData("git")]
    [InlineData("git stat")]
    [InlineData("git status | cat")]
    [InlineData("git status > out.txt")]
    [InlineData("git status 2>&1")]
    [InlineData("git status; ls")]
    [InlineData("git status && ls")]
    [InlineData("git status &")]
    [InlineData("git $(echo status)")]
    [InlineData("git $sub")]
    [InlineData("(git status)")]
    [InlineData("echo git status")]
    [InlineData("sudo git status")]
    [InlineData("")]
    public void LinesLeftToTheStandardCommand_InEitherShell(string line)
    {
        Assert.Null(Match(line, bash: true));
        Assert.Null(Match(line, bash: false));
    }

    [Theory]
    [InlineData("GIT_DIR=/x git status")]
    [InlineData("git status `echo -s`")]
    [InlineData("git blame *.txt")]
    [InlineData("git status <<< x")]
    [InlineData("gp")]
    [InlineData("GIT status")]   // another program where names have case
    public void Bash_LinesLeftToTheStandardCommand(string line) => Assert.Null(Match(line));

    [Fact]
    public void Bash_OnWindows_CommandNamesHaveNoCase() => Assert.NotNull(Match("GIT status", windows: true));

    [Fact]
    public void AWordOfAnotherCase_IsNotTheSameSubcommand() => Assert.Null(Match("git STATUS", bash: false));

    [Fact]
    public void AliasesAreNotReadForALineNoRuleCouldTake()
    {
        Assert.Null(EnhancedCommands.Match("a | b", true, EnhancedRules.Read(null), () => throw new InvalidOperationException("read")));
    }

    [Fact]
    public void Default_EnterIsEnhanced_AndTheOtherKeyIsStandard()
    {
        var match = Match("git status")!;
        Assert.Equal((EnhancedChoice.Enhanced, EnhancedChoice.Standard), (match.Enter, match.Other));
    }

    [Fact]
    public void EnterStandard_MakesTheOtherKeyEnhanced()
    {
        var match = Match("git status", rules: """{"version":1,"enter":"standard"}""")!;
        Assert.Equal((EnhancedChoice.Standard, EnhancedChoice.Enhanced), (match.Enter, match.Other));
    }

    [Fact]
    public void ARulesOwnChoice_BeatsTheGeneralOne_AndOffTakesNothing()
    {
        const string rules = """{"version":1,"enter":"standard","choices":{"git-status":"enhanced","git-log":"off"}}""";
        Assert.Equal(EnhancedChoice.Enhanced, Match("git status", rules: rules)!.Enter);
        Assert.Null(Match("git log", rules: rules));
        Assert.Equal(EnhancedChoice.Standard, Match("git blame a", rules: rules)!.Enter);
    }

    private static string Own(params string[] rules) => $$"""{"version":1,"rules":[{{string.Join(',', rules)}}]}""";

    [Fact]
    public void AStandardRule_IsAnExceptionToAWiderOne()
    {
        var rules = Own("""{"id":"a","match":"git log --oneline ...","standard":true}""");
        Assert.Null(Match("git log --oneline", rules: rules));
        Assert.Null(Match("git log -n 5 --oneline", rules: rules));
        Assert.Null(Match("gl", rules: rules));
        Assert.Null(Match("git -C sub log --oneline", rules: rules));
        Assert.NotNull(Match("git log -n 5", rules: rules));
    }

    [Fact]
    public void AStandardRuleTurnedOff_IsNoException() =>
        Assert.NotNull(Match("git log --oneline", rules: Own("""{"id":"a","match":"git log --oneline","standard":true,"choice":"off"}""")));

    [Fact]
    public void ARunRule_PutsTheArgumentsIn_QuotedForItsShell()
    {
        var rules = Own("""{"id":"r","match":"git rebase ...","run":"lazygit rebase {args} --ui"}""");
        Assert.Equal("lazygit rebase -i 'a b' --ui", Runs("git rebase -i 'a b'", true, rules));
        Assert.Equal("lazygit rebase -i 'a;b' --ui", Runs("git rebase -i 'a;b'", false, rules));
        Assert.Equal(("lazygit rebase  --ui", true), Match("git rebase", rules: rules)!.LineIn("/work", true));
    }

    [Fact]
    public void ARuleOnATypedAlias_SeesTheNameAsTyped()
    {
        var rules = Own("""{"id":"r","match":"gs","run":"tig status"}""");
        Assert.Equal("tig status", Runs("gs", true, rules));
        Assert.Equal("Get-GitStatus", Runs("git status", true, rules));
    }

    [Fact]
    public void MoreFixedWordsWin_ThenTheUsersOwnRule()
    {
        var rules = Own("""{"id":"wide","match":"git ...","run":"tig {args}"}""", """{"id":"same","match":"git blame ...","run":"tig blame {args}"}""");
        Assert.Equal("Get-GitStatus", Runs("git status", true, rules));       // two fixed words beat one
        Assert.Equal("tig blame a.txt", Runs("git blame a.txt", true, rules)); // equal: the user's
        Assert.Equal("tig diff", Runs("git diff", true, rules));
        Assert.Equal("tig status -s", Runs("git status -s", true, rules));     // the view cannot show it, so its rule does not take it
    }

    [Fact]
    public void AStarTakesOneArgument_AndNoFlag()
    {
        var rules = Own("""{"id":"r","match":"make *","run":"just {args}"}""");
        Assert.Equal("just all", Runs("make all", true, rules));
        Assert.Null(Match("make", rules: rules));
        Assert.Null(Match("make a b", rules: rules));
        Assert.Null(Match("make -k", rules: rules));
    }
}
