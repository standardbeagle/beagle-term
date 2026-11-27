using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Every terminal on a host re-attaches from the same BridgeReconnected. The gate spreads that
/// burst out per host, and never makes one host wait on another.
/// </summary>
public class HostReattachGateTests
{
    // The gate is process-wide: each test uses its own key so they never share a semaphore.
    private static string Key() => $"me@host-{Guid.NewGuid():N}:22";

    [Fact]
    public async Task Admits_PerHost_AtATime_AndTheNextWhenOneFinishes()
    {
        var key = Key();
        var held = new List<IDisposable>();
        for (var i = 0; i < HostReattachGate.PerHost; i++)
            held.Add(await HostReattachGate.EnterAsync(key).WaitAsync(TimeSpan.FromSeconds(5)));

        var waiting = HostReattachGate.EnterAsync(key);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        held[0].Dispose();
        using var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var t in held.Skip(1)) t.Dispose();
    }

    [Fact]
    public async Task GivingATurnBackTwice_ReleasesOnce()
    {
        var key = Key();
        var turn = await HostReattachGate.EnterAsync(key).WaitAsync(TimeSpan.FromSeconds(5));
        turn.Dispose();
        turn.Dispose();

        // Were the second Dispose a release, the semaphore would exceed its maximum and throw;
        // and PerHost turns are still exactly what is on offer.
        var held = new List<IDisposable>();
        for (var i = 0; i < HostReattachGate.PerHost; i++)
            held.Add(await HostReattachGate.EnterAsync(key).WaitAsync(TimeSpan.FromSeconds(5)));
        var extra = HostReattachGate.EnterAsync(key);
        await Task.Delay(50);
        Assert.False(extra.IsCompleted);
        foreach (var t in held) t.Dispose();
        (await extra.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task AFullHost_DoesNotHoldBackAnother()
    {
        var busy = Key();
        var held = new List<IDisposable>();
        for (var i = 0; i < HostReattachGate.PerHost; i++)
            held.Add(await HostReattachGate.EnterAsync(busy).WaitAsync(TimeSpan.FromSeconds(5)));

        using (await HostReattachGate.EnterAsync(Key()).WaitAsync(TimeSpan.FromSeconds(5))) { }
        using (await HostReattachGate.EnterAsync(null).WaitAsync(TimeSpan.FromSeconds(5))) { }
        foreach (var t in held) t.Dispose();
    }
}
