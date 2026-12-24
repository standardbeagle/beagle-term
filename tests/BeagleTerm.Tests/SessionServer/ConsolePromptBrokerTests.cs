using System.Collections.Concurrent;
using BeagleTerm.PowerShell.Prompts;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="ConsolePromptBroker"/> without a runspace: what a prompt sends, records and does on each way it ends.
/// </summary>
public sealed class ConsolePromptBrokerTests
{
    private const string Secret = "tok-9f8e7d-SECRET";

    private sealed class Sink
    {
        public ConcurrentQueue<string> Notifications { get; } = new();
        public ConcurrentQueue<string> Transcript { get; } = new();
        public ConcurrentQueue<string> Stops { get; } = new();
        public TaskCompletionSource<string> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConsolePromptBroker.Reporter Reporter => new(
            n =>
            {
                Notifications.Enqueue(n);
                if (n.Contains("sm.promptOpened")) Opened.TrySetResult(n);
                return Task.CompletedTask;
            },
            Transcript.Enqueue,
            Stops.Enqueue);

        public string Everything => string.Join("\n", Notifications.Concat(Transcript).Concat(Stops));
    }

    private static readonly ConsolePromptRequest SecureToken = new(ConsolePromptKind.Fields, null, null,
        [new ConsolePromptField("token", "token", Secure: true)]);

    private static async Task<ConsolePromptBroker.OpenPrompt> OpenedPrompt(ConsolePromptBroker broker, Sink sink)
    {
        await sink.Opened.Task.WaitAsync(TestTimeouts.Hang);
        return Assert.Single(broker.OpenFor("sm-1"));
    }

    [Fact]
    public async Task Answer_ReachesTheHost_AndTheSecretIsNeitherSentNorRecorded()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, CancellationToken.None);

        var open = await OpenedPrompt(broker, sink);
        Assert.Equal("ex-1", open.ExecutionId);
        Assert.True(broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = Secret })));

        var answer = await asking.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Secret, answer.Values["token"]);
        Assert.Empty(broker.OpenFor("sm-1"));
        Assert.Equal("token: " + ConsolePromptBroker.HiddenInput, Assert.Single(sink.Transcript));
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains("answered") && n.Contains("[hidden input]"));
        Assert.DoesNotContain(Secret, sink.Everything);
        Assert.Empty(sink.Stops);
        // Answered once: a second answer finds nothing open.
        Assert.False(broker.TryAnswer(open.PromptId, null));
    }

    [Fact]
    public async Task PlainAnswer_IsRecordedAsTyped()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        var request = new ConsolePromptRequest(ConsolePromptKind.Fields, null, null, [new ConsolePromptField("name", "name")]);
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(request, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);
        broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["name"] = "Ada" }));
        await asking.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("name: Ada", Assert.Single(sink.Transcript));
    }

    [Fact]
    public async Task Cancel_StopsTheCommand_WithTheUsersReason()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);

        Assert.True(broker.TryAnswer(open.PromptId, null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(ConsolePromptBroker.CancelledMessage, Assert.Single(sink.Stops));
        Assert.Equal("token: (cancelled)", Assert.Single(sink.Transcript));
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains("cancelled"));
    }

    [Fact]
    public async Task Silence_ForTheWholeBudget_StopsTheCommandAndSaysWhy()
    {
        var time = new FakeTimeProvider();
        var broker = new ConsolePromptBroker(time) { AnswerBudget = TimeSpan.FromMinutes(10) };
        var sink = new Sink();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, CancellationToken.None);
        await OpenedPrompt(broker, sink);

        time.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(ConsolePromptBroker.TimedOutMessage(TimeSpan.FromMinutes(10)), Assert.Single(sink.Stops));
        Assert.Contains("10 minutes", sink.Stops.Single());
        Assert.Equal("token: (no answer)", Assert.Single(sink.Transcript));
        Assert.Contains(sink.Notifications, n => n.Contains("timed-out"));
    }

    [Fact]
    public async Task CommandStopped_ClosesThePrompt_WithoutAStopOfItsOwn()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        using var cts = new CancellationTokenSource();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, cts.Token);
        await OpenedPrompt(broker, sink);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(sink.Stops);
        Assert.Empty(broker.OpenFor("sm-1"));
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains("stopped"));
    }

    [Fact]
    public async Task APromptLeftWaiting_IsNoticed_AndTheNoticeTakenBackWhenItCloses()
    {
        var time = new FakeTimeProvider();
        var broker = new ConsolePromptBroker(time) { NoticeAfter = TimeSpan.FromSeconds(15) };
        var noticed = new ConcurrentQueue<(string Id, string Question)>();
        var withdrawn = new ConcurrentQueue<string>();
        broker.Waiting = (id, q) => noticed.Enqueue((id, q));
        broker.Closed = (id, _, _) => withdrawn.Enqueue(id);
        var sink = new Sink();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);

        time.Advance(TimeSpan.FromSeconds(16));
        var (id, question) = Assert.Single(noticed);
        Assert.Equal(open.PromptId, id);
        Assert.Equal("token", question);

        broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = Secret }));
        await asking.WaitAsync(TestTimeouts.Hang);
        // Taken back once the answer is on its way, not before it (below): so eventually, and exactly once.
        await AssertEventually(() => !withdrawn.IsEmpty);
        Assert.Equal(open.PromptId, Assert.Single(withdrawn));
    }

    /// <summary>
    /// Taking the notice back writes the post store, which on a busy disk took 1.8 s; it ran before the answer was
    /// handed to the host, so a Read-Host answered on the phone (and reported answered there) kept the desktop's block
    /// asking (#478). The answer and <c>sm.promptClosed</c> must not wait on it.
    /// </summary>
    [Fact]
    public async Task ASlowNoticeWithdraw_DelaysNeitherTheAnswerNorTheClose()
    {
        var broker = new ConsolePromptBroker { NoticeAfter = TimeSpan.Zero };
        var noticed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var withdrawn = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Waiting = (_, _) => noticed.TrySetResult();
        // A withdraw that is still writing when the answer arrives; bounded past the wait below, so a regression fails
        // there instead of hanging the run.
        broker.Closed = (id, _, _) =>
        {
            release.Wait(TestTimeouts.Hang * 2);
            withdrawn.TrySetResult(id);
        };
        var sink = new Sink();
        var request = new ConsolePromptRequest(ConsolePromptKind.Fields, null, null, [new ConsolePromptField("name", "name")]);
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(request, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);
        await noticed.Task.WaitAsync(TestTimeouts.Hang);

        Assert.True(broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["name"] = "ada" }), ClientKinds.Desktop));

        var answer = await asking.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("ada", answer.Values["name"]);
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains("answered"));
        Assert.Equal("name: ada", Assert.Single(sink.Transcript));
        Assert.False(withdrawn.Task.IsCompleted);

        release.Set();
        Assert.Equal(open.PromptId, await withdrawn.Task.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task APromptAnsweredAtOnce_IsNeverNoticed()
    {
        var time = new FakeTimeProvider();
        var broker = new ConsolePromptBroker(time);
        var noticed = 0;
        broker.Waiting = (_, _) => Interlocked.Increment(ref noticed);
        broker.Closed = (_, _, _) => Interlocked.Increment(ref noticed);
        var sink = new Sink();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);
        broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = "x" }));
        await asking.WaitAsync(TestTimeouts.Hang);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, noticed);
    }

    [Fact]
    public void Validate_RefusesAnswersThatDoNotFitTheQuestion()
    {
        Assert.Null(ConsolePromptBroker.Validate(SecureToken, new Dictionary<string, string> { ["token"] = "x" }, null));
        Assert.NotNull(ConsolePromptBroker.Validate(SecureToken, new Dictionary<string, string> { ["other"] = "x" }, null));
        Assert.NotNull(ConsolePromptBroker.Validate(SecureToken,
            new Dictionary<string, string> { ["token"] = new string('x', ConsolePromptBroker.MaxValueChars + 1) }, null));

        var choice = new ConsolePromptRequest(ConsolePromptKind.Choice, null, "Sure?", [],
            [new ConsolePromptChoice("&Yes"), new ConsolePromptChoice("&No")], [0]);
        Assert.Null(ConsolePromptBroker.Validate(choice, null, [1]));
        Assert.NotNull(ConsolePromptBroker.Validate(choice, null, [2]));
        Assert.NotNull(ConsolePromptBroker.Validate(choice, null, [0, 1]));
        Assert.NotNull(ConsolePromptBroker.Validate(choice, null, []));
        Assert.Null(ConsolePromptBroker.Validate(choice with { MultipleChoice = true }, null, [0, 1]));
    }

    [Fact]
    public void Display_NeverShowsAMaskedValue_AndNamesTheChoice()
    {
        var cred = new ConsolePromptRequest(ConsolePromptKind.Credential, "Sign in", "Enter your credentials.",
            [new ConsolePromptField("user", "User"), new ConsolePromptField("password", "Password", Secure: true)]);
        var shown = ConsolePromptBroker.Display(cred,
            new ConsolePromptAnswer(new Dictionary<string, string> { ["user"] = "alice", ["password"] = Secret }),
            ConsolePromptBroker.Outcome.Answered);
        Assert.Contains("User: alice", shown);
        Assert.Contains("Password: [hidden input]", shown);
        Assert.DoesNotContain(Secret, shown);

        var choice = new ConsolePromptRequest(ConsolePromptKind.Choice, "Confirm", "Sure?", [],
            [new ConsolePromptChoice("&Yes"), new ConsolePromptChoice("&No")]);
        Assert.EndsWith("> No", ConsolePromptBroker.Display(choice, ConsolePromptAnswer.ForChoices(1), ConsolePromptBroker.Outcome.Answered));
    }

    [Fact]
    public async Task Wire_NeverCarriesAMaskedFieldsDefault()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        var request = new ConsolePromptRequest(ConsolePromptKind.Fields, null, null,
            [new ConsolePromptField("pw", "pw", Secure: true, DefaultValue: Secret)]);
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(request, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);
        Assert.DoesNotContain(Secret, await sink.Opened.Task);
        broker.TryAnswer(open.PromptId, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task TheFirstAnswerWins_AndTheEndingSaysWhichClientGaveIt()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        var closed = new ConcurrentQueue<(string Id, ConsolePromptBroker.Outcome Outcome, string? On)>();
        broker.Closed = (id, outcome, on) => closed.Enqueue((id, outcome, on));
        broker.NoticeAfter = TimeSpan.Zero;
        var noticed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Waiting = (_, _) => noticed.TrySetResult();
        var request = new ConsolePromptRequest(ConsolePromptKind.Fields, null, null, [new ConsolePromptField("name", "name")]);
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(request, CancellationToken.None);
        var open = await OpenedPrompt(broker, sink);
        // The notice is up (its timer runs on the pool): only a noticed prompt is withdrawn through Closed.
        await noticed.Task.WaitAsync(TestTimeouts.Hang);

        // Two clients answer at once: exactly one is taken.
        var answers = await Task.WhenAll(
            Task.Run(() => broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["name"] = "phone" }), ClientKinds.Web)),
            Task.Run(() => broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["name"] = "desk" }), ClientKinds.Desktop)));
        Assert.Single(answers, a => a);
        var answer = await asking.WaitAsync(TestTimeouts.Hang);
        var on = answer.Values["name"] == "phone" ? ClientKinds.Web : ClientKinds.Desktop;

        var ended = broker.Ended(open.PromptId);
        Assert.NotNull(ended);
        Assert.Equal(ConsolePromptBroker.Outcome.Answered, ended!.Outcome);
        Assert.Equal(on, ended.On);
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains($"\"on\":\"{on}\""));
        await AssertEventually(() => closed.Any(c => c.Id == open.PromptId && c.On == on));
        Assert.False(broker.TryAnswer(open.PromptId, null, ClientKinds.Desktop));
    }

    /// <summary>A clock that runs a step when it is next read: a prompt reads it as it records how it ended.</summary>
    private sealed class StepClock : FakeTimeProvider
    {
        private Action? _step;
        public Action? Step { set => _step = value; }
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _step, null)?.Invoke();
            return base.GetUtcNow();
        }
    }

    /// <summary>
    /// An answer that comes just after the prompt's time ran out, or its command was stopped, while the ending is being
    /// recorded: it was accepted and then thrown away, so its sender heard "answered" of a prompt recorded otherwise.
    /// </summary>
    [Theory]
    [InlineData(true, "timed-out")]
    [InlineData(false, "stopped")]
    public async Task AnAnswerThatComesWhileTheEndingIsRecorded_IsRefused(bool timesOut, string outcome)
    {
        var time = new StepClock();
        var broker = new ConsolePromptBroker(time) { AnswerBudget = TimeSpan.FromMinutes(10) };
        var sink = new Sink();
        using var cts = new CancellationTokenSource();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, cts.Token);
        var open = await OpenedPrompt(broker, sink);
        bool? accepted = null;
        var late = new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = Secret });
        time.Step = () => accepted = broker.TryAnswer(open.PromptId, late, ClientKinds.Web);

        if (timesOut) time.Advance(TimeSpan.FromMinutes(10));
        else await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TestTimeouts.Hang));

        Assert.False(accepted);
        Assert.Equal(outcome, ConsolePromptBroker.OutcomeWord(broker.Ended(open.PromptId)!.Outcome));
        Assert.Contains(sink.Notifications, n => n.Contains("sm.promptClosed") && n.Contains(outcome));
    }

    /// <summary>The other order: an answer that was accepted is the ending, whatever stops the prompt right behind it.</summary>
    [Fact]
    public async Task AnAcceptedAnswer_IsTheEnding_EvenWhenAStopComesRightBehindIt()
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        using var cts = new CancellationTokenSource();
        var asking = broker.For("sm-1", "ex-1", sink.Reporter).AskAsync(SecureToken, cts.Token);
        var open = await OpenedPrompt(broker, sink);

        Assert.True(broker.TryAnswer(open.PromptId, new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = Secret })));
        cts.Cancel();

        Assert.Equal(Secret, (await asking.WaitAsync(TestTimeouts.Hang)).Values["token"]);
        Assert.Equal(ConsolePromptBroker.Outcome.Answered, broker.Ended(open.PromptId)!.Outcome);
    }

    /// <summary>
    /// The one who comes second, before the ending is recorded, hears the same outcome as the record: a cancel read
    /// "already answered" there.
    /// </summary>
    [Theory]
    [InlineData(true, "cancelled")]
    [InlineData(false, "answered")]
    public async Task HowItEnded_IsKnownFromTheMomentItIsDecided(bool cancels, string outcome)
    {
        var broker = new ConsolePromptBroker();
        var sink = new Sink();
        // The prompt goes on to record its ending only once its opening has been sent.
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reporter = sink.Reporter with
        {
            Notify = n => n.Contains("sm.promptOpened") ? sending.Task : sink.Reporter.Notify(n),
        };
        var asking = broker.For("sm-1", "ex-1", reporter).AskAsync(SecureToken, CancellationToken.None);
        var open = Assert.Single(broker.OpenFor("sm-1"));
        Assert.Null(broker.Ended(open.PromptId));

        var answer = cancels ? null : new ConsolePromptAnswer(new Dictionary<string, string> { ["token"] = Secret });
        Assert.True(broker.TryAnswer(open.PromptId, answer, ClientKinds.Desktop));
        Assert.False(broker.TryAnswer(open.PromptId, null, ClientKinds.Web));

        var decided = broker.Ended(open.PromptId);
        Assert.Equal(outcome, ConsolePromptBroker.OutcomeWord(decided!.Outcome));
        Assert.Equal(ClientKinds.Desktop, decided.On);

        sending.SetResult();
        await Record.ExceptionAsync(() => asking.WaitAsync(TestTimeouts.Hang));
        var recorded = broker.Ended(open.PromptId);
        Assert.Equal((decided.Outcome, decided.On), (recorded!.Outcome, recorded.On));
    }

    [Fact]
    public void ASecretIsCarried_ByACredentialOrAnyMaskedField_AndByNothingElse()
    {
        Assert.True(ConsolePromptBroker.Sensitive(SecureToken));
        Assert.True(ConsolePromptBroker.Sensitive(new ConsolePromptRequest(ConsolePromptKind.Credential, null, null,
            [new ConsolePromptField("user", "User"), new ConsolePromptField("password", "Password", Secure: true)])));
        Assert.False(ConsolePromptBroker.Sensitive(new ConsolePromptRequest(ConsolePromptKind.Fields, null, null,
            [new ConsolePromptField("name", "name")])));
        Assert.False(ConsolePromptBroker.Sensitive(new ConsolePromptRequest(ConsolePromptKind.Choice, "Confirm", "Sure?", [],
            [new ConsolePromptChoice("&Yes", null), new ConsolePromptChoice("&No", null)], [0], false)));
    }

    [Fact]
    public void EndedPrompts_AreRememberedUpToABound()
    {
        var broker = new ConsolePromptBroker();
        Assert.Null(broker.Ended("never-opened"));
        Assert.True(ConsolePromptBroker.MaxEnded is > 0 and <= 1024);
    }

    private static async Task AssertEventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            if (DateTime.UtcNow > until) Assert.Fail("condition never held");
            await Task.Delay(10);
        }
    }
}
