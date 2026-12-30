using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI→frontend half of "a request that is slow must never be reported as a request that is
/// dead". The daemon→GUI half already had this (<c>SessionServer.RequestProgress</c>); without the
/// twin, the frontend would fail a request underneath a bridge that was waiting patiently.
///
/// <para>
/// Driven on a <see cref="FakeTimeProvider"/>: the ticks are scheduled on the clock the tests
/// advance, so "no tick before a second", "a tick after it" and "none after dispose" are exact
/// statements rather than real-time sleeps that had to sit in the serial TimingSensitive tail.
/// </para>
/// </summary>
public sealed class GuiRequestProgressTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly ConcurrentQueue<(string Type, object Payload)> _sent = new();

    private GuiRequestProgress Begin(string type = "demo:thing")
        => GuiRequestProgress.Begin((t, payload) => _sent.Enqueue((t, payload)), "c-1", type, _clock)!;

    /// <summary>The ticker's continuation can land on another thread; wait (bounded) for it.</summary>
    private async Task WaitForTicksAsync(int count)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (_sent.Count < count && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.True(_sent.Count >= count, $"expected {count} tick(s), saw {_sent.Count}");
    }

    /// <summary>
    /// Fire-and-forget messages — every keystroke on the PTY input path — must cost nothing here.
    /// Nobody is awaiting a reply, so there is no deadline to reassure.
    /// </summary>
    [Fact]
    public void Begin_ReturnsNull_ForAnUncorrelatedMessage()
        => Assert.Null(GuiRequestProgress.Begin((_, _) => { }, correlationId: null, type: "process:input"));

    /// <summary>
    /// The first tick is deliberately delayed a full second so the overwhelming majority of
    /// requests finish without emitting one at all.
    /// </summary>
    [Fact]
    public async Task ShortRequest_EmitsNoHeartbeat()
    {
        await using (Begin())
        {
            _clock.Advance(TimeSpan.FromMilliseconds(999));
            await Task.Delay(50); // give a (wrongly) due tick the chance to land
        }

        Assert.Empty(_sent);
    }

    [Fact]
    public async Task LongRequest_HeartbeatsUnderBothIdSpellings()
    {
        await using (Begin("sm:connect"))
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await WaitForTicksAsync(1);
            // Thereafter every two seconds.
            _clock.Advance(TimeSpan.FromSeconds(2));
            await WaitForTicksAsync(2);
        }

        var (type, payload) = _sent.First();
        Assert.Equal("rpc:progress", type);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        // Both spellings ride along so a call site still keyed on requestId matches the same tick.
        Assert.Equal("c-1", json.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal("c-1", json.RootElement.GetProperty("requestId").GetString());
        Assert.Equal("sm:connect", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(1000, json.RootElement.GetProperty("elapsedMs").GetInt64());
    }

    /// <summary>
    /// Disposal is what the dispatcher does when the handler returns, so it has to stop the ticker
    /// promptly — a heartbeat that outlives its request would keep a dead request's deadline alive.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsTheTicker()
    {
        var progress = Begin();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await WaitForTicksAsync(1);
        await progress.DisposeAsync();

        var countAtDispose = _sent.Count;
        _clock.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(countAtDispose, _sent.Count);
    }

    /// <summary>
    /// A heartbeat must never be able to fail the request it is only reporting on.
    /// </summary>
    [Fact]
    public async Task ThrowingSend_DoesNotEscape()
    {
        var attempts = 0;
        var progress = GuiRequestProgress.Begin(
            (_, _) => { Interlocked.Increment(ref attempts); throw new InvalidOperationException("transport is gone"); },
            "c-1", "demo:thing", _clock)!;
        _clock.Advance(TimeSpan.FromSeconds(1));
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (Volatile.Read(ref attempts) == 0 && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.Equal(1, Volatile.Read(ref attempts)); // the throwing send really ran

        await progress.DisposeAsync(); // and neither it nor dispose rethrows
    }
}
