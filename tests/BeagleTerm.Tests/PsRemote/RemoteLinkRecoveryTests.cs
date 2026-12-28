using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>When a dropped remoting link is tried again, and when it no longer is (model psremote-recovery).</summary>
public sealed class RemoteLinkRecoveryTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly List<RemoteLinkReport> _said = [];
    private volatile bool _down;
    private int _tries;
    private Func<RemoteLinkAnswer> _host = () => new(RemoteLinkResult.Retry, "no answer");
    private readonly RemoteLinkRecovery _recovery;

    public RemoteLinkRecoveryTests() => _recovery = new RemoteLinkRecovery("srv01", _ =>
    {
        Interlocked.Increment(ref _tries);
        return Task.FromResult(_host());
    }, () => _down, said => { lock (_said) _said.Add(said); }, _clock);

    private RemoteLinkReport Last { get { lock (_said) return _said[^1]; } }

    private RemoteLinkAnswer ComesBack()
    {
        _down = false;
        return new(RemoteLinkResult.Up);
    }

    private void Drop(TimeSpan kept)
    {
        _down = true;
        _recovery.Dropped(kept);
    }

    private async Task UntilAsync(params RemoteLinkPhase[] phases)
    {
        using var bound = TestTimeouts.HangToken();
        while (!phases.Contains(_recovery.Phase))
        {
            Assert.False(bound.IsCancellationRequested, $"never {string.Join("/", phases)}, but {_recovery.Phase}");
            await Task.Delay(1);
        }
    }

    /// <summary>Lets <paramref name="time"/> go by in steps, each once the tries before it have ended.</summary>
    private async Task PassAsync(TimeSpan time)
    {
        for (var end = _clock.GetUtcNow() + time; _clock.GetUtcNow() < end;)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(1);
            await UntilAsync(RemoteLinkPhase.Waiting, RemoteLinkPhase.Ended, RemoteLinkPhase.Idle);
        }
    }

    /// <summary>Lets time go by until it is <paramref name="phase"/>.</summary>
    private async Task PassUntilAsync(RemoteLinkPhase phase)
    {
        using var bound = TestTimeouts.HangToken();
        while (_recovery.Phase != phase)
        {
            Assert.False(bound.IsCancellationRequested, $"never {phase}, but {_recovery.Phase}");
            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(1);
        }
    }

    /// <summary>The host keeps the session for a day. Thirty tries were over after 13 minutes, and nothing followed them.</summary>
    [Fact]
    public async Task AHostThatIsAwayForHours_IsPickedUpWhenItIsBack()
    {
        Drop(TimeSpan.FromHours(24));
        await PassAsync(TimeSpan.FromHours(6));
        Assert.True(_tries > RemoteLinkRecovery.FastAttempts, $"only {_tries} tries in six hours");
        Assert.Equal("reconnecting", Last.State);

        _host = ComesBack;
        await PassUntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);
    }

    [Fact]
    public async Task WhenTheHostHasDroppedTheSession_ItGivesUp_AndTriesAgainWhenAsked()
    {
        var dropped = _clock.GetUtcNow();
        Drop(TimeSpan.FromHours(2));
        await PassUntilAsync(RemoteLinkPhase.Ended);
        Assert.True(_clock.GetUtcNow() - dropped >= TimeSpan.FromHours(2), "gave up while the host kept the session");
        Assert.Equal(new RemoteLinkReport("failed", "Gave up reconnecting to srv01"), Last);

        _host = ComesBack;
        Assert.Equal("reconnecting", _recovery.TryNow().State);
        await UntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);
    }

    /// <summary>No session is kept over SSH, so there is nothing to go on for: the quick tries, and an end.</summary>
    [Fact]
    public async Task AHostThatKeepsNothing_GetsTheQuickTriesOnly()
    {
        Drop(TimeSpan.Zero);
        await PassUntilAsync(RemoteLinkPhase.Ended);
        Assert.Equal(RemoteLinkRecovery.FastAttempts, _tries);
    }

    /// <summary>The user is back and connects: no waiting for the next slow try. The clock stands still here.</summary>
    [Fact]
    public async Task AskedWhileItWaits_ItTriesAtOnce()
    {
        Drop(TimeSpan.FromHours(24));
        await PassAsync(TimeSpan.FromHours(1));
        _host = ComesBack;

        Assert.Equal("reconnecting", _recovery.TryNow().State);

        await UntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);
    }

    /// <summary>Every further try with a refused password counts towards locking the account out, whoever asks for it.</summary>
    [Fact]
    public async Task ARefusedCredential_IsNeverSentAgain()
    {
        _host = () => new(RemoteLinkResult.Refused, "refused");
        Drop(TimeSpan.FromHours(24));
        await UntilAsync(RemoteLinkPhase.Refused);
        Assert.Equal(new RemoteLinkReport("failed", "refused"), Last);

        for (var press = 0; press < 3; press++)
            Assert.Equal(new RemoteLinkReport("failed", "refused", Again: true), _recovery.TryNow());
        _recovery.Dropped(TimeSpan.FromHours(24));
        _clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(RemoteLinkPhase.Refused, _recovery.Phase);
        Assert.Equal(1, _tries);
    }

    /// <summary>The link is back and drops again before the try that brought it back has ended: that drop is not lost.</summary>
    [Fact]
    public async Task ADropWhileATryEnds_IsRecoveredToo()
    {
        var dropsAgain = true;
        _host = () =>
        {
            var up = ComesBack();
            if (dropsAgain) Drop(TimeSpan.FromHours(24));
            dropsAgain = false;
            return up;
        };
        Drop(TimeSpan.FromHours(24));
        await UntilAsync(RemoteLinkPhase.Waiting);
        Assert.True(_down);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(RemoteLinkPhase.Idle);

        Assert.False(_down);
        Assert.Equal(2, _tries);
        Assert.Equal("connected", Last.State);
    }

    [Fact]
    public async Task ALinkThatIsUp_IsLeftAlone_AndSaidToBeUp()
    {
        Assert.Equal("connected", _recovery.TryNow().State);
        await Task.Yield();
        Assert.Equal(RemoteLinkPhase.Idle, _recovery.Phase);
        Assert.Equal(0, _tries);
    }

    /// <summary>The user pressed Cancel. It used to go on, for as long as the host keeps the session.</summary>
    [Fact]
    public async Task StoppedWhileItWaits_NothingIsTried_UntilSomebodyAsks()
    {
        Drop(TimeSpan.FromHours(24));
        await UntilAsync(RemoteLinkPhase.Waiting);
        var tries = _tries;

        Assert.Equal("failed", _recovery.Stop().State);
        _recovery.Dropped(TimeSpan.FromHours(24)); // the same link, first Disconnected and then Broken
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(1);
        }

        Assert.Equal(RemoteLinkPhase.Stopped, _recovery.Phase);
        Assert.Equal(tries, _tries);
        Assert.Equal("failed", Last.State);

        _host = ComesBack;
        Assert.Equal("reconnecting", _recovery.TryNow().State);
        await UntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);
    }

    /// <summary>A connect cannot be taken back. What it brings is told, and what it does not is not tried again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppedDuringATry_ThatTryIsTheLast(bool comesBack)
    {
        using var asked = new SemaphoreSlim(0);
        using var answer = new SemaphoreSlim(0);
        _host = () =>
        {
            asked.Release();
            Assert.True(answer.Wait(TestTimeouts.Hang));
            return comesBack ? ComesBack() : new(RemoteLinkResult.Retry, "no answer");
        };
        Drop(TimeSpan.FromHours(24));
        Assert.True(await asked.WaitAsync(TestTimeouts.Hang));

        Assert.Equal("failed", _recovery.Stop().State);
        answer.Release();

        if (comesBack)
        {
            await UntilAsync(RemoteLinkPhase.Idle);
            Assert.Equal("connected", Last.State);
            return;
        }
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(1);
        }
        Assert.Equal(1, _tries);
        Assert.Equal(RemoteLinkPhase.Stopped, _recovery.Phase);
        Assert.Equal("failed", Last.State);
    }

    /// <summary>The connect worked and what follows it did not. The link is up, so the window hears it and the next drop counts.</summary>
    [Fact]
    public async Task StoppedDuringATry_ThatFailsWithTheLinkUp_IsConnected()
    {
        using var asked = new SemaphoreSlim(0);
        using var answer = new SemaphoreSlim(0);
        _host = () =>
        {
            asked.Release();
            Assert.True(answer.Wait(TestTimeouts.Hang));
            _down = false;
            return new(RemoteLinkResult.Retry, "the command could not be taken up");
        };
        Drop(TimeSpan.FromHours(24));
        Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
        _recovery.Stop();
        answer.Release();

        await UntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);

        _host = () => new(RemoteLinkResult.Retry, "no answer");
        Drop(TimeSpan.FromHours(24));
        await UntilAsync(RemoteLinkPhase.Waiting);
    }

    /// <summary>The user cancelled, and then a stop of the session let go of the try and was given up itself. The connect goes on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATryLetGoOf_ThatBringsTheLinkBack_IsConnected(bool tryEndsWithIt)
    {
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource<RemoteLinkAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var said = new List<string>();
        var recovery = new RemoteLinkRecovery("srv01", ct =>
        {
            asked.TrySetResult();
            return tryEndsWithIt ? answer.Task : answer.Task.WaitAsync(ct);
        }, () => _down, link => { lock (said) said.Add(link.State); }, _clock);
        _down = true;
        recovery.Dropped(TimeSpan.FromHours(24));
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        recovery.Stop();
        recovery.Cancel();
        recovery.CameUp(); // still down: no news
        Assert.Equal(RemoteLinkPhase.Stopped, recovery.Phase);

        _down = false;
        if (tryEndsWithIt) answer.SetResult(new(RemoteLinkResult.Up));
        else recovery.CameUp(); // the runspace says it; the try no longer listens

        using var bound = TestTimeouts.HangToken();
        while (recovery.Phase != RemoteLinkPhase.Idle) await Task.Delay(1, bound.Token);
        lock (said) Assert.Equal(["reconnecting", "failed", "connected"], said);

        _down = true;
        recovery.Dropped(TimeSpan.FromHours(24));
        lock (said) Assert.Equal("reconnecting", said[3]);
        recovery.Cancel();
    }

    /// <summary>Reconnect pressed while the last try is still out: that one counts, and others follow it again.</summary>
    [Fact]
    public async Task AskedAgainDuringTheLastTry_ItGoesOn()
    {
        using var asked = new SemaphoreSlim(0);
        using var answer = new SemaphoreSlim(0);
        _host = () =>
        {
            asked.Release();
            Assert.True(answer.Wait(TestTimeouts.Hang));
            return new(RemoteLinkResult.Retry, "no answer");
        };
        Drop(TimeSpan.FromHours(24));
        Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
        _recovery.Stop();

        Assert.Equal("reconnecting", _recovery.TryNow().State);
        Assert.Equal(1, _tries);
        answer.Release();

        await UntilAsync(RemoteLinkPhase.Waiting);
        _host = ComesBack;
        await PassUntilAsync(RemoteLinkPhase.Idle);
        Assert.Equal("connected", Last.State);
    }

    [Fact]
    public async Task ASessionBeingEnded_IsNotTriedAgain()
    {
        Drop(TimeSpan.FromHours(24));
        await UntilAsync(RemoteLinkPhase.Waiting);
        _recovery.Cancel();
        var tries = _tries;

        _clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(RemoteLinkPhase.Idle, _recovery.Phase);
        Assert.Equal(tries, _tries);
    }
}
