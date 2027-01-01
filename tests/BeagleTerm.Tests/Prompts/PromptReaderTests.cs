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

    /// <summary>The choices have no numbers and differ with the account, so they are read as they stand.</summary>
    [Fact]
    public void TheAccountQuestion_IsRead_WithItsChoices_AndIsNoPermission()
    {
        var read = Read(Messaging.MessageRpcTests.AccountDialog)!;
        Assert.Equal(PromptKind.Account, read.Kind);
        Assert.Equal("This session belongs to another account", read.Question);
        Assert.Equal(["Started as    another account", "Logged in as  dev@example.com"], read.Detail);
        Assert.Equal(["Exit Claude Code", "Change login", "Copy to dev@example.com and continue"], read.Choices.Select(c => c.Label));
        Assert.Equal(0, read.Highlighted);
    }

    [Fact]
    public void AMenuWithoutNumbers_UnderAnyOtherQuestion_IsNotRead()
    {
        Assert.Null(Read(Messaging.MessageRpcTests.AccountDialog.Replace("belongs to another account", "is about to end")));
        Assert.Null(Read(Messaging.MessageRpcTests.AccountDialog + "\n  Delete the session"));
    }

    // ---- Claude Code's own setup of auto mode, as captured from 2.1.358 at 150 columns ------------------------------------------

    internal const string Entries = "You already have auto-mode entries — add to them, or start fresh?";
    private const string SetupOffer = "Auto mode can learn your environment: set it up?";

    internal static string Captured(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-auto-mode", name + ".txt")).ReplaceLineEndings("\n");

    private static ReadPrompt? ReadCaptured(string screen) => PromptReader.Read("claude", Frame(screen, cols: 150));

    [Fact]
    public void ItsQuestionAboutEarlierEntries_IsReadWhole_AndIsNoPermission()
    {
        var read = ReadCaptured(Captured("entries"))!;
        Assert.Equal(PromptKind.Setup, read.Kind);
        Assert.Equal(Entries, read.Question);
        Assert.Empty(read.Detail);
        Assert.Equal(["Add to them (keeps your existing entries)", "Start fresh (replaces the environment section)", "Cancel"], read.Choices.Select(c => c.Label));
        Assert.Equal(0, read.Highlighted);
    }

    /// <summary>
    /// The offer was never captured: its two sentences are the program's, its choices here are made up. Whatever menu stands there
    /// is what is read.
    /// </summary>
    [Theory]
    [InlineData("\n\n")]
    [InlineData("\n")]
    public void TheOffer_IsReadWithTheMenuThatStandsThere(string gap)
    {
        const string about = "Setup teaches auto mode about your repos, tools, and services. It takes about a minute.";
        var read = ReadCaptured(Captured("entries").Replace(Entries, $"{SetupOffer}{gap}  {about}").Replace("Add to them (keeps your existing entries)", "Yes"))!;
        Assert.Equal((PromptKind.Setup, SetupOffer), (read.Kind, read.Question));
        Assert.Equal([about], read.Detail);
        Assert.Equal("Yes", read.Choices[0].Label);
    }

    [Fact]
    public void ASetupQuestionOverTwoRows_IsOneQuestion() =>
        Assert.Equal(Entries, ReadCaptured(Captured("entries").Replace(" start fresh?", "\n  start fresh?"))!.Question);

    public static TheoryData<string, string> SetupWithoutButtons
    {
        get
        {
            var entries = Captured("entries");
            var review = Captured("review");
            var dialog = entries[entries.IndexOf('▔')..].TrimEnd();
            var words = dialog[dialog.IndexOf("  You", StringComparison.Ordinal)..];
            var edge = dialog[..dialog.IndexOf('\n')];
            var box = $"\n\n{new string('─', 150)}\n❯ \n{new string('─', 150)}\n  ⏵⏵ auto mode on (shift+tab to cycle)\n";
            return new()
            {
                { "a form with switches", Captured("environment") },
                { "a scan that asks nothing", Captured("scan") },
                { "a review whose text is not whole", review },
                { "a review whose text is whole", edge + "\n" + review.Replace(" ↑ 10 more lines\n", "") },
                { "a review under a question that is known", edge + "\n  " + SetupOffer + "\n\n" + review },
                { "its beginning has scrolled away", words },
                { "another question", entries.Replace(Entries, "Delete every entry?") },
                { "more words in the question", entries.Replace(Entries, Entries + " (all projects)") },
                { "something stands before the question", entries.Replace("  " + Entries, "  Saved.\n\n  " + Entries) },
                { "choices below the last one shown", entries.Replace("    3. Cancel", "  ↓ 3. Cancel") },
                { "lines not shown", entries.Replace("  enter to confirm", " ↑ 10 more lines\n  enter to confirm") },
                { "a choice that stands apart from the others", $"{edge}\n  {SetupOffer}\n\n    Yes, set it up\n\n  ❯ Not now\n    Never\n\n  enter to confirm · esc to cancel\n" },
                { "the end of all questions", entries.Replace(Entries, "Switch to bypass permissions?") },
                { "it can answer a prompt under it", entries.Replace(Entries, "Use auto mode instead?\n\n  Another prompt is waiting under this one. Switching mode can answer it without showing it.") },
                { "no room for all of it", entries.Replace(Entries, Entries + "\n\n  In this mode nothing is asked (needs a taller window)") },
                { "an agent prints it", "● Claude shows this:\n\n" + words + box },
                { "an agent prints it with its edge", "● Claude shows this:\n\n  " + dialog.Replace("\n", "\n  ") + box },
                { "an agent prints it, and nothing stands below", "● Claude shows this:\n\n  " + dialog.Replace("\n", "\n  ") },
                { "an agent prints it under an older edge", edge + "\n● Claude shows this:\n\n" + words },
            };
        }
    }

    [Theory]
    [MemberData(nameof(SetupWithoutButtons))]
    public void ASetupQuestionNotCertainOrNotWhole_IsNotRead(string why, string screen) => Assert.True(ReadCaptured(screen) is null, why);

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
        { "a choice further down that is not shown", Ruled.Replace("\n\n Esc to cancel", "\n ↓ 3. No, and stop\n\n Esc to cancel") },
        { "a shell prompt", "$ ls\nbuild  src\n$ " },
        { "nothing", "" },
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void WhatCannotBeReadWithCertainty_IsNotRead(string why, string screen) => Assert.True(Read(screen) is null, why);
}
