using Xunit;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>One question, one answer: what the window is told is what the asker gets (models/user-consent-race.kdl).</summary>
public sealed class UserConsentTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly SurfaceStore _store = new();
    private readonly UserConsent _consent;

    public UserConsentTests() => _consent = new UserConsent(_store) { Time = _time };

    private (Task<UserConsent.Outcome> Asked, string Id) Ask(CancellationToken ct = default)
    {
        var asked = _consent.AskAsync("agent", "window", "terminal", "An agent", "end", "a shell", ct);
        return (asked, _store.List().Single(UserConsent.IsConsent).Id);
    }

    [Fact]
    public async Task AnAcceptedAllow_Counts_AlsoWhenTimeEndsAtOnce()
    {
        var (asked, id) = Ask();
        Assert.True(_consent.TryAnswer("terminal", id, allow: true));
        _time.Advance(UserConsent.DefaultTimeout);
        Assert.Equal(UserConsent.Outcome.Allowed, await asked.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task AnAllowAfterTimeEnded_IsRefused()
    {
        var (asked, id) = Ask();
        _time.Advance(UserConsent.DefaultTimeout);
        Assert.Equal(UserConsent.Outcome.NoAnswer, await asked.WaitAsync(TestTimeouts.Hang));
        Assert.False(_consent.TryAnswer("terminal", id, allow: true));
    }

    [Fact]
    public async Task TheUserHasTenMinutes()
    {
        var (unanswered, _) = Ask();
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(UserConsent.Outcome.NoAnswer, await unanswered.WaitAsync(TestTimeouts.Hang));

        var (asked, id) = Ask();
        _time.Advance(TimeSpan.FromMinutes(9.9));
        Assert.True(_consent.TryAnswer("terminal", id, allow: true));
        Assert.Equal(UserConsent.Outcome.Allowed, await asked.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task AnAskerThatDisconnects_TakesItsQuestionBack_ButNotAMessagesOrAnAnswerThatWasTaken()
    {
        var (asked, id) = Ask();
        _consent.ForgetClient("somebody-else");
        Assert.False(asked.IsCompleted);
        _consent.ForgetClient("agent");
        Assert.Equal(UserConsent.Outcome.NoAnswer, await asked.WaitAsync(TestTimeouts.Hang));
        Assert.False(_consent.TryAnswer("terminal", id, allow: true));
        Assert.Empty(_store.List());

        var message = _consent.AskAsync("agent", "window", "terminal", "An agent", "type into", "a shell", default, outlivesCaller: true);
        _consent.ForgetClient("agent");
        Assert.False(message.IsCompleted);
        Assert.True(_consent.TryAnswer("terminal", _store.List().Single(UserConsent.IsConsent).Id, allow: true));
        _consent.ForgetClient("agent");
        Assert.Equal(UserConsent.Outcome.Allowed, await message.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task OneTerminal_CannotTakeEveryPlace()
    {
        using var gone = new CancellationTokenSource();
        Task<UserConsent.Outcome> On(string terminal) => _consent.AskOnceAsync("agent", terminal, "add", "Add?", "It runs", gone.Token);
        List<Task<UserConsent.Outcome>> open = [];
        for (var i = 0; i < UserConsent.MaxPendingPerTerminal; i++) open.Add(On("loop"));
        Assert.Equal(UserConsent.Outcome.NotAsked, await On("loop"));
        open.Add(On("another"));
        Assert.All(open, t => Assert.False(t.IsCompleted));
        gone.Cancel();
        foreach (var one in open) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task TwoDaemons_DoNotGiveTheirFirstQuestionsOneId()
    {
        var (asked, id) = Ask();
        var store = new SurfaceStore();
        var other = new UserConsent(store) { Time = _time };
        var second = other.AskAsync("agent", "window", "terminal", "An agent", "end", "a shell", default);
        var otherId = store.List().Single(UserConsent.IsConsent).Id;
        Assert.NotEqual(id, otherId);
        // The phone and its web host take digits only.
        Assert.All(otherId[UserConsent.IdPrefix.Length..], c => Assert.True(char.IsAsciiDigit(c)));
        _consent.TryAnswer("terminal", id, allow: false);
        other.TryAnswer("terminal", otherId, allow: false);
        await Task.WhenAll(asked, second).WaitAsync(TestTimeouts.Hang);
    }

    [Theory]
    [InlineData("45", 45)]
    [InlineData("600", 600)]
    [InlineData("86400", 600)]
    [InlineData("0", 600)]
    [InlineData("-5", 600)]
    [InlineData("soon", 600)]
    [InlineData(null, 600)]
    public void TheEnvironmentShortensTheWait_AndNeverLengthensIt(string? value, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), UserConsent.TimeoutFrom(value));

    [Fact]
    public async Task WithNoWindow_NothingIsAsked_AndTheAskerIsNotToldToWait()
    {
        List<string> told = [];
        _consent.HasWindow = () => false;
        _consent.Waiting = (client, _) => told.Add(client);
        Assert.Equal(UserConsent.Outcome.NoWindow, await _consent.AskAsync("agent", "window", "terminal", "An agent", "end", "a shell", default));
        Assert.Empty(_store.List());
        Assert.Empty(told);

        // After a live upgrade the window that holds the terminal is on its way back: it is asked when it is there.
        var asked = _consent.AskAsync("agent", OwnershipGuard.ReturningWindow, "terminal", "An agent", "end", "a shell", default);
        Assert.Equal(["agent"], told);
        Assert.True(_consent.TryAnswer("terminal", _store.List().Single(UserConsent.IsConsent).Id, allow: true));
        Assert.Equal(UserConsent.Outcome.Allowed, await asked.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void EachRefusal_SaysWhatHappened()
    {
        UserConsent.Outcome[] refusals = [UserConsent.Outcome.Declined, UserConsent.Outcome.NoAnswer, UserConsent.Outcome.NoWindow, UserConsent.Outcome.NotAsked];
        Assert.Equal(refusals.Length, refusals.Select(UserConsent.Why).Distinct().Count());
        Assert.Equal(["user-declined", "user-no-answer", "user-no-window", "user-not-asked"], refusals.Select(UserConsent.ReasonOf));
    }

    [Fact]
    public async Task AQuestionWhoseAskerHasGone_IsRecordedAsAnsweredByNobody()
    {
        using var gone = new CancellationTokenSource();
        var (asked, id) = Ask(gone.Token);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TestTimeouts.Hang));
        Assert.False(_consent.TryAnswer("terminal", id, allow: true));
        Assert.Equal((id, UserConsent.Outcome.NoAnswer, "nobody"), _consent.Recent.Select(a => (a.Id, a.Outcome, a.By)).Single());
    }

    [Fact]
    public async Task AQuestionThatCouldNotBeShown_IsNotAnUnansweredOne()
    {
        using var gone = new CancellationTokenSource();
        List<Task<UserConsent.Outcome>> asked = [];
        UserConsent.Outcome? refused = null;
        while (refused is null)
        {
            var next = _consent.AskAsync("agent", "window", "terminal-" + asked.Count, "An agent", "end", "a shell", gone.Token);
            if (next.IsCompleted) refused = await next;
            else asked.Add(next);
        }
        Assert.Equal(UserConsent.Outcome.NotAsked, refused);
        gone.Cancel();
        foreach (var one in asked) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ALiveUpgrade_DoesNotCarryAQuestionNobodyWaitsForAnyMore()
    {
        var (asked, id) = Ask();
        var successor = new SurfaceStore();
        Assert.Equal(0, successor.ImportOwner(_store.ExportOwner("terminal")!));
        Assert.Empty(successor.List());
        Assert.True(_consent.TryAnswer("terminal", id, allow: false));
        await asked.WaitAsync(TestTimeouts.Hang);
    }
}
