using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI's window.call round trip (<see cref="WindowHub"/>) and the control socket's <c>window</c>
/// method on top of it: <c>window:call</c> out, <c>window:callResult</c> back, matched on the call's own
/// correlation id, and every failure reduced to a reason from the fixed set.
/// </summary>
public sealed class WindowHubTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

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

    // -- window screenshot -----------------------------------------------------------------------

    private sealed class FakeCapturer(Func<PngImage> capture) : IWindowCapturer
    {
        public int Calls;
        public Task<PngImage> CaptureAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(capture());
        }
    }

    private static PngImage Gradient(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = (byte)(i * 7); px[i + 1] = (byte)(i >> 3); px[i + 2] = (byte)(i >> 9); }
        return new PngImage(px, w, h);
    }

    private static (int W, int H) PngSize(string base64)
    {
        var png = Convert.FromBase64String(base64);
        Assert.Equal(0x89, png[0]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)),
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    [Fact]
    public async Task Screenshot_IsAnsweredInTheBackend_WithThePngAndItsSize_AndToldToTheUser()
    {
        var fake = new FakeCapturer(() => Gradient(800, 400));
        _hub.Capturer = fake;
        var answer = await _hub.CallAsync("window", "screenshot", J("""{"maxWidth":300}"""), "proc-7", "user@box:22", Bound, CancellationToken.None)
            .WaitAsync(Bound);

        Assert.True(answer.Ok, answer.Reason);
        var r = answer.Result!.Value;
        Assert.Equal((300, 150), (r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32()));
        Assert.Equal((300, 150), PngSize(r.GetProperty("png").GetString()!));
        Assert.Equal(1, fake.Calls);
        // Never round-tripped to the page as a window:call; the user is told by a toast.
        Assert.DoesNotContain(_page.Sent, m => m.GetProperty("type").GetString() == "window:call");
        var toast = await NextAsync("notification:new");
        Assert.Contains("proc-7", toast.GetProperty("message").GetString());
        Assert.Contains("user@box:22", toast.GetProperty("message").GetString());
        Assert.DoesNotContain("png", toast.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Screenshot_DefaultsTo1600Wide_ClampsMaxWidth_AndNeverUpscales()
    {
        _hub.Capturer = new FakeCapturer(() => Gradient(2000, 100));
        var dflt = await _hub.CallAsync("window", "screenshot", null, null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(1600, dflt.Result!.Value.GetProperty("width").GetInt32());
        var tiny = await _hub.CallAsync("window", "screenshot", J("""{"maxWidth":5}"""), null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(WindowHub.MinShotWidth, tiny.Result!.Value.GetProperty("width").GetInt32());

        _hub.Capturer = new FakeCapturer(() => Gradient(320, 200));
        var small = await _hub.CallAsync("window", "screenshot", J("""{"maxWidth":4096}"""), null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(320, small.Result!.Value.GetProperty("width").GetInt32());

        var bad = await _hub.CallAsync("window", "screenshot", J("""{"maxWidth":"wide"}"""), null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal("invalid", bad.Reason);
    }

    [Fact]
    public async Task Screenshot_WithNoCapturer_OrAnotherWindowVerb_IsUnsupported()
    {
        var none = await _hub.CallAsync("window", "screenshot", null, null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal("unsupported", none.Reason);
        _hub.Capturer = new FakeCapturer(() => Gradient(10, 10));
        var other = await _hub.CallAsync("window", "show", J("""{"desktopId":"d1"}"""), null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal("unsupported", other.Reason);
        Assert.Empty(_page.Sent);
        Assert.Contains("window", WindowCallContract.Domains);
    }

    [Fact]
    public async Task Screenshot_ACaptureFailure_IsFailedWithItsFixedDetail()
    {
        _hub.Capturer = new FakeCapturer(() => throw new WindowCaptureException("The window is minimized"));
        var answer = await _hub.CallAsync("window", "screenshot", null, null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(("failed", "The window is minimized"), (answer.Reason, answer.Detail));
        Assert.DoesNotContain(_page.Sent, m => m.GetProperty("type").GetString() == "notification:new");
    }

    [Fact]
    public async Task Screenshot_OfADesktop_ShowsIt_Captures_ThenSwitchesBack()
    {
        _hub.DesktopSettle = TimeSpan.Zero;
        _hub.ResolveDesktop = (r, _) => Task.FromResult<(string?, string?)>(r == "work" ? ("desk-9", null) : (null, "not-found"));
        var shownWhenCaptured = false;
        var fake = new FakeCapturer(() =>
        {
            shownWhenCaptured = _page.Sent.Count(m => m.GetProperty("type").GetString() == "window:call") == 1;
            return Gradient(50, 50);
        });
        _hub.Capturer = fake;

        var call = _hub.CallAsync("window", "screenshot", J("""{"desktop":"work"}"""), null, null, Bound, CancellationToken.None);
        var show = await NextAsync("window:call");
        Assert.Equal(("window", "show", "desk-9"), (show.GetProperty("domain").GetString(), show.GetProperty("cmd").GetString(),
            show.GetProperty("args").GetProperty("desktopId").GetString()));
        _hub.Complete(J($$$"""{"correlationId":"{{{show.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"shown":true,"previous":"desk-1"}}"""));

        // Then the switch back to what was showing.
        JsonElement back = default;
        var until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            var calls = _page.Sent.Where(m => m.GetProperty("type").GetString() == "window:call").ToList();
            if (calls.Count == 2) { back = calls[1].GetProperty("payload"); break; }
            await Task.Delay(10);
        }
        Assert.Equal("desk-1", back.GetProperty("args").GetProperty("desktopId").GetString());
        _hub.Complete(J($$$"""{"correlationId":"{{{back.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"shown":true,"previous":"desk-9"}}"""));

        var answer = await call.WaitAsync(Bound);
        Assert.True(answer.Ok, answer.Reason);
        Assert.True(shownWhenCaptured);
        Assert.Equal("desk-9", answer.Result!.Value.GetProperty("desktop").GetString());

        // A desktop the window would not switch to is not captured as if it were.
        var refused = _hub.CallAsync("window", "screenshot", J("""{"desktop":"work"}"""), null, null, Bound, CancellationToken.None);
        JsonElement third = default;
        until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            var calls = _page.Sent.Where(m => m.GetProperty("type").GetString() == "window:call").ToList();
            if (calls.Count == 3) { third = calls[2].GetProperty("payload"); break; }
            await Task.Delay(10);
        }
        _hub.Complete(J($$$"""{"correlationId":"{{{third.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"shown":false,"previous":"desk-1"}}"""));
        Assert.Equal("failed", (await refused.WaitAsync(Bound)).Reason);
        Assert.Equal(1, fake.Calls);

        var unknown = await _hub.CallAsync("window", "screenshot", J("""{"desktop":"gone"}"""), null, null, Bound, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal("not-found", unknown.Reason);
    }

    [Fact]
    public void EncodeBounded_ShrinksUntilTheBase64Fits_OrGivesUp()
    {
        var img = Gradient(1000, 500);
        var (full, w, _) = WindowHub.EncodeBounded(img, 1000, int.MaxValue);
        Assert.Equal(1000, w);
        var cap = (int)((full!.Length + 2L) / 3 * 4) - 1;
        var (smaller, w2, h2) = WindowHub.EncodeBounded(img, 1000, cap);
        Assert.NotNull(smaller);
        Assert.True(w2 < 1000 && (smaller!.Length + 2L) / 3 * 4 <= cap);
        Assert.InRange(h2, w2 / 2 - 1, w2 / 2 + 1);
        Assert.Null(WindowHub.EncodeBounded(img, 1000, 10).Png);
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
