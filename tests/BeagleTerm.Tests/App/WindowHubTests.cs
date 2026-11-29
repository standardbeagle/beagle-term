using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI's window.call round trip (<see cref="WindowHub"/>) and the control socket's <c>window</c>
/// method on top of it: <c>window:call</c> out, <c>window:callResult</c> back, matched on the call's own
/// correlation id, and every failure reduced to a reason from the fixed set.
/// </summary>
public sealed class WindowHubTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Transport : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private readonly Transport _page = new();
    private readonly WindowHub _hub;

    public WindowHubTests() =>
        _hub = new WindowHub(new MessageSender(_page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

    public void Dispose() => _hub.Dispose();

    private async Task<JsonElement> NextAsync(string type)
    {
        var until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            foreach (var m in _page.Sent)
                if (m.GetProperty("type").GetString() == type) return m.GetProperty("payload");
            await Task.Delay(10);
        }
        throw new TimeoutException($"no {type} was sent");
    }

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonElement Params(string raw) => J(raw);

    [Fact]
    public async Task TheControlSocketsWindowMethod_ReturnsThePagesResult()
    {
        var call = ControlSocketHandler.CallWindowAsync(_hub,
            Params("""{"domain":"panel","cmd":"kinds","args":{},"processId":"proc-3"}"""), CancellationToken.None);
        var sent = await NextAsync("window:call");
        Assert.Equal("panel", sent.GetProperty("domain").GetString());
        Assert.Equal("proc-3", sent.GetProperty("callerProcessId").GetString());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("host").ValueKind);

        // Someone else's answer first: dropped.
        _hub.Complete(J("""{"correlationId":"not-this-one","ok":true,"result":{"forged":true}}"""));
        _hub.Complete(J("""{"ok":true,"result":{"forged":true}}"""));
        _hub.Complete(J($$$"""{"correlationId":"{{{sent.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"kinds":[]}}"""));

        var result = Assert.IsType<JsonElement>(await call.WaitAsync(Bound));
        Assert.True(result.TryGetProperty("kinds", out _));
        Assert.Equal(0, _hub.PendingCount);
    }

    [Fact]
    public async Task ATypedDesktopReference_IsResolvedOnce_AndThePageGetsItsId()
    {
        var asked = new List<string>();
        _hub.ResolveDesktop = (r, _) =>
        {
            asked.Add(r);
            return Task.FromResult<(string?, string?)>(r == "work" ? ("desk-9", null) : (null, r == "dup" ? "ambiguous" : "not-found"));
        };

        var call = _hub.CallAsync("editor", "open", J("""{"path":"/x","desktop":"work"}"""), null, null, Bound, CancellationToken.None);
        var sent = await NextAsync("window:call");
        Assert.Equal("desk-9", sent.GetProperty("args").GetProperty("desktopId").GetString());
        Assert.Equal("work", sent.GetProperty("args").GetProperty("desktop").GetString());
        _hub.Complete(J($$$"""{"correlationId":"{{{sent.GetProperty("correlationId").GetString()}}}","ok":true,"result":{}}"""));
        Assert.True((await call.WaitAsync(Bound)).Ok);

        // Ambiguous and unknown references never reach the page.
        var many = await _hub.CallAsync("editor", "open", J("""{"path":"/x","desktop":"dup"}"""), null, null, Bound, CancellationToken.None);
        Assert.Equal("ambiguous", many.Reason);
        var none = await _hub.CallAsync("viewer", "list", J("""{"desktop":"gone"}"""), null, null, Bound, CancellationToken.None);
        Assert.Equal("not-found", none.Reason);
        Assert.Single(_page.Sent, m => m.GetProperty("type").GetString() == "window:call");
        Assert.Equal(["work", "dup", "gone"], asked);
    }

    [Fact]
    public async Task TheControlSocketsWindowMethod_FailsWithTheReason_NotThePagesText()
    {
        var call = ControlSocketHandler.CallWindowAsync(_hub,
            Params("""{"domain":"editor","cmd":"close","args":{"id":"ed-1"}}"""), CancellationToken.None);
        var sent = await NextAsync("window:call");
        _hub.Complete(J($$"""{"correlationId":"{{sent.GetProperty("correlationId").GetString()}}","ok":false,"reason":"refused","detail":"close it in the window"}"""));

        var ex = await Assert.ThrowsAsync<ControlCommandException>(() => call.WaitAsync(Bound));
        Assert.Equal("refused", ex.Reason);
        Assert.Equal(WindowCallContract.Reasons["refused"], ex.Message);
        Assert.Null(ex.Detail); // a detail rides only with invalid / failed
    }

    [Fact]
    public async Task APageThatNeverAnswers_IsATimeout()
    {
        var answer = await _hub.CallAsync("dock", "list", null, null, null, TimeSpan.FromMilliseconds(100), CancellationToken.None)
            .WaitAsync(Bound);
        Assert.False(answer.Ok);
        Assert.Equal("timeout", answer.Reason);
        Assert.Equal(0, _hub.PendingCount);
    }

    [Fact]
    public async Task Shutdown_FailsCallsStillWaiting_WindowGone()
    {
        var call = _hub.CallAsync("viewer", "list", null, null, null, null, CancellationToken.None);
        await NextAsync("window:call");
        _hub.Dispose();
        var answer = await call.WaitAsync(Bound);
        Assert.Equal("window-gone", answer.Reason);
    }
}
