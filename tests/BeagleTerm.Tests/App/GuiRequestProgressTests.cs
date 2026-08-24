using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI→frontend half of "a request that is slow must never be reported as a request that is
/// dead". The daemon→GUI half already had this (<c>SessionServer.RequestProgress</c>); without the
/// twin, the frontend would fail a request underneath a bridge that was waiting patiently.
/// </summary>
[Collection("TimingSensitive")]
public sealed class GuiRequestProgressTests
{
    /// <summary>
    /// Fire-and-forget messages — every keystroke on the PTY input path — must cost nothing here.
    /// Nobody is awaiting a reply, so there is no deadline to reassure.
    /// </summary>
    [Fact]
    public void Begin_ReturnsNull_ForAnUncorrelatedMessage()
        => Assert.Null(GuiRequestProgress.Begin((_, _) => { }, correlationId: null, type: "pty:input"));

    /// <summary>
    /// The first tick is deliberately delayed a full second so the overwhelming majority of
    /// requests finish without emitting one at all.
    /// </summary>
    [Fact]
    public async Task ShortRequest_EmitsNoHeartbeat()
    {
        var sent = new ConcurrentQueue<(string Type, object Payload)>();
        await using (GuiRequestProgress.Begin((type, payload) => sent.Enqueue((type, payload)), "c-1", "demo:thing"))
        {
            await Task.Delay(50);
        }

        Assert.Empty(sent);
    }

    [Fact]
    public async Task LongRequest_HeartbeatsUnderBothIdSpellings()
    {
        var sent = new ConcurrentQueue<(string Type, object Payload)>();
        await using (GuiRequestProgress.Begin((type, payload) => sent.Enqueue((type, payload)), "c-1", "sm:connect"))
        {
            await Task.Delay(1_600);
        }

        Assert.NotEmpty(sent);
        var (type, payload) = sent.First();
        Assert.Equal("rpc:progress", type);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        // Both spellings ride along so a call site still keyed on requestId matches the same tick.
        Assert.Equal("c-1", json.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal("c-1", json.RootElement.GetProperty("requestId").GetString());
        Assert.Equal("sm:connect", json.RootElement.GetProperty("type").GetString());
        Assert.True(json.RootElement.GetProperty("elapsedMs").GetInt64() >= 0);
    }

    /// <summary>
    /// Disposal is what the dispatcher does when the handler returns, so it has to stop the ticker
    /// promptly — a heartbeat that outlives its request would keep a dead request's deadline alive.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsTheTicker()
    {
        var sent = new ConcurrentQueue<(string Type, object Payload)>();
        var progress = GuiRequestProgress.Begin((type, payload) => sent.Enqueue((type, payload)), "c-1", "demo:thing");
        await Task.Delay(1_400);
        await progress!.DisposeAsync();

        var countAtDispose = sent.Count;
        await Task.Delay(1_000);
        Assert.Equal(countAtDispose, sent.Count);
    }

    /// <summary>
    /// A heartbeat must never be able to fail the request it is only reporting on.
    /// </summary>
    [Fact]
    public async Task ThrowingSend_DoesNotEscape()
    {
        await using var progress = GuiRequestProgress.Begin(
            (_, _) => throw new InvalidOperationException("transport is gone"), "c-1", "demo:thing");
        await Task.Delay(1_400);
    }
}
