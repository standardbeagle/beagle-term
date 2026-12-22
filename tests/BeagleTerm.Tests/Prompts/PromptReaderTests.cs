using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Prompts;

/// <summary>
/// What <see cref="PromptReader"/> may offer as buttons. A null is safe (the user answers in the terminal), so every test
/// of a null is a screen that must never get buttons.
/// </summary>
public class PromptReaderTests
{
    private const string Rule = "────────────────────────────────────────────────────────────";

    internal const string Boxed = """
        ● Bash(rm -rf build)

        ╭──────────────────────────────────────────────╮
        │ Bash command                                 │
        │   rm -rf build                               │
        │ Do you want to proceed?                      │
        │ ❯ 1. Yes                                     │
        │   2. Yes, and don't ask again for rm commands│
        │   3. No, and tell Claude what to do differently (esc)│
        ╰──────────────────────────────────────────────╯
        """;

    private const string Ruled = "● Bash(make release)\n\n" + Rule + "\n Bash command\n\n   make release\n   Build the release\n\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n\n Esc to cancel · Tab to amend\n";

    internal const string Trust = Rule + "\n Trust this folder?\n\n /work/demo\n\n ❯ No, exit\n   Yes, I trust this folder\n\n Enter to confirm · Esc to cancel\n";

    private static WatchFrame Frame(string screen, int cols = 100, bool[]? wrapped = null)
    {
        var lines = screen.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).ToArray();
        return new WatchFrame(cols, lines.Length, lines, null, 0, 0, true, false, wrapped);
    }

    private static ReadPrompt? Read(string screen, string? agent = "claude") => PromptReader.Read(agent, Frame(screen));

    [Fact]
    public void ABoxedPermission_IsReadWhole()
    {
        var read = Read(Boxed)!;
        Assert.Equal(PromptKind.Permission, read.Kind);
        Assert.Equal("Do you want to proceed?", read.Question);
        Assert.Equal(["Bash command", "  rm -rf build"], read.Detail);
        Assert.Equal(["Yes", "Yes, and don't ask again for rm commands", "No, and tell Claude what to do differently (esc)"], read.Choices.Select(c => c.Label));
        Assert.Equal(0, read.Highlighted);
    }

    [Fact]
    public void APermissionUnderARule_IsReadFromTheRuleDown() =>
        Assert.Equal(["Bash command", "", "  make release", "  Build the release"], Read(Ruled)!.Detail);

    [Theory]
    [InlineData(Trust, 0)]
    [InlineData(" Trust this folder?\n /work/demo\n ❯ 1. No, exit\n   2. Yes, I trust this folder\n", 0)]
    [InlineData(" Trust this folder?\n ~/demo\n   1. Yes, I trust this folder\n ❯ 2. No, exit\n", 1)]
    public void TheFolderQuestion_IsRead_WithItsPath(string screen, int highlighted)
    {
        var read = Read(screen)!;
        Assert.Equal(PromptKind.FolderTrust, read.Kind);
        Assert.Equal("Trust this folder?", read.Question);
        Assert.EndsWith("demo", Assert.Single(read.Detail));
        Assert.Equal(highlighted, read.Highlighted);
    }

    /// <summary>Claude Code 2.1's own words, read from a real session.</summary>
    [Fact]
    public void ALinksWordsAfterTheWarning_AreLeftOut_AndAPathKeepsEveryWord()
    {
        const string Warned = "/work/demo\n\n Files here can run code without asking. Learn more";
        Assert.Equal(["/work/demo", "Files here can run code without asking."], Read(Trust.Replace("/work/demo", Warned))!.Detail);
        Assert.Equal(["/work/demo. Learn more"], Read(Trust.Replace("/work/demo", "/work/demo. Learn more"))!.Detail);
    }

    [Fact]
    public void WhereTheHighlightStands_IsNoPartOfTheQuestion_ButEveryWordOfItIs()
    {
        var moved = Ruled.Replace(" ❯ 1. Yes\n   2. No", "   1. Yes\n ❯ 2. No");
        Assert.Equal(1, Read(moved)!.Highlighted);
        Assert.Equal(Read(Ruled)!.Fingerprint, Read(moved)!.Fingerprint);
        Assert.NotEqual(Read(Ruled)!.Fingerprint, Read(Ruled.Replace("   make release", "   make releases"))!.Fingerprint);
        Assert.NotEqual(Read(Ruled)!.Fingerprint, Read(Ruled.Replace("2. No", "2. Nope"))!.Fingerprint);
        Assert.NotEqual(Read(Trust)!.Fingerprint, Read(Trust.Replace("/work/demo", "/work/demo2"))!.Fingerprint);
    }

    [Fact]
    public void TextUnderAChoice_BelongsToThatChoice()
    {
        var read = Read(Ruled.Replace("   2. No", "      Only this once\n   2. No"))!;
        Assert.Equal(["Only this once", null], read.Choices.Select(c => c.Note));
    }

    [Fact]
    public void ALongCommandTheTerminalWrapped_IsOneLine()
    {
        var command = "   echo " + new string('a', 60);
        var frame = Frame($"{Rule[..40]}\n{command[..40]}\n{command[40..]}\n Do you want to proceed?\n ❯ 1. Yes\n   2. No", cols: 40,
            wrapped: [false, false, true, false, false, false]);
        Assert.Equal(["echo " + new string('a', 60)], PromptReader.Read("claude", frame)!.Detail);
    }

    [Fact]
    public void ACommandThatPrintsARuleOrAsksToo_HidesNothingAboveIt()
    {
        var read = Read(Ruled.Replace("   make release\n", $"   rm -rf /work\n   {Rule}\n   Do you want to proceed?\n   make release\n"))!;
        Assert.Contains("  rm -rf /work", read.Detail);
        Assert.Contains("  make release", read.Detail);
        Assert.Equal(["Yes", "No"], read.Choices.Select(c => c.Label));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void OnlyAKnownProgram_IsRead(string? agent) => Assert.Null(Read(Ruled, agent));

    public static TheoryData<string, string> Unreadable => new()
    {
        { "its beginning has scrolled away", Ruled[(Ruled.IndexOf(Rule, StringComparison.Ordinal) + Rule.Length)..] },
        { "the program left lines out", Ruled.Replace("   Build the release", "   … +12 lines (ctrl+o to expand)") },
        { "something else stands below it", Ruled + "\n● Done.\n" },
        { "a choice opens a text field", Ruled.Replace("2. No", "2. Type here to tell Claude what to do") },
        { "a choice is missing", Ruled.Replace("   2. No", "   3. No") },
        { "a single choice", Ruled.Replace("   2. No\n", "") },
        { "two choices with the same words", Ruled.Replace("2. No", "2. Yes") },
        { "its first choice is no yes", Ruled.Replace("1. Yes", "1. Postgres") },
        { "it asks something else", Ruled.Replace("Do you want to proceed?", "Which database?") },
        { "nothing says what it is about", Rule + "\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n" },
        { "a character that turns text around", Ruled.Replace("make release", "make \u202Eesaeler") },
        { "a character that does not show", Ruled.Replace("make release", "make\u200B release") },
        { "no highlight", Ruled.Replace("❯", " ") },
        { "trust without a path", Trust.Replace("/work/demo", "this one") },
        { "trust with an edge in the middle", Trust.Replace(" /work/demo\n", $" /work/demo\n{Rule}\n") },
        { "other words for trust", Trust.Replace("Yes, I trust this folder", "Yes, I trust this folder and its repository") },
        { "another trust question", Trust.Replace("Trust this folder?", "Trust this repository and your home folder?") },
        { "more trust choices", Trust.Replace("   Yes, I trust this folder\n", "   Yes, I trust this folder\n   No, start without it\n") },
        { "a shell prompt", "$ ls\nbuild  src\n$ " },
        { "nothing", "" },
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void WhatCannotBeReadWithCertainty_IsNotRead(string why, string screen) => Assert.True(Read(screen) is null, why);
}
