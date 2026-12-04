using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// <see cref="SessionContextManager.WaitForContextAsync"/> — the registration signal the agent
/// handlers wait on instead of polling every 50ms.
/// </summary>
public class SessionContextManagerWaitTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly SessionManager _sessionManager = new();
    private readonly SessionContextManager _manager;

    public SessionContextManagerWaitTests()
    {
        _manager = new SessionContextManager(new FakeBridgeManager(), new FakeBridgeManager());
    }

    public void Dispose()
    {
        _manager.Dispose();
        _sessionManager.Dispose();
    }

    private static WslTransportConfig Wsl(string distro = "Ubuntu") => new() { Distro = distro };

    [Fact]
    public async Task AlreadyRegistered_ReturnsAtOnceWithoutEnlisting()
    {
        _manager.RegisterBridgeSession("s1", Wsl());

        var ctx = await _manager.WaitForContextAsync("s1", TimeSpan.FromSeconds(30)).WaitAsync(Bound);

        Assert.NotNull(ctx);
        Assert.Same(_manager.GetContext("s1"), ctx);
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task RegistrationAfterWaitBegins_WakesTheWaiter()
    {
        // A 30s budget that must not be spent: a waiter that ran it out answers null, which fails Assert.Same.
        var wait = _manager.WaitForContextAsync("s1", TimeSpan.FromSeconds(30));
        Assert.False(wait.IsCompleted);
        Assert.Equal(1, _manager.PendingContextWaiters);

        _manager.RegisterBridgeSession("s1", Wsl());

        var ctx = await wait.WaitAsync(Bound);
        Assert.Same(_manager.GetContext("s1"), ctx);
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task AnUnrelatedRegistration_DoesNotSatisfyTheWaiter()
    {
        var wait = _manager.WaitForContextAsync("s1", TimeSpan.FromSeconds(30));

        _manager.RegisterBridgeSession("other", Wsl("Debian"));
        await Task.Yield();
        Assert.False(wait.IsCompleted);

        _manager.RegisterBridgeSession("s1", Wsl());
        var ctx = await wait.WaitAsync(Bound);
        Assert.Same(_manager.GetContext("s1"), ctx);
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task NeverRegistered_TimesOutWithNullAndLeavesNoWaiter()
    {
        var ctx = await _manager.WaitForContextAsync("never", TimeSpan.FromMilliseconds(100)).WaitAsync(Bound);

        Assert.Null(ctx);
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task ZeroTimeout_AnswersFromTheCurrentStateOnly()
    {
        Assert.Null(await _manager.WaitForContextAsync("s1", TimeSpan.Zero));
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task Cancellation_ReturnsNullAndLeavesNoWaiter()
    {
        using var cts = new CancellationTokenSource();
        var wait = _manager.WaitForContextAsync("s1", TimeSpan.FromSeconds(30), cts.Token);
        Assert.Equal(1, _manager.PendingContextWaiters);

        cts.Cancel();

        Assert.Null(await wait.WaitAsync(Bound));
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task Dispose_ReleasesWaiters()
    {
        var wait = _manager.WaitForContextAsync("s1", TimeSpan.FromSeconds(30));

        _manager.Dispose();

        Assert.Null(await wait.WaitAsync(Bound));
        Assert.Equal(0, _manager.PendingContextWaiters);
    }

    [Fact]
    public async Task ManyConcurrentWaiters_AllResolveAndNoneLinger()
    {
        var waits = Enumerable.Range(0, 20)
            .Select(i => _manager.WaitForContextAsync($"s{i}", TimeSpan.FromSeconds(30)))
            .ToList();

        for (var i = 0; i < 20; i++)
            _manager.RegisterBridgeSession($"s{i}", Wsl($"d{i}"));

        var contexts = await Task.WhenAll(waits).WaitAsync(Bound);
        Assert.All(contexts, Assert.NotNull);
        Assert.Equal(0, _manager.PendingContextWaiters);
    }
}
