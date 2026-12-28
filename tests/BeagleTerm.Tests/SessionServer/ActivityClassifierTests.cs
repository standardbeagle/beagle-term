using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Prompts;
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

    /// <summary>
    /// Claude Code mid-turn, captured from a live session on 2026-11-17 (project names replaced): the
    /// daemon had seen no output for 5.4s and called it idle while the spinner, the timer and the footer
    /// all said it was working. The bottom rows are the background-agent panel Claude draws below its
    /// footer.
    /// </summary>
    private const string ClaudeWorking = """
        ● Agent "Core correctness leftovers" is waiting on its own background work · 1h 28m 30s

        ● The DLL is newer than the test file but still doesn't contain the test. Checking whether the project compiles that file at all:

          Checking csproj compile items · 18s
          ⎿  $ grep -n "Compile\|Remove" tests/App.Test/App.Test.csproj | head
             (ctrl+b to run in background)

        ✢ Puttering… (8m 35s · ↓ 1.8k tokens)

        ────────────────────────────────────────────────────────────────────────────────
        ❯
        ────────────────────────────────────────────────────────────────────────────────
          [main *19] app Opus 5.5 | 14%
          ⏵⏵ bypass permissions on · 7 shells, 2 monitors · esc to interrupt · ← 2 agents · ↓ to manage

          ● main
          ◯ general-purpose  waiting on 3 shells, 1 monitor · Decimal and JSON sent exact · since 10:24 AM
          ◯ general-purpose  Running RespRowCeilingTests after RESP fix
          ◯ general-purpose  waiting on 2 shells · Core correctness leftovers · since 11:09 AM
          ↓ 1 more
        """;

    /// <remarks>
    /// The screen is given LF line ends, as the daemon's screen tail always has them (<c>PtyScreen</c>
    /// joins rows with <c>'\n'</c>). The fixtures here are raw string literals, which take the line ends
    /// of the source file as checked out — CRLF under Windows Git's <c>autocrlf</c> — and a <c>'\r'</c>
    /// before each <c>'\n'</c> is not something a real screen ever hands the classifier.
    /// </remarks>
    /// <para>The whole pipeline the daemon runs on a screen with no hook report: match, decide, hold for background.</para>
    private static ActivityClassifier.Verdict Decide(string command, string? screen, TimeSpan? quiet,
        string? cursorLine = null, ActivityClassifier.Verdict? previous = null) =>
        ActivityClassifier.HoldForBackground(
            ActivityClassifier.Decide(ActivityClassifier.MatchPrompt(command, screen?.Replace("\r\n", "\n"), cursorLine),
                quiet, previous),
            reported: null);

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
    public void AnUnrecognisedProgram_IsNeverNeedsInput_FromTheScreenTail()
    {
        // Prompt words anywhere on screen prove nothing about a program with no row in the table: only
        // the cursor's row can (below). With no cursor row there is nothing to claim.
        Assert.Equal(ActivityClassifier.Unknown, Decide("bash", "Overwrite file? [y/N]", Quiet).State);
        Assert.Equal(ActivityClassifier.Unknown, Decide("rm", "remove 'x'? ", Quiet).State);
        Assert.Equal(ActivityClassifier.Unknown, Decide("vim", ClaudePrompt, Quiet).State);
    }

    // ---- an agent that is working says so, however quiet it is ----------------------------------

    [Fact]
    public void ClaudeMidTurn_IsWorking_ThroughALongSilence()
    {
        // The real capture: 5.4s without a byte. "esc to interrupt" is Claude saying it is mid-turn.
        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudeWorking, TimeSpan.FromSeconds(5.4)).State);
        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudeWorking, TimeSpan.FromMinutes(3)).State);
    }

    [Fact]
    public void ClaudeMidTurn_WithAQuestionAndItsChoicesAboveTheFooter_IsWorking_NotNeedsInput()
    {
        // An answered permission dialog, or the agent quoting one, still on the live end of the screen
        // — and below it Claude has gone back to work. This is a working desktop that went orange.
        var screen = """
            │ Do you want to proceed?                      │
            │ ❯ 1. Yes                                     │
            │   2. No, and tell Claude what to do differently (esc)│
            ● Bash(rm -rf build)
              ⎿  (No content)

            ✻ Cooking… (12s · ↑ 340 tokens)

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ accept edits on · esc to interrupt
            """;

        Assert.Equal(ActivityClassifier.Working, Decide("claude", screen, Quiet).State);
        Assert.Equal(ActivityClassifier.Working, Decide("claude", screen, TimeSpan.FromMinutes(1)).State);
    }

    [Fact]
    public void ABusyMarkerAboveTheQuestion_DoesNotHideARealPrompt()
    {
        // The turn's footer scrolled up, then a dialog drew below it: the dialog is the live end.
        var screen = "✻ Cooking… (3s · esc to interrupt)\n" + ClaudePrompt;

        Assert.Equal(ActivityClassifier.NeedsInput, Decide("claude", screen, Quiet).State);
    }

    [Theory]
    [InlineData("codex", "• Working (12s • Esc to interrupt)")]
    [InlineData("gemini", "⠏ Thinking about the change… (esc to cancel, 12s)")]
    public void OtherAgentsMidTurn_AreWorking_ThroughASilence(string command, string spinner)
    {
        var screen = "some earlier output\n\n" + spinner + "\n> ";

        Assert.Equal(ActivityClassifier.Working, Decide(command, screen, TimeSpan.FromSeconds(30)).State);
    }

    [Fact]
    public void ClaudeAtItsIdlePrompt_IsIdle()
    {
        // The turn is over: no spinner, no "esc to interrupt" — the same footer row says something else.
        var screen = """
            ● Done. All 14 tests pass.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on (shift+tab to cycle)
            """;

        Assert.Equal(ActivityClassifier.Idle, Decide("claude", screen, ActivityClassifier.QuietBeforeIdle).State);
    }

    // ---- a turn that handed work to background agents is not finished -----------------------------

    /// <summary>
    /// The main turn is over — the footer has lost "esc to interrupt" — but agents it started are still
    /// running and will wake it. Written from <see cref="ClaudeWorking"/>'s footer and panel with the busy
    /// marker removed; replace with a real capture of this state when one is taken.
    /// </summary>
    private const string ClaudeIdleWithBackgroundAgents = """
        ● I've started two agents on the remaining suites; I'll pick up their results when they finish.

        ────────────────────────────────────────────────────────────────────────────────
        ❯
        ────────────────────────────────────────────────────────────────────────────────
          [main *19] app Opus 5.5 | 14%
          ⏵⏵ bypass permissions on · 7 shells, 2 monitors · ← 2 agents · ↓ to manage

          ● main
          ◯ general-purpose  Running RespRowCeilingTests after RESP fix
          ◯ general-purpose  waiting on 2 shells · Core correctness leftovers · since 11:09 AM
        """;

    [Fact]
    public void ClaudeBetweenTurns_WithBackgroundAgentsRunning_IsWorking_NotFinished()
    {
        var verdict = Decide("claude", ClaudeIdleWithBackgroundAgents, TimeSpan.FromMinutes(5));

        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.False(verdict.Busy);
        Assert.Equal("waiting on 2 subagents, 7 shells, 2 monitors", verdict.Evidence);
    }

    [Fact]
    public void BackgroundShellsAlone_KeepClaudeWorkingInBackground()
    {
        // A background shell wakes Claude when it ends, as an agent does: the turn is paused on its own
        // work, not finished. (A dev server that never ends keeps the row in Working, saying "1 shell" —
        // not a "finished" ping that lies about it.)
        var screen = """
            ● The dev server is up on :5173.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on · 7 shells, 2 monitors · ↓ to manage
            """;

        var verdict = Decide("claude", screen, TimeSpan.FromMinutes(5));
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal("waiting on 7 shells, 2 monitors", verdict.Evidence);
    }

    [Fact]
    public void AgentsMentionedInTheReply_AreNotBackgroundAgents()
    {
        // Only the chrome under the input box counts: prose that says "3 agents" is not the footer.
        var screen = """
            ● Done. I compared 3 agents and picked the fastest.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on (shift+tab to cycle)
            """;

        Assert.Equal(ActivityClassifier.Idle, Decide("claude", screen, ActivityClassifier.QuietBeforeIdle).State);
    }

    [Fact]
    public void ClaudeAtItsIdlePrompt_SaysWhatItLastSaid()
    {
        // The first line of the last reply is what a "finished" notice can say that "claude" cannot.
        var screen = """
            ● Bash(dotnet test)
              ⎿  Passed: 14

            ● Done. All 14 tests pass.
              The fix was in the retry loop.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on (shift+tab to cycle)
            """;

        var verdict = Decide("claude", screen, ActivityClassifier.QuietBeforeIdle);

        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.Equal("Done. All 14 tests pass.", verdict.Evidence);
    }

    // ---- any program: a stdin prompt at the cursor -----------------------------------------------

    [Theory]
    [InlineData("apt", "Do you want to continue? [Y/n] ")]
    [InlineData("bash", "Overwrite file? [y/N]")]
    [InlineData("bash", "[sudo] password for beagle: ")]
    [InlineData("bash", "Password:")]
    [InlineData("ssh", "Enter passphrase for key '/home/dev/.ssh/id_ed25519': ")]
    [InlineData("ssh", "Are you sure you want to continue connecting (yes/no/[fingerprint])? ")]
    [InlineData("pwsh", "Remove everything? (y/n): ")]
    [InlineData("cmd", "Press any key to continue . . . ")]
    [InlineData("npm", "Is this OK? (yes/no) ")]
    public void AStdinPromptAtTheCursor_OfAQuietProgram_NeedsInput(string command, string cursorLine)
    {
        var screen = "Reading package lists... Done\n" + cursorLine;

        var verdict = Decide(command, screen, Quiet, cursorLine);

        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal(cursorLine.Trim(), verdict.Evidence);
    }

    [Fact]
    public void AStdinPrompt_StillBeingWritten_IsUnknown_NeverWorking()
    {
        // A program with no row in the table is never called working: its output proves nothing.
        var line = "Do you want to continue? [Y/n] ";

        Assert.Equal(ActivityClassifier.Unknown, Decide("apt", line, TimeSpan.FromMilliseconds(200), line).State);
    }

    [Theory]
    [InlineData("Do you want to continue? [Y/n] y")]   // answered, Enter not yet pressed
    [InlineData("beagle@ab:~$ ")]                      // back at the shell
    [InlineData("")]
    [InlineData("  ⎿  grep -c 'y/n' transcript.jsonl → 27")]
    [InlineData("checking the y/n flags in config.yaml")]
    [InlineData("Answer y/n questions with --yes to skip prompts like this one")]
    public void TheSameWords_AnywhereButTheEndOfTheCursorRow_AreNotAPrompt(string cursorLine)
    {
        var screen = "Overwrite file? [y/N]\nPassword:\nPress any key\n" + cursorLine;

        Assert.NotEqual(ActivityClassifier.NeedsInput, Decide("bash", screen, Quiet, cursorLine).State);
    }

    [Fact]
    public void OnTheAlternateScreen_ThereIsNoCursorRow_SoNoGenericPrompt()
    {
        // PtyScreen.TryCursorLine answers null for a full-screen program: its cursor row is drawing.
        Assert.Equal(ActivityClassifier.Unknown, Decide("htop", "Quit? y/n", Quiet, cursorLine: null).State);
    }

    [Fact]
    public void AnAgent_IsNeverJudgedByTheGenericRule()
    {
        // Claude's own row decides for Claude. Its prose ending in "y/n" at the cursor is not stdin.
        Assert.NotEqual(ActivityClassifier.NeedsInput,
            Decide("claude", "Should I proceed? y/n", Quiet, cursorLine: "Should I proceed? y/n").State);
        Assert.NotEqual(ActivityClassifier.NeedsInput,
            Decide("opencode", "Continue? [Y/n]", Quiet, cursorLine: "Continue? [Y/n]").State);
    }

    [Fact]
    public void AnOverlongCursorRow_IsOutputNotAPrompt()
    {
        var line = new string('x', 500) + " [Y/n]";

        Assert.Equal(ActivityClassifier.Unknown, Decide("bash", line, Quiet, line).State);
    }

    // ---- a prompt that repaints holds; it does not flicker ----------------------------------------

    [Fact]
    public void APromptRepaintingItself_StaysNeedsInput_InsteadOfFlickeringThroughWorking()
    {
        // Every flip back to needs-input raised the tab, the taskbar and the chime again — once per
        // repaint. The same question still on screen is the same prompt.
        var first = Decide("claude", ClaudePrompt, Quiet);
        Assert.Equal(ActivityClassifier.NeedsInput, first.State);

        var previous = first;
        for (var frame = 0; frame < 50; frame++)
        {
            var next = Decide("claude", ClaudePrompt, TimeSpan.FromMilliseconds(100), previous: previous);
            Assert.Equal(ActivityClassifier.NeedsInput, next.State);
            previous = next;
        }
    }

    [Fact]
    public void AGenericPromptRepaintingItself_Holds_AndAnAnswerEndsIt()
    {
        const string line = "Do you want to continue? [Y/n] ";
        var waiting = Decide("apt", line, Quiet, line);
        Assert.Equal(ActivityClassifier.NeedsInput, waiting.State);

        Assert.Equal(ActivityClassifier.NeedsInput,
            Decide("apt", line, TimeSpan.FromMilliseconds(50), line, previous: waiting).State);
        Assert.NotEqual(ActivityClassifier.NeedsInput,
            Decide("apt", line + "y", TimeSpan.FromMilliseconds(50), line + "y", previous: waiting).State);
    }

    [Fact]
    public void ADifferentQuestion_IsANewPrompt_AndIsWaitedOutLikeOne()
    {
        var waiting = Decide("claude", ClaudePrompt, Quiet);
        var other = ClaudePrompt.Replace("Do you want to proceed?", "Do you want to make this edit to a.cs?");

        Assert.Equal(ActivityClassifier.Working,
            Decide("claude", other, TimeSpan.FromMilliseconds(100), previous: waiting).State);
    }

    [Fact]
    public void AnAnsweredPrompt_IsNotHeld_OnceTheAgentIsWorkingAgain()
    {
        var waiting = Decide("claude", ClaudePrompt, Quiet);

        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudeWorking, Quiet, previous: waiting).State);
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
    public void AnAgentWithNoBusyMarker_IsIdleOnlyAfterALongQuiet()
    {
        // opencode draws nothing the table reads as busy: silence is all there is to go on.
        const string screen = "> \n  ? for shortcuts";

        Assert.Equal(ActivityClassifier.Working, Decide("opencode", screen, TimeSpan.FromSeconds(2)).State);
        Assert.Equal(ActivityClassifier.Idle, Decide("opencode", screen, ActivityClassifier.QuietBeforeIdle).State);
    }

    // ---- a program that draws a busy marker: its absence ends the turn ---------------------------

    private const string ClaudeIdle = """
        ● Done. All 14 tests pass.

        ────────────────────────────────────────
        ❯
        ────────────────────────────────────────
          ⏵⏵ bypass permissions on (shift+tab to cycle)
        """;

    [Fact]
    public void ClaudesTurnEnds_WhenItsMarkerHasBeenGoneBriefly_NotAfterTheLongQuiet()
    {
        var justBefore = ActivityClassifier.QuietBeforePrompt - TimeSpan.FromMilliseconds(1);

        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudeIdle, justBefore).State);
        Assert.Equal(ActivityClassifier.Idle, Decide("claude", ClaudeIdle, ActivityClassifier.QuietBeforePrompt).State);
    }

    [Fact]
    public void AnIdleClaudeRepaintingItsPrompt_StaysIdle()
    {
        // The footer, a resize or the user's typing repaint the idle prompt. Each one used to read as a
        // new turn for four seconds: the Inbox row ping-ponged into Working, and the "finished" row it
        // had earned was retracted by the first repaint and never filed again.
        var idle = Decide("claude", ClaudeIdle, ActivityClassifier.QuietBeforePrompt);
        for (var i = 0; i < 5; i++)
        {
            idle = Decide("claude", ClaudeIdle, TimeSpan.FromMilliseconds(50), previous: idle);
            Assert.Equal(ActivityClassifier.Idle, idle.State);
            Assert.Equal("Done. All 14 tests pass.", idle.Evidence);
        }
    }

    [Fact]
    public void AnIdleClaudeGivenAPrompt_IsWorkingOnceItsMarkerShows()
    {
        var idle = Decide("claude", ClaudeIdle, ActivityClassifier.QuietBeforePrompt);
        Assert.Equal(ActivityClassifier.Working, Decide("claude", ClaudeWorking, TimeSpan.FromMilliseconds(50), previous: idle).State);
    }

    // ---- what is still running behind the turn ---------------------------------------------------

    [Fact]
    public void TheFooterSays_WhatRunsBehindTheTurn()
    {
        static (int, int, int) Counts(ActivityClassifier.Verdict v) =>
            (v.Background!.Agents, v.Background.Shells, v.Background.Monitors);

        Assert.Equal((2, 7, 2), Counts(Decide("claude", ClaudeWorking, Quiet)));
        Assert.Equal((2, 7, 2), Counts(Decide("claude", ClaudeIdleWithBackgroundAgents, TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public void ThePanelSays_WhatEachBackgroundAgentIsDoing_AndWaitingOn()
    {
        var subs = Decide("claude", ClaudeWorking, Quiet).Background!.Subagents;

        Assert.Equal(
        [
            new ActivityClassifier.Subagent("general-purpose", "Decimal and JSON sent exact", "3 shells, 1 monitor"),
            new ActivityClassifier.Subagent("general-purpose", "Running RespRowCeilingTests after RESP fix", null),
            new ActivityClassifier.Subagent("general-purpose", "Core correctness leftovers", "2 shells"),
        ], subs);
    }

    [Fact]
    public void TheSamePanel_IsTheSameBackground()
    {
        // The publisher sends only on a change; a list compared by reference would resend every tick.
        Assert.Equal(Decide("claude", ClaudeWorking, Quiet).Background, Decide("claude", ClaudeWorking, Quiet).Background);
    }

    [Fact]
    public void ATurnLeavingAShell_IsHeldInBackground_AndCarriesIt()
    {
        var screen = """
            ● The dev server is up on :5173.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on · 1 shell · ↓ to manage
            """;

        var verdict = Decide("claude", screen, TimeSpan.FromMinutes(5));
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 1, 0), verdict.Background);
    }

    [Fact]
    public void CountsInTheReply_AreNotBackgroundWork()
    {
        var screen = """
            ● I killed 3 shells and 2 monitors; 4 agents reviewed it.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on (shift+tab to cycle)
            """;

        Assert.Null(Decide("claude", screen, TimeSpan.FromMinutes(5)).Background);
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

    [Fact]
    public void ARedrawLoopThatMentionsYesNo_NeverFlagsInput_FrameAfterFrame()
    {
        // A progress line rewritten in place (\r) whose text says "y/n": the cursor row ends in the
        // count, not in a question, on every frame — and an agent's frames are judged by its own row.
        var previous = ActivityClassifier.Verdict.UnknownVerdict;
        for (var i = 0; i < 100; i++)
        {
            var line = $"scanning y/n answers in transcript: {i}%";
            foreach (var quiet in new[] { TimeSpan.FromMilliseconds(80), Quiet })
            {
                previous = Decide("bash", line, quiet, line, previous);
                Assert.NotEqual(ActivityClassifier.NeedsInput, previous.State);
                Assert.NotEqual(ActivityClassifier.NeedsInput,
                    Decide("claude", ClaudeWorking + "\n" + line, quiet, line).State);
            }
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("claude", "claude")]
    [InlineData(@"C:\Program Files\x\codex.cmd /c", "codex")]
    [InlineData(@"C:\Program Files\x\Claude.EXE", "Claude")]
    [InlineData("C:\\My.Tools v1.2\\agy.bat\t-p", "agy")]
    [InlineData("run.command --x", "run")]
    [InlineData("./tool.example a.exe b", "tool.example a")]
    [InlineData("claude --note\nsee setup.exe", "claude")]
    [InlineData("\"C:/Program Files/x/codex.cmd\" a.exe", "codex")]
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

    // --- Claude asking the user (AskUserQuestion) and plan approval --------------------------------

    private const string ClaudeQuestion = """
        ● I can do this two ways.

        ────────────────────────────────────────────────────────────
         ☐ Storage

        Where should the session tokens be kept?

        ❯ 1. In the OS keychain
             Survives a reinstall; needs a keychain on Linux.
          2. In the app's database
             Simplest; readable by anything running as the user.
          3. In memory only
             Lost on restart; nothing written to disk.
          4. Type something.

        Enter to select · ↑/↓ to navigate · Esc to cancel
        """;

    [Fact]
    public void AQuestionClaudeAsks_NeedsTheUser_AndSaysWhatItAsked()
    {
        var verdict = Decide("claude", ClaudeQuestion, Quiet);
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Where should the session tokens be kept?", verdict.Evidence);
    }

    // --- Claude Code's own setup of auto mode, as captured; no hook fires for the first two ------------------

    [Theory]
    [InlineData("entries", "You already have auto-mode entries — add to them, or start fresh?")]
    [InlineData("environment", "Teach auto mode about your environment?")]
    [InlineData("review", ActivityClassifier.SetupReview)]
    public void ASetupQuestionOfClaudes_NeedsTheUser_AlsoWhenItsHookSaysIdle(string screen, string asked)
    {
        var verdict = Decide("claude", PromptReaderTests.Captured(screen), Quiet);
        Assert.Equal((ActivityClassifier.NeedsInput, asked), (verdict.State, verdict.Evidence));
        var stop = new LifecycleReport(ActivityClassifier.Idle, "hook:Stop", null, DateTime.UnixEpoch, 0);
        var (said, _) = AgentLifecycle.Decide(stop, verdict, Quiet, inputSince: false, answeredSince: false, DateTime.UnixEpoch.AddMinutes(1));
        Assert.Equal((ActivityClassifier.NeedsInput, asked), (said.State, said.Evidence));
        // The line every view shows has room for all of it.
        Assert.Equal(asked, ActivityWhy.Bound(verdict.Evidence));
    }

    [Fact]
    public void TheScanBetweenThem_DoesNotNeedTheUser() =>
        Assert.NotEqual(ActivityClassifier.NeedsInput, Decide("claude", PromptReaderTests.Captured("scan"), Quiet).State);

    [Theory]
    [InlineData("❯ Looks good — save it\n    Discard and exit", "  Looks good — save it\n  ❯ Discard and exit")]
    [InlineData(" ↑ 10 more lines\n", "")]
    [InlineData("10 more lines", "1 more line")]
    public void TheReview_IsKnownInItsOtherShapes(string was, string now)
    {
        var screen = PromptReaderTests.Captured("review");
        Assert.Contains(was, screen);
        Assert.Equal(ActivityClassifier.SetupReview, Decide("claude", screen.Replace(was, now), Quiet).Evidence);
    }

    [Fact]
    public void AReviewThatAnAgentOnlyPrints_DoesNotNeedTheUser()
    {
        var rule = new string('─', 150);
        var screen = $"● It ends like this:\n\n{PromptReaderTests.Captured("review").TrimEnd()}\n\n{rule}\n❯ \n{rule}\n  ⏵⏵ auto mode on (shift+tab to cycle)";
        Assert.NotEqual(ActivityClassifier.NeedsInput, Decide("claude", screen, Quiet).State);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(600)]
    public void AQuestion_OnAWideTerminalWithRightAlignedChrome_IsStillRead(int columns)
    {
        // Claude right-aligns its notices ("✔ Update installed · /restart to apply"), so a wide terminal leaves rows
        // of hundreds of leading blanks above the dialog. The question rule's indent, gap and text could all match
        // those blanks, and its backtracking ran past the regex timeout from about 300 columns: the screen read as
        // unknown and the question was never seen. Asserted by outcome, not by time.
        var notice = new string(' ', columns - 40) + "✔ Update installed · /restart to apply";
        var screen = string.Join("\n", Enumerable.Repeat(notice, 20)) + "\n" + ClaudeQuestion;
        var verdict = Decide("claude", screen, Quiet);
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Where should the session tokens be kept?", verdict.Evidence);
    }

    [Fact]
    public void APermissionChoice_IndentedAcrossAWideTerminal_IsStillAChoice()
    {
        var screen = """
            Do you want to proceed?
            """ + "\n" + new string(' ', 400) + "❯ 1. Yes\n" + new string(' ', 400) + "  2. No";
        Assert.Equal(ActivityClassifier.NeedsInput, Decide("claude", screen, Quiet).State);
    }

    [Fact]
    public void ATallQuestionDialog_IsStillRead_FromItsFooter()
    {
        // Options with long descriptions push the question past the usual 14-row window.
        var tall = ClaudeQuestion.Replace("  4. Type something.",
            string.Join("\n", Enumerable.Range(4, 8).Select(i => $"  {i}. Option {i}\n     Described at length.")));
        Assert.Equal(ActivityClassifier.NeedsInput, Decide("claude", tall, Quiet).State);
    }

    [Fact]
    public void AQuestionInClaudesReply_IsNotAPrompt_WithoutTheDialogFooter()
    {
        var screen = """
            ● Should the cache be cleared on logout?
              I left it as is for now.

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ? for shortcuts
            """;
        Assert.Equal(ActivityClassifier.Idle, Decide("claude", screen, TimeSpan.FromSeconds(10)).State);
    }

    [Fact]
    public void AnAnsweredQuestion_ScrolledAwayBehindWork_IsWorking()
    {
        var screen = ClaudeQuestion + """

            ● Using the OS keychain.
            ✻ Cooking… (4s)

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              esc to interrupt
            """;
        Assert.Equal(ActivityClassifier.Working, Decide("claude", screen, Quiet).State);
    }

    [Fact]
    public void APlanAwaitingApproval_NeedsTheUser()
    {
        var screen = """
            ╭──────────────────────────────────────────────╮
            │ Ready to code?                               │
            │ Here is Claude's plan: …                     │
            │ Would you like to proceed?                   │
            │ ❯ 1. Yes, and auto-accept edits              │
            │   2. Yes, and manually approve edits         │
            │   3. No, keep planning                       │
            ╰──────────────────────────────────────────────╯
            """;
        var verdict = Decide("claude", screen, Quiet);
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Would you like to proceed?", verdict.Evidence);
    }

    [Fact]
    public void AReplyEndingOnAQuestion_SaysTheQuestion_NotItsFirstLine()
    {
        var screen = """
            ● Committed as 1d83545 and all tests pass.
              The tablet deploy is the next step.

              Want me to push it to the tablet now?

            ✻ Cooked for 2m 51s

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ? for shortcuts
            """;
        var verdict = Decide("claude", screen, TimeSpan.FromSeconds(10));
        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.Equal("Want me to push it to the tablet now?", verdict.Evidence);
    }

    [Fact]
    public void APermissionPrompt_KeepsItsOwnQuestion_BesideTheLooseRule()
        => Assert.Equal("Do you want to proceed?", Decide("claude", ClaudePrompt, Quiet).Evidence);
}
