using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Outcome = BeagleTerm.SessionServer.AutoContinue.Outcome;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// <see cref="AutoContinue"/>: the daemon types "continue" into an agent whose turn a restart cut, once it is
/// settled at its prompt — once per cut, only for an open (or API-error) turn, never at needs-input, never after
/// anyone typed, never over the user's draft, at most <see cref="AutoContinue.CapCount"/> per window.
/// </summary>
public class AutoContinueTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class FakeTarget : IAutoContinueTarget
    {
        private readonly FakeTimeProvider _time;
        private TaskCompletionSource _changed = New();
        public FakeTarget(FakeTimeProvider time, string id = "p1")
        {
            _time = time;
            Id = id;
            LastOutputAt = time.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(30);
            if (time is LoopClock clock) clock.TimerCreated = LoopWaits;
        }
        public string Id { get; }
        public volatile bool Live = true;
        public bool IsLive => Live;
        public volatile ActivityClassifier.Verdict? Verdict = new(ActivityClassifier.Idle);
        public ActivityClassifier.Verdict? Activity(DateTime utcNow) => Live ? Verdict : null;
        private volatile bool _hasPromptRules = true;
        public bool HasPromptRules { get => _hasPromptRules; set => _hasPromptRules = value; }
        public DateTime? LastOutputAt { get; set; }
        public long UserInputSeq { get; set; }
        public long OtherInputSeq { get; set; }
        public int DraftLength { get; set; }
        public LateLoop? Late;
        public Task NextChange() { Late?.Hold(); lock (this) { _looked = _changed; return _changed.Task; } }
        public void Changed() { TaskCompletionSource old; lock (this) { old = _changed; _changed = New(); } old.TrySetResult(); }

        private TaskCompletionSource? _looked;     // the change the loop's latest look will wait on
        private TaskCompletionSource? _waitingOn;  // the change it is waiting on, its look over
        private TaskCompletionSource _waits = New();
        private void LoopWaits()
        {
            TaskCompletionSource old;
            lock (this) { _waitingOn = _looked; old = _waits; _waits = New(); }
            old.TrySetResult();
        }

        /// <summary>
        /// Completes once the coordinator's loop has looked at the target since the last <see cref="Changed"/> and gone
        /// back to waiting. A fixed delay here is a guess at when the thread pool runs the loop: on a loaded machine
        /// its first look came after the test's next change, and it never saw the state the test was about.
        /// </summary>
        public async Task LoopWaitsAsync(Task<Outcome> run)
        {
            while (true)
            {
                Task waits;
                lock (this)
                {
                    if (_waitingOn is not null && ReferenceEquals(_waitingOn, _changed)) return;
                    waits = _waits.Task;
                }
                await Task.WhenAny(waits, run).WaitAsync(Bound);
                Assert.False(run.IsCompleted, "the request ended when it should still be waiting");
            }
        }

        public readonly ConcurrentQueue<string> Typed = new();
        public Func<InputOutcome> Result = () => new InputOutcome(true) { Submitted = true, EnterPresses = 1 };
        public Task<InputOutcome> WriteAsync(string line, CancellationToken ct)
        {
            Typed.Enqueue(line);
            return Task.FromResult(Result());
        }
        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Tells when the loop starts a wait: it creates its recheck timer last, after it has looked.</summary>
    private sealed class LoopClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public Action? TimerCreated;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerCreated?.Invoke();
            return timer;
        }
    }

    /// <summary>
    /// Holds every thread but the test's own until <see cref="Release"/>, wherever it first looks — the clock or the
    /// target: the coordinator's loop, which runs on the thread pool, starts late, as it does under load.
    /// </summary>
    private sealed class LateLoop : IDisposable
    {
        private readonly int _test = Environment.CurrentManagedThreadId;
        private readonly ManualResetEventSlim _released = new(false);
        /// <summary>Set once the loop is held.</summary>
        public readonly ManualResetEventSlim Held = new(false);
        public void Release() => _released.Set();
        public void Hold()
        {
            if (Environment.CurrentManagedThreadId == _test) return;
            Held.Set();
            _released.Wait(Bound);
        }
        public void Dispose() => _released.Set();
    }

    private sealed class LateLoopClock(FakeTimeProvider inner, LateLoop late) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            late.Hold();
            return inner.GetUtcNow();
        }
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => inner.CreateTimer(callback, state, dueTime, period);
    }

    private static readonly AutoContinueRequest Ask = new("continue", "daemon-A");
    private static CutEvidence Cut(TurnAtCut turn = TurnAtCut.Open, string key = "claude:s1") => new(turn, key, "test");

    private static (AutoContinue Coordinator, FakeTimeProvider Time, List<AutoContinue.Report> Reports) New()
    {
        var time = new LoopClock(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        var reports = new List<AutoContinue.Report>();
        var c = new AutoContinue(time) { Enabled = true };
        c.Reported = r => { lock (reports) reports.Add(r); };
        return (c, time, reports);
    }

    /// <summary>Waits until the coordinator's loop is at its wait, then advances the fake clock and wakes it.</summary>
    private static async Task StepAsync(FakeTimeProvider time, FakeTarget target, Task<Outcome> run, TimeSpan by)
    {
        await target.LoopWaitsAsync(run);
        time.Advance(by);
        target.Changed();
    }

    [Fact]
    public async Task ASettledIdleAgent_IsTypedIntoOnce_AndTheReportSaysSo()
    {
        var (c, time, reports) = New();
        var target = new FakeTarget(time);
        Assert.Equal(Outcome.Fired, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
        Assert.Equal(["continue"], target.Typed);
        var report = Assert.Single(reports);
        Assert.Equal(Outcome.Fired, report.Outcome);
        Assert.Equal("p1", report.ProcessId);
    }

    /// <summary>A dialog the daemon takes for idle: the line waits for the input box, and the tries are not lines the cap counts.</summary>
    [Fact]
    public async Task NoInputBoxOnTheScreen_IsWaitedOut()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Result = () => InputOutcome.Refused(InputOutcome.NoInputBox) };
        var run = c.Arm(target, Ask, Cut());
        for (var i = 0; i < 2 * AutoContinue.CapCount; i++) await StepAsync(time, target, run, TimeSpan.FromSeconds(1));
        await target.LoopWaitsAsync(run);
        Assert.True(target.Typed.Count > AutoContinue.CapCount, $"tried {target.Typed.Count} times");
        target.Result = () => new InputOutcome(true) { Submitted = true, EnterPresses = 1 };
        target.Changed();
        Assert.Equal(Outcome.Fired, await run.WaitAsync(Bound));
    }

    [Fact]
    public async Task TheSameCut_NeverFiresTwice_EvenForANewProcessOfTheSameConversation()
    {
        var (c, time, _) = New();
        await c.Arm(new FakeTarget(time, "p1"), Ask, Cut()).WaitAsync(Bound);
        var second = new FakeTarget(time, "p2");
        Assert.Equal(Outcome.AlreadyDone, await c.Arm(second, Ask, Cut()).WaitAsync(Bound));
        Assert.Empty(second.Typed);
        // A later cut of the same conversation is a new cut.
        Assert.Equal(Outcome.Fired, await c.Arm(second, Ask with { Cut = "daemon-B" }, Cut()).WaitAsync(Bound));
    }

    [Theory]
    // Ints, not the enums: they are internal, and a public theory cannot take them.
    [InlineData((int)TurnAtCut.Ended, (int)Outcome.TurnNotOpen)]
    [InlineData((int)TurnAtCut.UserInterrupted, (int)Outcome.UserInterrupted)]
    [InlineData((int)TurnAtCut.Unknown, (int)Outcome.UnknownTurn)]
    public async Task OnlyAnOpenTurn_IsContinued(int turnValue, int expectedValue)
    {
        var turn = (TurnAtCut)turnValue;
        var expected = (Outcome)expectedValue;
        var (c, time, reports) = New();
        var target = new FakeTarget(time);
        Assert.Equal(expected, await c.Arm(target, Ask, Cut(turn)).WaitAsync(Bound));
        Assert.Empty(target.Typed);
        Assert.Empty(reports);
    }

    [Fact]
    public async Task ATurnThatEndedOnAnApiError_IsContinued()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time);
        Assert.Equal(Outcome.Fired, await c.Arm(target, Ask, Cut(TurnAtCut.EndedError)).WaitAsync(Bound));
    }

    [Fact]
    public async Task AKeyOfTheUsers_Disarms()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        var run = c.Arm(target, Ask, Cut());
        await target.LoopWaitsAsync(run);
        target.UserInputSeq++;
        target.Verdict = new(ActivityClassifier.Idle);
        target.Changed();
        Assert.Equal(Outcome.UserTyped, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task AnotherClientsInput_Disarms()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        var run = c.Arm(target, Ask, Cut());
        await target.LoopWaitsAsync(run);
        target.OtherInputSeq++;
        target.Verdict = new(ActivityClassifier.Idle);
        target.Changed();
        Assert.Equal(Outcome.OtherInput, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task NeedsInput_Disarms_AndNothingIsEverTypedIntoIt()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.NeedsInput, "Do you trust the files in this folder?") };
        Assert.Equal(Outcome.NeedsInput, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task TheAgentGoingBackToWorkOnItsOwn_AfterItWasAtItsPrompt_Disarms()
    {
        var (c, time, _) = New();
        // At its prompt, quiet past QuietBeforeIdle but not yet past the settle.
        var target = new FakeTarget(time) { LastOutputAt = time.GetUtcNow().UtcDateTime - ActivityClassifier.QuietBeforeIdle };
        var run = c.Arm(target, Ask, Cut());
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);
        // Then its own busy marker, with nobody's input: a turn of its own.
        target.Verdict = new(ActivityClassifier.Working, Marked: true, Busy: true);
        target.LastOutputAt = time.GetUtcNow().UtcDateTime;
        target.Changed();
        Assert.Equal(Outcome.AgentWorking, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    /// <summary>
    /// The 2026-12-07 replace: a resumed Claude (the cut left its conversation's last turn open) draws its busy marker
    /// while it comes up, then sits idle at its prompt. It was armed and stood down as "AgentWorking" 1.5s later, and
    /// nothing was ever typed. The busy marker before the agent was ever at its prompt is start-up, waited through.
    /// </summary>
    [Fact]
    public async Task AResumedAgent_BusyWhileItComesUp_ThenIdleAtItsPrompt_IsContinued()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working, Marked: true, Busy: true) };
        target.LastOutputAt = time.GetUtcNow().UtcDateTime;
        var run = c.Arm(target, Ask, Cut(TurnAtCut.Open));
        await StepAsync(time, target, run, TimeSpan.FromSeconds(2));
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);

        // At its prompt now: the marker is gone and the screen goes quiet.
        target.Verdict = new(ActivityClassifier.Idle, Marked: true);
        target.LastOutputAt = time.GetUtcNow().UtcDateTime;
        await StepAsync(time, target, run, ActivityClassifier.QuietBeforeIdle + AutoContinue.Settle);
        Assert.Equal(Outcome.Fired, await run.WaitAsync(Bound));
        Assert.Equal(["continue"], target.Typed);
    }

    [Fact]
    public async Task AResumedAgentWhoseSessionStartHookSaysIdle_IsContinued_ThoughItsFooterNeverGoesQuiet()
    {
        // Claude's SessionStart(resume) hook: at its prompt. Its footer repaints, so the screen is never quiet for
        // QuietBeforeIdle — the hook's word, held for the settle, is what the continue acts on.
        var (c, time, _) = New();
        var now = time.GetUtcNow().UtcDateTime;
        var target = new FakeTarget(time)
        {
            Verdict = new(ActivityClassifier.Idle, Marked: true, Source: "hook:SessionStart", ReportedAt: now),
            LastOutputAt = now,
        };
        var run = c.Arm(target, Ask, Cut(TurnAtCut.Open));
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);

        target.LastOutputAt = time.GetUtcNow().UtcDateTime + AutoContinue.Settle;   // still repainting
        await StepAsync(time, target, run, AutoContinue.Settle);
        Assert.Equal(Outcome.Fired, await run.WaitAsync(Bound));
        Assert.Equal(["continue"], target.Typed);
    }

    [Fact]
    public async Task AnAgyThatSaysIdleOverOsc7501_IsContinued_ThoughItHasNoPromptRules()
    {
        // agy reports its own state (OSC 7501 state=idle) and has no prompt rules here. Its word is the agent's own,
        // like a hook's: an agy cut off by a restart used to sit "no prompt rules for this agent" until ArmWait.
        var (c, time, _) = New();
        var now = time.GetUtcNow().UtcDateTime;
        var target = new FakeTarget(time)
        {
            HasPromptRules = false,
            Verdict = new(ActivityClassifier.Idle, Source: ActivityClassifier.OwnWordOsc, ReportedAt: now),
            LastOutputAt = now,
        };
        var run = c.Arm(target, Ask, Cut(TurnAtCut.Open, "agy:p1"));
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);
        await StepAsync(time, target, run, AutoContinue.Settle);
        Assert.Equal(Outcome.Fired, await run.WaitAsync(Bound));
        Assert.Equal(["continue"], target.Typed);
    }

    [Fact]
    public async Task ARulelessAgentMerelyQuiet_IsStillNotContinued()
    {
        // The screen's idle of an agent with no rules is only silence: that stays no reason to type.
        var (c, time, _) = New();
        var target = new FakeTarget(time) { HasPromptRules = false, Verdict = new(ActivityClassifier.Idle) };
        var run = c.Arm(target, Ask, Cut(TurnAtCut.Open, "agy:p1"));
        await StepAsync(time, target, run, AutoContinue.ArmWait + TimeSpan.FromSeconds(1));
        Assert.Equal(Outcome.TimedOut, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task AnAgentStillBusyAtTheDeadline_GivesUp_NeverHangs()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working, Marked: true, Busy: true) };
        var run = c.Arm(target, Ask, Cut());
        await StepAsync(time, target, run, AutoContinue.ArmWait + TimeSpan.FromSeconds(1));
        Assert.Equal(Outcome.TimedOut, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task TheArmWait_CountsFromTheArm_NotFromWhenItsLoopFirstRuns()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        using var late = new LateLoop();
        var c = new AutoContinue(new LateLoopClock(time, late)) { Enabled = true };
        var target = new FakeTarget(time) { Late = late, Verdict = new(ActivityClassifier.Working, Marked: true, Busy: true) };
        var run = c.Arm(target, Ask, Cut());
        // The whole window passes before the loop has looked at the clock once.
        time.Advance(AutoContinue.ArmWait + TimeSpan.FromSeconds(1));
        late.Release();
        Assert.Equal(Outcome.TimedOut, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task TypingBetweenTheArmAndItsLoopFirstRunning_CountsAsTyped()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        using var late = new LateLoop();
        var c = new AutoContinue(new LateLoopClock(time, late)) { Enabled = true };
        var target = new FakeTarget(time) { Late = late }; // settled at its prompt: it would be typed into at once
        var run = c.Arm(target, Ask, Cut());
        target.UserInputSeq++; // the user types before the loop has looked
        late.Release();
        Assert.Equal(Outcome.UserTyped, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task TypingAfterTheLastLook_CountsAsTyped_WhenTheTimeIsUpByTheSameLook()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        using var late = new LateLoop();
        var c = new AutoContinue(new LateLoopClock(time, late)) { Enabled = true };
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working, Marked: true, Busy: true) };
        var run = c.Arm(target, Ask, Cut());
        Assert.True(late.Held.Wait(Bound)); // it has looked at the input, and is about to read the clock
        target.UserInputSeq++;
        time.Advance(AutoContinue.ArmWait);
        late.Release();
        Assert.Equal(Outcome.UserTyped, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task StartupOutput_IsWaitedThrough_UntilTheAgentIsQuietPastIdlePlusTheSettle()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        target.LastOutputAt = time.GetUtcNow().UtcDateTime;
        var run = c.Arm(target, Ask, Cut());

        // Idle, but only just quiet: not yet.
        target.Verdict = new(ActivityClassifier.Idle);
        await StepAsync(time, target, run, ActivityClassifier.QuietBeforeIdle);
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);
        Assert.Empty(target.Typed);

        await StepAsync(time, target, run, AutoContinue.Settle);
        Assert.Equal(Outcome.Fired, await run.WaitAsync(Bound));
    }

    [Fact]
    public async Task AGenericIdleOrAnAgentWithoutPromptRules_IsNeverTypedInto()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Idle, Generic: true) };
        var run = c.Arm(target, Ask, Cut());
        await StepAsync(time, target, run, TimeSpan.FromSeconds(30));
        // Rules off BEFORE the verdict turns specific: the loop reads the verdict and then HasPromptRules on its own
        // thread, and the other order let it see a specific Idle with rules still on, and type (seen on CI).
        target.HasPromptRules = false;
        target.Verdict = new(ActivityClassifier.Idle);
        await StepAsync(time, target, run, AutoContinue.ArmWait);
        Assert.Equal(Outcome.TimedOut, await run.WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task AnAgentThatNeverSettles_TimesOut()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        var run = c.Arm(target, Ask, Cut());
        await StepAsync(time, target, run, AutoContinue.ArmWait - TimeSpan.FromSeconds(1));
        await target.LoopWaitsAsync(run);
        Assert.False(run.IsCompleted);
        await StepAsync(time, target, run, TimeSpan.FromSeconds(2));
        Assert.Equal(Outcome.TimedOut, await run.WaitAsync(Bound));
    }

    [Fact]
    public async Task APendingDraft_Skips()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { DraftLength = 5 };
        Assert.Equal(Outcome.DraftPresent, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task AProcessThatExits_StandsDown()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Live = false };
        Assert.Equal(Outcome.Exited, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
    }

    [Fact]
    public async Task TheDaemonWideCap_Holds_ThenFreesUpAfterTheWindow()
    {
        var (c, time, _) = New();
        for (var i = 0; i < AutoContinue.CapCount; i++)
            Assert.Equal(Outcome.Fired, await c.Arm(new FakeTarget(time, "p" + i), Ask, Cut(key: "k" + i)).WaitAsync(Bound));
        var over = new FakeTarget(time, "over");
        Assert.Equal(Outcome.RateLimited, await c.Arm(over, Ask, Cut(key: "over")).WaitAsync(Bound));
        Assert.Empty(over.Typed);

        time.Advance(AutoContinue.CapWindow);
        Assert.Equal(Outcome.Fired, await c.Arm(new FakeTarget(time, "later"), Ask, Cut(key: "later")).WaitAsync(Bound));
    }

    [Fact]
    public async Task TurnOff_StandsDownAnArmedRequest_AndTheConversationIsNotArmedAgain()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        var run = c.Arm(target, Ask, Cut());
        await target.LoopWaitsAsync(run);
        Assert.True(c.TurnOff("p1"));
        Assert.Equal(Outcome.TurnedOff, await run.WaitAsync(Bound));
        Assert.Equal(Outcome.TurnedOff, await c.Arm(new FakeTarget(time, "p2"), Ask with { Cut = "daemon-B" }, Cut()).WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task ALineTypedButNotSubmitted_IsReportedHonestly()
    {
        var (c, time, reports) = New();
        var target = new FakeTarget(time) { Result = () => new InputOutcome(true, InputOutcome.NotSubmitted) { Submitted = false, EnterPresses = 4 } };
        Assert.Equal(Outcome.NotSubmitted, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
        Assert.Equal(Outcome.NotSubmitted, Assert.Single(reports).Outcome);
    }

    [Fact]
    public async Task SwitchedOffForTheDaemon_NothingArms()
    {
        var (c, time, _) = New();
        c.Enabled = false;
        var target = new FakeTarget(time);
        Assert.Equal(Outcome.Off, await c.Arm(target, Ask, Cut()).WaitAsync(Bound));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task ASecondArmOfTheSameProcess_IsRefusedWhileTheFirstWaits()
    {
        var (c, time, _) = New();
        var target = new FakeTarget(time) { Verdict = new(ActivityClassifier.Working) };
        var first = c.Arm(target, Ask, Cut());
        Assert.Equal(Outcome.AlreadyArmed, await c.Arm(target, Ask with { Cut = "daemon-B" }, Cut(key: "other")).WaitAsync(Bound));
        c.Forget("p1");
        Assert.Equal(Outcome.TurnedOff, await first.WaitAsync(Bound));
    }

    [Theory]
    [InlineData("""{"text":"continue","cut":"abc"}""", "continue")]
    [InlineData("""{"text":"go\non\tplease\u001b[2J","cut":"abc"}""", "go on please[2J")]
    public void Parse_TakesOneSafeLine(string json, string expected)
    {
        var r = AutoContinue.Parse(JsonDocument.Parse(json).RootElement);
        Assert.Equal(expected, r!.Text);
        Assert.Equal("abc", r.Cut);
    }

    [Theory]
    [InlineData("""{"text":"continue"}""")]
    [InlineData("""{"cut":"abc"}""")]
    [InlineData("""{"text":"   ","cut":"abc"}""")]
    [InlineData("""{"text":"continue","cut":""}""")]
    [InlineData("""{"text":"continue","cut":"a\u0001b"}""")]
    [InlineData("\"continue\"")]
    public void Parse_RefusesWhatIsMalformed(string json) => Assert.Null(AutoContinue.Parse(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void Parse_CapsTheText()
    {
        var r = AutoContinue.Parse(JsonDocument.Parse($$"""{"text":"{{new string('a', 500)}}","cut":"c"}""").RootElement);
        Assert.Equal(AutoContinue.MaxTextChars, r!.Text.Length);
    }

    [Fact]
    public void Evidence_KeysOnTheClaudeSessionId_ElseOnTheCommandLineAndDirectory()
    {
        using var temp = TestTempDir.Create("ac-ev");
        var root = temp.Path;
        var dir = temp.Directory("p");
        const string sid = "0f8b3c1e-6a2d-4e5f-9b7a-1c2d3e4f5a6b";
        File.WriteAllText(Path.Combine(dir, sid + ".jsonl"),
            """{"type":"user","message":{"role":"user","content":"go"}}""" + "\n");
        var ev = AutoContinue.Evidence(root, "claude", ["--resume", sid.ToUpperInvariant()], "/w", DateTime.UtcNow);
        // FromArgv holds the id to a UUID; the file name decides the key's case.
        Assert.Equal(TurnAtCut.Open, ev.Turn);
        Assert.Equal("claude:" + sid, ev.ConversationKey);

        var other = AutoContinue.Evidence(root, "codex", ["resume"], "/w", DateTime.UtcNow);
        Assert.Equal(TurnAtCut.Unknown, other.Turn);
        Assert.StartsWith("argv:", other.ConversationKey);
    }
}

/// <summary>
/// The real terminal side: <see cref="ManagedProcessTarget"/> types through <see cref="InputPolicy.AutoContinue"/>,
/// the draft's input sequence numbers tell a user's key from a terminal's reply, and the note is posted and its
/// [Turn off for this agent] action turns it off.
/// </summary>
public class AutoContinueTerminalTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class QuietPty : IPtyConnection
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _writes = new();
        /// <param name="screen">What the program draws as it starts.</param>
        public QuietPty(string screen = "") => ReaderStream = new Reader(_killed.Task, Encoding.UTF8.GetBytes(screen));
        public Stream ReaderStream { get; }
        public Stream WriterStream => _writes;
        public string Typed { get { lock (_writes) return Encoding.UTF8.GetString(_writes.ToArray()); } }
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => _killed.Task.IsCompleted;
        public void Kill() => _killed.TrySetResult();
        public void Resize(int c, int r) { }
        public void Dispose() => _killed.TrySetResult();

        private sealed class Reader(Task killed, byte[] screen) : Stream
        {
            private bool _drawn = screen.Length == 0;
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                if (!_drawn)
                {
                    _drawn = true;
                    screen.CopyTo(b);
                    return screen.Length;
                }
                await killed.WaitAsync(ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private static (ProcessRpcHandler Processes, ManagedProcess Process, QuietPty Pty) Rig(string id, string command = "claude")
    {
        var processes = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>());
        const string rule = "────────────────────";
        var pty = new QuietPty(command == "claude" ? $"{rule}\r\n❯ \r\n{rule}\r\n" : "");
        var process = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-ac", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null);
        process.AttachAndStartReading(null);
        processes.SeedProcessForTest(process);
        ProcessTokens.Issue(id);
        // Claude Code is typed into only while its input box is on the screen.
        Assert.True(command != "claude" || SpinWait.SpinUntil(() => process.InputBoxText() is not null, Bound), "the input box is drawn");
        return (processes, process, pty);
    }

    [Fact]
    public async Task AnIdleClaude_IsTypedIntoThroughTheAutoContinuePolicy()
    {
        var id = "p-ac-" + Guid.NewGuid().ToString("N")[..8];
        var (processes, process, pty) = Rig(id);
        process.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var c = new AutoContinue { Enabled = true };
        var outcome = await c.Arm(new ManagedProcessTarget(processes, process), new("continue", "cut-1"),
            new CutEvidence(TurnAtCut.Open, "claude:" + id, "test")).WaitAsync(Bound);
        Assert.Equal(AutoContinue.Outcome.Fired, outcome);
        Assert.StartsWith("continue", pty.Typed);
        Assert.Contains("\r", pty.Typed);
    }

    [Fact]
    public void ThePolicy_RefusesAPlainShell_AndNeedsInput()
    {
        var (_, shell, _) = Rig("p-ac-sh-" + Guid.NewGuid().ToString("N")[..8], "bash");
        shell.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        Assert.Equal(InputOutcome.NotAnAgent, TerminalInputWriter.Precheck(shell, InputPolicy.AutoContinue)?.Reason);

        var (_, claude, _) = Rig("p-ac-ni-" + Guid.NewGuid().ToString("N")[..8]);
        claude.ReportActivity(ActivityClassifier.NeedsInput, "Trust this folder?", DateTime.UtcNow);
        Assert.Equal(InputOutcome.Busy, TerminalInputWriter.Precheck(claude, InputPolicy.AutoContinue)?.Reason);
        claude.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        Assert.Null(TerminalInputWriter.Precheck(claude, InputPolicy.AutoContinue));
    }

    [Fact]
    public void UserInputSeq_CountsKeys_NotTerminalReplies()
    {
        var draft = new UserDraft(new FakeTimeProvider());
        draft.ObserveUser("\u001b[12;40R"u8);            // cursor position report
        draft.ObserveUser("\u001b[?1;2c"u8);             // device attributes
        draft.ObserveUser("\u001b]11;rgb:0000/0000/0000\u001b\\"u8); // background colour reply
        draft.ObserveUser("\u001b[I"u8);                 // focus in
        Assert.Equal(0, draft.UserInputSeq);
        draft.ObserveUser("y"u8);
        Assert.True(draft.UserInputSeq > 0);
    }

    [Fact]
    public void UserInputSeq_KeepsAKeyThrownAwayInTheMiddleOfATerminalReply()
    {
        var draft = new UserDraft(new FakeTimeProvider());
        draft.ObserveUser("\u001b]11;rgb:0000/"u8);
        draft.ObserveThrownAway(fromUser: true);
        draft.ObserveUser("0000/0000\u001b\\"u8);       // the reply's end takes back what its own bytes counted
        Assert.Equal(1, draft.UserInputSeq);
        Assert.Equal(0, draft.Length);
    }

    [Fact]
    public void OtherInputSeq_CountsEveryWrite_EnterOrNot()
    {
        var draft = new UserDraft(new FakeTimeProvider());
        draft.ObserveOther("abc"u8);
        Assert.Equal(1, draft.OtherInputSeq);
        draft.ObserveOther("\r"u8);
        Assert.Equal(2, draft.OtherInputSeq);
        Assert.Equal(0, draft.UserInputSeq);
    }

    [Fact]
    public async Task TheNote_IsPinnedOnTheTerminal_AndTurnOffTurnsItOffForTheAgent()
    {
        var id = "p-ac-note-" + Guid.NewGuid().ToString("N")[..8];
        var (processes, _, _) = Rig(id);
        var surfaces = new SurfaceRpcHandler(_ => null);
        var c = new AutoContinue { Enabled = true };
        using var registration = processes.WireAutoContinue(c, surfaces);

        // Known to the coordinator (as an armed process would be), then reported fired.
        _ = c.Arm(new NeverReady(id), new("continue", "cut-1"), new CutEvidence(TurnAtCut.Open, "claude:" + id, "test"));
        c.Reported!(new AutoContinue.Report(id, "claude:" + id, "cut-1", "continue", AutoContinue.Outcome.Fired, null));

        var note = Assert.Single(surfaces.Store.List(), r => r.OwnerProcessId == id);
        Assert.Equal("pinned", note.Placement);
        Assert.Equal(UserConsent.Carrier, note.Carrier);
        Assert.StartsWith(ProcessRpcHandler.AutoContinueNotePrefix, note.Id);
        Assert.Equal(ProcessRpcHandler.AutoContinueTurnOffAction, Assert.Single(note.Actions).Id);

        Assert.True(processes.AnswerAutoContinueNoteForTest(id, note.Id, ProcessRpcHandler.AutoContinueTurnOffAction));
        Assert.Equal(AutoContinue.Outcome.TurnedOff, await c.Arm(new NeverReady(id), new("continue", "cut-2"),
            new CutEvidence(TurnAtCut.Open, "claude:" + id, "test")).WaitAsync(Bound));
        var after = Assert.Single(surfaces.Store.List(), r => r.OwnerProcessId == id);
        Assert.Empty(after.Actions);
        Assert.Contains("off", after.Title!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A target that never settles (working), so an armed request stays armed.</summary>
    private sealed class NeverReady(string id) : IAutoContinueTarget
    {
        public string Id => id;
        public bool IsLive => true;
        public ActivityClassifier.Verdict? Activity(DateTime utcNow) => new(ActivityClassifier.Working);
        public bool HasPromptRules => true;
        public DateTime? LastOutputAt => DateTime.UtcNow;
        public long UserInputSeq => 0;
        public long OtherInputSeq => 0;
        public int DraftLength => 0;
        public Task NextChange() => Task.Delay(TimeSpan.FromSeconds(1));
        public Task<InputOutcome> WriteAsync(string line, CancellationToken ct) => throw new InvalidOperationException("never ready");
    }
}
