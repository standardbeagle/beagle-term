using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>webdevice.*</c>: the web host (a remote window) asks whether a new device may pair, and only a LOCAL window
/// can answer — a paired phone is a remote window too, and must never approve devices. Silence is no-answer.
/// </summary>
public sealed class WebDeviceRpcHandlerTests : IAsyncDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly Peer _webHost = new();
    private readonly Peer _window = new();
    private readonly Peer _phone = new();
    private readonly Peer _process = new();
    private long _id;

    private sealed class Peer : IAsyncDisposable
    {
        public readonly MemoryStream Output = new();
        public readonly ServerClient Client;
        public Peer() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(Output, new UTF8Encoding(false)) { AutoFlush = true });

        public List<JsonElement> Lines()
        {
            var lines = new List<JsonElement>();
            foreach (var l in Encoding.UTF8.GetString(Output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { lines.Add(JsonDocument.Parse(l).RootElement.Clone()); }
                catch (JsonException) { }
            }
            return lines;
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _webHost.DisposeAsync();
        await _window.DisposeAsync();
        await _phone.DisposeAsync();
        await _process.DisposeAsync();
    }

    private (WebDeviceRpcHandler Handler, FakeTimeProvider Time) Rig()
    {
        _window.Client.TryDeclareWindow();
        _phone.Client.TryDeclareWindow(WindowOrigin.Remote);
        var clients = new ConcurrentDictionary<string, ServerClient>(new Dictionary<string, ServerClient>
        {
            [_webHost.Client.Id] = _webHost.Client,
            [_window.Client.Id] = _window.Client,
            [_phone.Client.Id] = _phone.Client,
            [_process.Client.Id] = _process.Client,
        });
        var time = new FakeTimeProvider();
        return (new WebDeviceRpcHandler(clients, time), time);
    }

    private Task Send(WebDeviceRpcHandler handler, Peer peer, string method, object args) =>
        handler.HandleAsync(method, peer.Client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None);

    private static JsonElement Last(Peer peer) => peer.Lines().Last(l => l.TryGetProperty("id", out _));

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    private static async Task<string> QuestionIdAsync(Peer window)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var l in window.Lines())
                if (l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.Changed
                    && l.GetProperty("params").GetProperty("requests") is { } r && r.GetArrayLength() > 0)
                    return r[0].GetProperty("id").GetString()!;
            await Task.Delay(10);
        }
        throw new TimeoutException("no webdevice.changed");
    }

    private static object AskArgs => new { window = true, remote = true, label = "Andy's <b>iPhone</b>\u0007", fingerprint = "ABCD-EF12" };

    [Fact]
    public async Task TheLocalWindow_SeesTheCard_AndItsAllow_IsTheAskersAnswer()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);

        // Only the local window is told; the phone (a remote window) never sees the card.
        Assert.DoesNotContain(_phone.Lines(), l => l.TryGetProperty("method", out _));
        await Send(handler, _window, WebDeviceRpcHandler.Pending, new { window = true });
        var listed = Last(_window).GetProperty("result").GetProperty("requests")[0];
        Assert.Equal("Andy's biPhone/b", listed.GetProperty("label").GetString());
        Assert.Equal("ABCD-EF12", listed.GetProperty("fingerprint").GetString());

        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true });
        await ask.WaitAsync(Bound);
        Assert.Equal("allowed", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
        Assert.Equal(0, handler.PendingCount);
    }

    [Fact]
    public async Task FullTerminal_IsTheAnswerersToGive_AndOnlyWithAnAllow()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);
        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true, fullTerminal = true });
        await ask.WaitAsync(Bound);
        var result = Last(_webHost).GetProperty("result");
        Assert.Equal("allowed", result.GetProperty("outcome").GetString());
        Assert.True(result.GetProperty("fullTerminal").GetBoolean());
    }

    [Fact]
    public async Task FullTerminal_WithADeny_GivesNothing()
    {
        var (handler, _) = Rig();
        var ask2 = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id2 = await QuestionIdAsync(_window);
        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id = id2, allow = false, fullTerminal = true });
        await ask2.WaitAsync(Bound);
        var denied = Last(_webHost).GetProperty("result");
        Assert.Equal("denied", denied.GetProperty("outcome").GetString());
        Assert.False(denied.GetProperty("fullTerminal").GetBoolean());
    }

    [Fact]
    public async Task ARemoteWindow_OrAProcess_CannotAnswer_OrList()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);

        await Send(handler, _phone, WebDeviceRpcHandler.Answer, new { window = true, remote = true, id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        // A remote connection that claims to be local afterwards stays remote.
        await Send(handler, _phone, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _phone, WebDeviceRpcHandler.Pending, new { window = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _process, WebDeviceRpcHandler.Answer, new { id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_process)));
        Assert.False(ask.IsCompleted);

        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = false });
        await ask.WaitAsync(Bound);
        Assert.Equal("denied", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Silence_IsNoAnswer_AndTheCardIsTakenDown()
    {
        var (handler, time) = Rig();
        handler.Timeout = TimeSpan.FromSeconds(30);
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        await QuestionIdAsync(_window);
        // The wait's timer is created just after the card is announced: advance until it has fired.
        var deadline = DateTime.UtcNow + Bound;
        while (!ask.IsCompleted && DateTime.UtcNow < deadline)
        {
            time.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(10);
        }
        await ask.WaitAsync(Bound);
        Assert.Equal("no-answer", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
        Assert.Equal(0, handler.PendingCount);
        var last = _window.Lines().Last(l => l.TryGetProperty("method", out _));
        Assert.Equal(0, last.GetProperty("params").GetProperty("requests").GetArrayLength());
    }

    [Fact]
    public async Task ANonWindow_CannotAsk_AndABadRequest_IsRefused()
    {
        var (handler, _) = Rig();
        await Send(handler, _process, WebDeviceRpcHandler.Ask, new { label = "x", fingerprint = "ABCD-EF12" });
        Assert.Equal("not-a-window", Reason(Last(_process)));
        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, new { window = true, remote = true, label = "x", fingerprint = "abcd-ef12" });
        Assert.Equal("bad-request", Reason(Last(_webHost)));
        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, new { window = true, remote = true, label = " \u0001 ", fingerprint = "ABCD-EF12" });
        Assert.Equal("bad-request", Reason(Last(_webHost)));
    }

    [Fact]
    public async Task OpenQuestions_AreBounded_AndAGoneAsker_Declines()
    {
        var (handler, _) = Rig();
        var asks = Enumerable.Range(0, WebDeviceRpcHandler.MaxPending).Select(_ => Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs)).ToList();
        var deadline = DateTime.UtcNow + Bound;
        while (handler.PendingCount < WebDeviceRpcHandler.MaxPending && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs).WaitAsync(Bound);
        Assert.Equal("busy", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());

        handler.CleanupClient(_webHost.Client.Id);
        await Task.WhenAll(asks).WaitAsync(Bound);
        Assert.Equal(0, handler.PendingCount);
    }
}
