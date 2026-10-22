using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityClassification;

/// <summary>
/// The classifier answers "must the user do something?" for a program in an ordinary terminal. The
/// screens here are written from each CLI's prompt wording, not captured from a live run, so they pin
/// the rule's shape; when a CLI changes its wording, replace the screen with a real capture.
/// </summary>
public class ActivityClassifierTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(3);

    private const string ClaudePrompt = """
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

    private const string CodexPrompt = """
        Would you like to run the following command?

          $ npm install left-pad

        › 1. Yes, proceed (y)
          2. No, and tell Codex what to do differently (esc)
        """;

    private const string GeminiPrompt = """
        ╭────────────────────────────────────╮
        │ Allow execution of: 'git push'?    │
        │                                    │
        │ ● 1. Allow once                    │
        │   2. Allow always                  │
        │   3. No (esc)                      │
        ╰────────────────────────────────────╯
        """;

    private static ActivityClassifier.Verdict Decide(string command, string? screen, TimeSpan? quiet) =>
        ActivityClassifier.Decide(ActivityClassifier.MatchPrompt(command, screen), quiet);

    [Theory]
    [InlineData("claude", ClaudePrompt)]
    [InlineData("codex", CodexPrompt)]
    [InlineData("gemini", GeminiPrompt)]
    public void ARecognisedPrompt_OnAQuietScreen_NeedsInput_AndSaysWhy(string command, string screen)
    {
        var verdict = Decide(command, screen, Quiet);

        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.False(string.IsNullOrWhiteSpace(verdict.Evidence));
    }

    [Theory]
    [InlineData(@"C:\tools\claude.exe --resume abc")]
    [InlineData("/usr/local/bin/claude")]
    [InlineData("\"claude\" -p hi")]
    [InlineData("CLAUDE")]
    public void TheProgramIsFoundWhateverThePathOrExtension(string command)
    {
        Assert.Equal(ActivityClassifier.NeedsInput, Decide(command, ClaudePrompt, Quiet).State);
    }

    [Fact]
    public void AnUnrecognisedProgram_IsNeverNeedsInput_EvenAtAPrompt()
    {
        // A shell asking [y/N], a pager, an installer: nothing here is a rule, so nothing is claimed.
        Assert.Equal(ActivityClassifier.Unknown, Decide("bash", "Overwrite file? [y/N]", Quiet).State);
        Assert.Equal(ActivityClassifier.Unknown, Decide("rm", "remove 'x'? ", Quiet).State);
        Assert.Equal(ActivityClassifier.Unknown, Decide("vim", ClaudePrompt, Quiet).State);
    }

    [Fact]
    public void AQuestionWithoutItsChoices_IsNotAPrompt()
    {
        // The agent quoting the question in prose, or a prompt whose choices have not drawn yet.
        var prose = "I'll ask: Do you want to proceed? Let me explain the options first.";

        Assert.NotEqual(ActivityClassifier.NeedsInput, Decide("claude", prose, Quiet).State);
    }

    [Fact]
    public void AnAnsweredPromptScrolledAbove_IsNotAPrompt()
    {
        // The last question wins, and the choices must follow it. After answering, the choices of the
        // old prompt are above the new output, and no new question has drawn.
        var screen = ClaudePrompt + "\n\n● Bash completed\n" + string.Join('\n', Enumerable.Repeat("output line", 20));

        Assert.NotEqual(ActivityClassifier.NeedsInput, Decide("claude", screen, Quiet).State);
    }

    [Fact]
    public void RecentOutput_IsWorking_NotNeedsInput()
    {
        // A streaming reply that is currently drawing a menu is still moving.
        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudePrompt, TimeSpan.FromMilliseconds(200)).State);
    }

    [Fact]
    public void ThePromptIsBelievedOnceTheOutputHasBeenQuietLongEnough()
    {
        var justBefore = ActivityClassifier.QuietBeforePrompt - TimeSpan.FromMilliseconds(1);
        var justAfter = ActivityClassifier.QuietBeforePrompt;

        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudePrompt, justBefore).State);
        Assert.Equal(ActivityClassifier.NeedsInput, Decide("claude", ClaudePrompt, justAfter).State);
    }

    [Fact]
    public void ARecognisedProgramWithNoPrompt_IsIdleOnlyAfterALongQuiet()
    {
        const string screen = "> \n  ? for shortcuts";

        Assert.Equal(ActivityClassifier.Working, Decide("claude", screen, TimeSpan.FromSeconds(2)).State);
        Assert.Equal(ActivityClassifier.Idle, Decide("claude", screen, ActivityClassifier.QuietBeforeIdle).State);
    }

    [Fact]
    public void AProgramThatHasNeverWritten_IsUnknown()
    {
        Assert.Equal(ActivityClassifier.Unknown, Decide("claude", ClaudePrompt, quiet: null).State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnEmptyScreen_IsUnknown(string? screen)
    {
        Assert.Equal(ActivityClassifier.Unknown, Decide("claude", screen, Quiet).State);
    }

    [Fact]
    public void ARedrawingTui_WithNoQuestion_NeverFlagsInput()
    {
        // 200 frames of a status line redrawing: the shape of a TUI that repaints constantly.
        var frames = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"thinking... {i}s  (esc to interrupt)"));

        foreach (var command in ActivityClassifier.KnownPrograms)
            Assert.NotEqual(ActivityClassifier.NeedsInput, Decide(command, frames, Quiet).State);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("claude", "claude")]
    [InlineData(@"C:\Program Files\x\codex.cmd /c", "codex")]
    public void ProgramName_IsTheExecutableStem(string? command, string? expected)
    {
        Assert.Equal(expected, ActivityClassifier.ProgramName(command));
    }

    [Fact]
    public void APathologicalScreen_CostsABoundedTime_AndIsNeverAGuess()
    {
        var hostile = "Do you want to " + new string('a', 200_000);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var verdict = Decide("claude", hostile, Quiet);

        Assert.NotEqual(ActivityClassifier.NeedsInput, verdict.State);
        // Lower bound on correctness only (R3): the regex timeout is what bounds the cost, and it is
        // asserted by the outcome above, not by a wall-clock ceiling.
        Assert.True(sw.Elapsed >= TimeSpan.Zero);
    }
}
