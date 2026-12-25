using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The rules of <see cref="SpareHostPool{TSpare}"/>, over a fake spare so no runspace is built:
/// one spare at most, built only when no connect is getting a host, handed only to a matching
/// spec, claimed by at most one connect while it builds, and never leaked.
/// </summary>
public sealed class SpareHostPoolTests : IDisposable
{
    private sealed class FakeSpare : IDisposable
    {
        private int _disposed;
        public FakeSpare(SpareHostSpec spec) => Spec = spec;
        public SpareHostSpec Spec { get; }
        public bool Disposed => Volatile.Read(ref _disposed) == 1;
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    // A private home, carried in the spec's environment (PSBASH_HOME), so the rc fingerprint is
    // this test's alone and no process environment variable is touched.
    private readonly TestTempDir _temp = TestTempDir.Create("spare-pool");
    private string _home => _temp.File("home");
    private readonly List<Action> _queued = [];
    private readonly List<FakeSpare> _built = [];

    public SpareHostPoolTests() => Directory.CreateDirectory(_home);

    public void Dispose()
    {
        _temp.Dispose();
    }

    private SpareHostSpec Spec(string? defaultRc = "default-rc") =>
        new(new Dictionary<string, string> { ["PSBASH_HOME"] = _home, ["PATH"] = "/usr/bin" }, defaultRc);

    private SpareHostPool<FakeSpare> ManualPool(Func<SpareHostSpec, FakeSpare>? build = null) =>
        new(build ?? (spec => { var s = new FakeSpare(spec); lock (_built) _built.Add(s); return s; }),
            startBuild: action => _queued.Add(action));

    private void RunQueued()
    {
        var actions = _queued.ToList();
        _queued.Clear();
        foreach (var action in actions) action();
    }

    private static void Connect(SpareHostPool<FakeSpare> pool, SpareHostSpec spec) =>
        pool.BeginDemand().End(spec);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition(), "condition never reached");
    }

    [Fact]
    public void AnUnclaimedSpare_IsDisposedAfterItsIdleLifetime_AndNotRebuiltUntilTheNextConnect()
    {
        var time = new FakeTimeProvider();
        var expired = 0;
        using var pool = new SpareHostPool<FakeSpare>(
            spec => { var s = new FakeSpare(spec); lock (_built) _built.Add(s); return s; },
            startBuild: action => _queued.Add(action),
            idleLifetime: TimeSpan.FromMinutes(10), time: time, onExpired: () => Interlocked.Increment(ref expired));
        Connect(pool, Spec());
        RunQueued();
        Assert.Equal((true, false), pool.Snapshot());

        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal((true, false), pool.Snapshot());
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal((false, false), pool.Snapshot());
        Assert.Equal(1, Volatile.Read(ref expired));
        Assert.Empty(_queued); // nothing builds again on its own

        // The next connect builds its own, and the spare after it comes back.
        Connect(pool, Spec());
        RunQueued();
        Assert.Equal((true, false), pool.Snapshot());
        Assert.Equal(2, _built.Count);
    }

    [Fact]
    public async Task ASpareTakenBeforeItsLifetime_IsNotDisposedByTheClock()
    {
        var time = new FakeTimeProvider();
        using var pool = new SpareHostPool<FakeSpare>(
            spec => { var s = new FakeSpare(spec); lock (_built) _built.Add(s); return s; },
            startBuild: action => _queued.Add(action),
            idleLifetime: TimeSpan.FromMinutes(10), time: time);
        Connect(pool, Spec());
        RunQueued();
        var taken = await pool.TryTakeAsync(Spec(), TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(taken);
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.False(taken!.Disposed);
    }

    [Theory]
    [InlineData(null, 10.0)]
    [InlineData("", 10.0)]
    [InlineData("3", 3.0)]
    [InlineData("0.5", 0.5)]
    [InlineData("junk", 10.0)]
    public void TheIdleLifetimeIsMinutes_TenByDefault(string? value, double minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), SpareHostPool.IdleLifetime(value));

    [Fact]
    public void NeverKeepsTheSpareForGood() => Assert.Null(SpareHostPool.IdleLifetime("never"));

    [Fact]
    public async Task Take_ReturnsTheReadySpare_AndTheNextConnectRefillsIt()
    {
        using var pool = ManualPool();
        Connect(pool, Spec());
        Assert.Single(_queued);
        RunQueued();
        Assert.True(pool.Snapshot().Ready);

        var demand = pool.BeginDemand();
        var taken = await pool.TryTakeAsync(Spec(), TestTimeouts.Hang, CancellationToken.None);
        Assert.Same(_built[0], taken);
        Assert.False(pool.Snapshot().Ready);
        Assert.Empty(_queued); // not while this connect is still getting its host

        demand.End(Spec());
        Assert.Single(_queued);
        RunQueued();
        Assert.Equal(2, _built.Count);
        Assert.True(pool.Snapshot().Ready);
    }

    [Fact]
    public void NoSpareIsBuilt_WhileAnyConnectIsStillGettingAHost()
    {
        using var pool = ManualPool();
        var first = pool.BeginDemand();
        var second = pool.BeginDemand();

        first.End(Spec());
        Assert.Empty(_queued);
        second.End(Spec());
        Assert.Single(_queued);

        // Ending twice is ending once.
        second.End(Spec());
        Assert.Single(_queued);
    }

    [Fact]
    public void AConnectThatFailed_RecordsNoSpec_SoNothingIsBuilt()
    {
        using var pool = ManualPool();
        pool.BeginDemand().End(null);
        Assert.Empty(_queued);
    }

    [Fact]
    public async Task ADifferentDefaultRc_BuildsFresh_AndTheStaleSpareIsDisposed()
    {
        using var pool = ManualPool();
        Connect(pool, Spec("rc-a"));
        RunQueued();

        var taken = await pool.TryTakeAsync(Spec("rc-b"), TestTimeouts.Hang, CancellationToken.None);

        Assert.Null(taken);
        await WaitUntil(() => _built[0].Disposed);
        Assert.False(pool.Snapshot().Ready);
    }

    [Fact]
    public async Task ADifferentEnvironment_BuildsFresh()
    {
        using var pool = ManualPool();
        Connect(pool, Spec());
        RunQueued();

        var other = new SpareHostSpec(new Dictionary<string, string> { ["PSBASH_HOME"] = _home, ["PATH"] = "/opt/bin" }, "default-rc");
        Assert.Null(await pool.TryTakeAsync(other, TimeSpan.FromSeconds(5), CancellationToken.None));
        await WaitUntil(() => _built[0].Disposed);
    }

    [Fact]
    public async Task AnEditedPsBashRc_DiscardsTheSpare()
    {
        using var pool = ManualPool();
        Connect(pool, Spec());
        RunQueued();

        // The spare sourced "no rc"; a tab opened now must get the user's new aliases.
        File.WriteAllText(Path.Combine(_home, ".psbashrc"), "alias ll='ls -l'\n");

        Assert.Null(await pool.TryTakeAsync(Spec(), TimeSpan.FromSeconds(5), CancellationToken.None));
        await WaitUntil(() => _built[0].Disposed);
    }

    [Fact]
    public async Task AnUnchangedPsBashRc_StillMatches()
    {
        File.WriteAllText(Path.Combine(_home, ".psbashrc"), "alias ll='ls -l'\n");
        using var pool = ManualPool();
        Connect(pool, Spec());
        RunQueued();

        Assert.Same(_built[0], await pool.TryTakeAsync(Spec(), TestTimeouts.Hang, CancellationToken.None));
    }

    [Fact]
    public void Dispose_ReleasesTheReadySpare()
    {
        var pool = ManualPool();
        Connect(pool, Spec());
        RunQueued();

        pool.Dispose();

        Assert.True(_built[0].Disposed);
    }

    [Fact]
    public async Task ASpareThatFinishesAfterDispose_IsDisposedByItsBuilder()
    {
        using var release = new ManualResetEventSlim();
        FakeSpare? built = null;
        var pool = new SpareHostPool<FakeSpare>(spec =>
        {
            release.Wait(TestTimeouts.Hang * 2);
            return built = new FakeSpare(spec);
        }, startBuild: action => Task.Run(action));
        Connect(pool, Spec());
        await WaitUntil(() => pool.Snapshot().Building);

        pool.Dispose();
        release.Set();

        await WaitUntil(() => built?.Disposed == true);
        Assert.Null(await pool.TryTakeAsync(Spec(), TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public async Task ASpareStillBuilding_IsClaimedByOneConnect_AndAnotherBuildsFresh()
    {
        using var release = new ManualResetEventSlim();
        using var pool = new SpareHostPool<FakeSpare>(spec =>
        {
            release.Wait(TestTimeouts.Hang * 2);
            return new FakeSpare(spec);
        }, startBuild: action => Task.Run(action));
        Connect(pool, Spec());
        await WaitUntil(() => pool.Snapshot().Building);

        var first = pool.TryTakeAsync(Spec(), TestTimeouts.Hang, CancellationToken.None);
        var second = await pool.TryTakeAsync(Spec(), TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Null(second);
        Assert.False(first.IsCompleted);

        release.Set();
        var claimed = await first.WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(claimed);
        Assert.False(claimed.Disposed);
        Assert.False(pool.Snapshot().Ready); // handed over, not parked
    }

    [Fact]
    public async Task ASpareStillBuilding_ForAnotherSpec_IsNotClaimed()
    {
        using var release = new ManualResetEventSlim();
        using var pool = new SpareHostPool<FakeSpare>(spec =>
        {
            release.Wait(TestTimeouts.Hang * 2);
            return new FakeSpare(spec);
        }, startBuild: action => Task.Run(action));
        Connect(pool, Spec("rc-a"));
        await WaitUntil(() => pool.Snapshot().Building);

        Assert.Null(await pool.TryTakeAsync(Spec("rc-b"), TimeSpan.FromSeconds(10), CancellationToken.None));
        release.Set();
    }

    [Fact]
    public async Task AClaimThatTimesOut_BuildsFresh_AndTheSpareIsKeptWhenItLands()
    {
        using var release = new ManualResetEventSlim();
        using var pool = new SpareHostPool<FakeSpare>(spec =>
        {
            release.Wait(TestTimeouts.Hang * 2);
            return new FakeSpare(spec);
        }, startBuild: action => Task.Run(action));
        Connect(pool, Spec());
        await WaitUntil(() => pool.Snapshot().Building);

        Assert.Null(await pool.TryTakeAsync(Spec(), TimeSpan.FromMilliseconds(50), CancellationToken.None));

        release.Set();
        await WaitUntil(() => pool.Snapshot().Ready);
    }

    [Fact]
    public async Task AFailedBuild_GivesTheClaimerNothing_AndIsNotRetriedUntilTheNextConnect()
    {
        var attempts = 0;
        using var pool = ManualPool(_ => { attempts++; throw new InvalidOperationException("boom"); });
        Connect(pool, Spec());
        Assert.Single(_queued);
        RunQueued();

        Assert.Equal(1, attempts);
        Assert.Empty(_queued);
        Assert.Equal((false, false), pool.Snapshot());
        Assert.Null(await pool.TryTakeAsync(Spec(), TimeSpan.FromSeconds(1), CancellationToken.None));

        Connect(pool, Spec());
        Assert.Single(_queued);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("on", true)]
    [InlineData("1", true)]
    [InlineData("off", false)]
    [InlineData("OFF", false)]
    [InlineData(" off ", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("no", false)]
    public void TheSwitch_TurnsItOff(string? value, bool enabled) =>
        Assert.Equal(enabled, SpareHostPool.IsEnabled(value));

    [Fact]
    public void AnExpiry_WhoseNoticeThrows_DoesNotEscapeTheTimer()
    {
        var time = new FakeTimeProvider();
        using var pool = new SpareHostPool<FakeSpare>(
            spec => { var s = new FakeSpare(spec); lock (_built) _built.Add(s); return s; },
            startBuild: action => _queued.Add(action), idleLifetime: TimeSpan.FromMinutes(10), time: time,
            onExpired: () => throw new InvalidOperationException("trim failed"));
        Connect(pool, Spec());
        RunQueued();

        time.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal((false, false), pool.Snapshot());
    }
}
