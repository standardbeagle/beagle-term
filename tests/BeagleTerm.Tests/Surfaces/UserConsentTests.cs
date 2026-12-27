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
