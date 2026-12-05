using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.BrowserWatch;

/// <summary>
/// The GUI backend's half of <c>browser watch</c> (<see cref="BrowserTelemetryRelay"/>): a daemon's watch
/// is a lease on the bridge it came by; the page's batches go to every live lease on the panel, sanitized
/// for that lease, one send in flight each; a lease that lapses, or a daemon that says nobody watches,
/// ends it, and a page nobody watches is told to stop.
/// </summary>
public sealed class BrowserTelemetryRelayTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class Page : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
        public Action<JsonElement>? OnSend { get; set; }
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message)
        {
            var m = JsonDocument.Parse(message).RootElement.Clone();
            Sent.Enqueue(m);
            OnSend?.Invoke(m);
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public string[] Commands() => Sent.Where(m => m.GetProperty("type").GetString() == "browser:command")
            .Select(m => m.GetProperty("payload").GetProperty("cmd").GetString()!).ToArray();
    }

    private sealed class Bridge : ISessionBridge
    {
        public ConcurrentQueue<JsonElement> Telemetry { get; } = new();
        public string Reply { get; set; } = """{"accepted":1,"watched":true}""";
        public TaskCompletionSource? Gate { get; set; }
        public bool Throw { get; set; }
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            if (Throw) throw new IOException("bridge gone");
            if (Gate is { } g) await g.Task.WaitAsync(Bound);
            if (method == "browser.telemetry") Telemetry.Enqueue(JsonSerializer.SerializeToElement(@params));
            return new JsonRpcResponse(1, JsonDocument.Parse(Reply).RootElement.Clone(), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private readonly Page _page = new();
    private readonly WindowHub _hub;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BrowserTelemetryRelay _relay;
    private bool _pageWasWatching;

    public BrowserTelemetryRelayTests()
    {
        _hub = new WindowHub(new MessageSender(_page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        _relay = new BrowserTelemetryRelay(_hub, _time);
        // The page: answers watch/unwatch at once, as the panel store does.
        _page.OnSend = m =>
        {
            if (m.GetProperty("type").GetString() != "browser:command") return;
            var p = m.GetProperty("payload");
            var cmd = p.GetProperty("cmd").GetString();
            var panelId = p.TryGetProperty("panelId", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : "browser-1";
            var correlationId = p.GetProperty("correlationId").GetString();
            var answer = panelId == "missing"
                ? JsonSerializer.SerializeToElement(new { correlationId, ok = false, error = "No browser panel missing" })
                : JsonSerializer.SerializeToElement(new
                {
                    correlationId, ok = true,
                    result = new { panelId, url = "http://h/", title = "T", loadState = "complete", watching = _pageWasWatching },
                });
            _ = Task.Run(() => _hub.Complete(answer));
        };
    }

    public void Dispose() => _hub.Dispose();

    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

    private static async Task<JsonElement> NextTelemetryAsync(Bridge bridge, int n = 1)
    {
        var until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            if (bridge.Telemetry.Count >= n) return bridge.Telemetry.ElementAt(n - 1);
            await Task.Delay(5);
        }
        throw new TimeoutException("no browser.telemetry was sent");
    }

    private async Task WaitForCommandAsync(string cmd)
    {
        var until = DateTime.UtcNow + Bound;
        while (!_page.Commands().Contains(cmd))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"the page was never sent {cmd}");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AWatch_IsALeaseOnItsBridge_AndSaysWhetherThatBridgeWasAlreadyHearingThePanel()
    {
        var bridge = new Bridge();
        _pageWasWatching = true; // the page reports the panel for another daemon already
        var first = await _relay.WatchAsync(bridge, J(new { bodies = false }), null, CancellationToken.None);
        Assert.True(first.Ok);
        Assert.Equal("browser-1", first.Result!.Value.GetProperty("panelId").GetString());
        Assert.False(first.Result!.Value.GetProperty("watching").GetBoolean()); // but THIS bridge was not hearing it
        Assert.Equal(1, _relay.LeaseCount);

        var renewed = await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        Assert.True(renewed.Result!.Value.GetProperty("watching").GetBoolean());
        Assert.Equal(1, _relay.LeaseCount);

        _pageWasWatching = false; // the window reloaded: its page forgot
        var afterReload = await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        Assert.False(afterReload.Result!.Value.GetProperty("watching").GetBoolean());
    }

    [Fact]
    public async Task AMissingPanel_IsNotFound()
    {
        var answer = await _relay.WatchAsync(new Bridge(), J(new { panelId = "missing" }), null, CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Equal("not-found", answer.Reason);
        Assert.Equal(0, _relay.LeaseCount);
    }

    [Fact]
    public async Task ThePagesBatch_GoesToEveryLease_SanitizedForThatLease()
    {
        var plain = new Bridge();
        var bodies = new Bridge();
        var other = new Bridge();
        await _relay.WatchAsync(plain, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        await _relay.WatchAsync(bodies, J(new { panelId = "browser-1", bodies = true }), null, CancellationToken.None);
        await _relay.WatchAsync(other, J(new { panelId = "browser-2" }), null, CancellationToken.None);

        _relay.OnTelemetry(J(new
        {
            panelId = "browser-1",
            dropped = 3,
            events = new object[]
            {
                new { type = "request", id = "r1", method = "POST", url = "https://h/cb?code=xyz", headers = new { Authorization = "Bearer abc123456789", Accept = "*/*" }, body = "password=hunter2&u=ann" },
                new { type = "secret-sauce", data = "nope" },
            },
        }));

        var p = await NextTelemetryAsync(plain);
        var b = await NextTelemetryAsync(bodies);
        Assert.Equal("browser-1", p.GetProperty("panelId").GetString());
        Assert.Equal(3, p.GetProperty("dropped").GetInt64());
        var pe = Assert.Single(p.GetProperty("events").EnumerateArray());
        Assert.Equal("https://h/cb?code=[redacted]", pe.GetProperty("url").GetString());
        Assert.False(pe.TryGetProperty("headers", out _));
        Assert.False(pe.TryGetProperty("body", out _));

        var be = Assert.Single(b.GetProperty("events").EnumerateArray());
        Assert.Equal(BrowserTelemetry.Redacted, be.GetProperty("headers").GetProperty("authorization").GetString());
        Assert.Equal("*/*", be.GetProperty("headers").GetProperty("accept").GetString());
        Assert.Equal("password=[redacted]&u=ann", be.GetProperty("body").GetString());
        foreach (var t in new[] { p, b }) Assert.DoesNotContain("hunter2", t.GetRawText());

        await Task.Delay(50);
        Assert.Empty(other.Telemetry);
    }

    [Fact]
    public async Task ABatchForAPanelNoLeaseCovers_TellsThePageToStop()
    {
        _relay.OnTelemetry(J(new { panelId = "browser-9", events = new[] { new { type = "console", text = "x" } } }));
        await WaitForCommandAsync("unwatch");
    }

    [Fact]
    public async Task ALeaseNobodyRenews_Lapses_AndThePageIsToldToStop()
    {
        var bridge = new Bridge();
        await _relay.WatchAsync(bridge, J(new { panelId = "browser-1", leaseMs = 10_000 }), null, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(11));
        _relay.OnTelemetry(J(new { panelId = "browser-1", events = new[] { new { type = "console", text = "x" } } }));
        await WaitForCommandAsync("unwatch");
        Assert.Equal(0, _relay.LeaseCount);
        Assert.Empty(bridge.Telemetry);
    }

    [Fact]
    public async Task ADaemonThatSaysNobodyWatches_EndsItsLease()
    {
        var bridge = new Bridge { Reply = """{"accepted":0,"watched":false}""" };
        await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        _relay.OnTelemetry(J(new { panelId = "browser-1", events = new[] { new { type = "console", text = "x" } } }));
        await WaitForCommandAsync("unwatch");
        Assert.Equal(0, _relay.LeaseCount);
    }

    [Fact]
    public async Task ABridgeThatFails_EndsItsLease()
    {
        var bridge = new Bridge { Throw = true };
        await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        _relay.OnTelemetry(J(new { panelId = "browser-1", events = new[] { new { type = "console", text = "x" } } }));
        await WaitForCommandAsync("unwatch");
        Assert.Equal(0, _relay.LeaseCount);
    }

    [Fact]
    public async Task ASlowDaemon_HasOneSendInFlight_AndABoundedBacklog_WhoseOverflowIsReportedAsDropped()
    {
        var bridge = new Bridge { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        var batch = Enumerable.Range(0, 100).Select(i => (object)new { type = "console", text = $"m{i}" }).ToArray();
        var batches = BrowserTelemetryRelay.MaxBacklog / 100 + 3;
        for (var i = 0; i < batches; i++) _relay.OnTelemetry(J(new { panelId = "browser-1", events = batch }));
        bridge.Gate.SetResult();

        var until = DateTime.UtcNow + Bound;
        long events = 0, dropped = 0;
        while (DateTime.UtcNow < until)
        {
            events = bridge.Telemetry.Sum(t => t.GetProperty("events").GetArrayLength());
            dropped = bridge.Telemetry.Sum(t => t.GetProperty("dropped").GetInt64());
            if (events + dropped >= batches * 100) break;
            await Task.Delay(5);
        }
        Assert.Equal(batches * 100, events + dropped);
        Assert.True(dropped > 0);
        Assert.All(bridge.Telemetry, t => Assert.True(t.GetProperty("events").GetArrayLength() <= BrowserTelemetryRelay.MaxBatch));
    }

    [Fact]
    public async Task APanelClosing_IsForwarded_AndEndsTheLease()
    {
        var bridge = new Bridge();
        await _relay.WatchAsync(bridge, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        _relay.OnTelemetry(J(new { panelId = "browser-1", events = new object[] { new { type = "closed", reason = "panel-closed" } } }));
        var t = await NextTelemetryAsync(bridge);
        Assert.Equal("closed", t.GetProperty("events")[0].GetProperty("type").GetString());
        var until = DateTime.UtcNow + Bound;
        while (_relay.LeaseCount > 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.Equal(0, _relay.LeaseCount);
    }

    [Fact]
    public async Task TheLastUnwatch_StopsThePage_ButNotWhileAnotherDaemonWatches()
    {
        var a = new Bridge();
        var b = new Bridge();
        await _relay.WatchAsync(a, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        await _relay.WatchAsync(b, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        await _relay.UnwatchAsync(a, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        Assert.DoesNotContain("unwatch", _page.Commands());
        await _relay.UnwatchAsync(b, J(new { panelId = "browser-1" }), null, CancellationToken.None);
        await WaitForCommandAsync("unwatch");
    }
}
