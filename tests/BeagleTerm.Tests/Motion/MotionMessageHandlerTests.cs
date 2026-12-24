using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Motion;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Motion;

/// <summary>
/// <c>motion:input</c> → <c>motion:tier</c> (<see cref="MotionMessageHandler"/>): the page's facts in, the host's tier out —
/// in answer to every input, and on a sample only when it moved.
/// </summary>
public sealed class MotionMessageHandlerTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
    private MotionFacts _facts = new(OnBattery: false, CpuPercent: 5);
    private readonly MotionMessageHandler _handler;

    public MotionMessageHandlerTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new MotionMessageHandler(sender, _ => _facts, _time);
    }

    public void Dispose() => _handler.Dispose();

    private static JsonElement Input(string preference, bool reduced) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { preference, reducedMotion = reduced })).RootElement;

    [Fact]
    public async Task EveryInput_IsAnswered_WithTheTierAndWhy()
    {
        await _handler.HandleInputAsync(Input("auto", false));
        Assert.Equal("full", _transport.Tiers().Last().Tier);
        await _handler.HandleInputAsync(Input("never", false));
        var last = _transport.Tiers().Last();
        Assert.Equal("static", last.Tier);
        Assert.Equal(["never animate"], last.Reasons);
        await _handler.HandleInputAsync(Input("auto", true));
        Assert.Equal("static", _transport.Tiers().Last().Tier);
        Assert.Equal(["reduced motion"], _transport.Tiers().Last().Reasons);
    }

    [Fact]
    public async Task ASample_SendsOnlyWhenTheTierMoved()
    {
        await _handler.HandleInputAsync(Input("auto", false));
        var sent = _transport.Tiers().Count;
        _time.Advance(MotionMessageHandler.SampleEvery);
        _time.Advance(MotionMessageHandler.SampleEvery);
        Assert.Equal(sent, _transport.Tiers().Count);
        _facts = _facts with { PowerSaver = true };
        _time.Advance(MotionMessageHandler.SampleEvery);
        Assert.Equal(sent + 1, _transport.Tiers().Count);
        Assert.Equal("static", _transport.Tiers().Last().Tier);
    }

    [Fact]
    public void NothingIsSampled_UntilAPageHasSpoken()
    {
        var sampled = 0;
        var sender = new MessageSender(_transport, new JsonSerializerOptions());
        using var h = new MotionMessageHandler(sender, _ => { sampled++; return MotionFacts.None; }, _time);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, sampled);
    }

    [Fact]
    public async Task AnUnknownPreference_IsAuto()
    {
        await _handler.HandleInputAsync(JsonDocument.Parse("""{"preference":"sometimes"}""").RootElement);
        Assert.Equal("full", _transport.Tiers().Last().Tier);
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public List<(string Tier, string[] Reasons)> Tiers() => _messages
            .Select(raw => JsonDocument.Parse(raw).RootElement)
            .Where(m => m.GetProperty("type").GetString() == MotionMessageHandler.TierMessage)
            .Select(m => m.GetProperty("payload"))
            .Select(p => (p.GetProperty("tier").GetString()!, p.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!).ToArray()))
            .ToList();
    }

    private sealed class BrokenTransport : IMessageTransport
    {
        public int Sends;
        public bool Broken;
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { Sends++; if (Broken) throw new InvalidOperationException("window gone"); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task ASample_WhoseSendThrows_DoesNotEscapeTheTimer()
    {
        var transport = new BrokenTransport();
        using var handler = new MotionMessageHandler(new MessageSender(transport, new JsonSerializerOptions()), _ => _facts, _time);
        await handler.HandleInputAsync(Input("auto", false));
        transport.Broken = true;
        _facts = _facts with { PowerSaver = true };
        var before = transport.Sends;

        _time.Advance(MotionMessageHandler.SampleEvery);

        Assert.Equal(before + 1, transport.Sends);
    }
}
