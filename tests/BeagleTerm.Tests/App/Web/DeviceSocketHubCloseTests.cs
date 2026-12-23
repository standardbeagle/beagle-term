using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The end of a device's socket (model <c>device-socket-close</c>): access is over the moment the host decides, the
/// close frame with its code goes out ahead of anything queued, and only a phone that takes nothing at all is cut.
/// Every order is forced: the test holds the send, and the clock is a fake.
/// </summary>
public sealed class DeviceSocketHubCloseTests : IDisposable
{
    private static readonly TimeSpan AlmostGrace = TimeSpan.FromSeconds(2.9);
    private static readonly TimeSpan PastGrace = TimeSpan.FromSeconds(3.1);
    /// <summary>Says when the hub starts the phone's time to answer, which is the last thing it does about a close.</summary>
    private sealed class HubTime(DateTimeOffset now) : FakeTimeProvider(now)
    {
        public TaskCompletionSource AnswerTimeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == DeviceSocketHub.CloseGrace) AnswerTimeStarted.TrySetResult();
            return timer;
        }
    }

    private readonly HubTime _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly DeviceSocketHub _hub;
    private readonly List<string> _routed = [];
    private readonly CancellationTokenSource _cts = new();

    public DeviceSocketHubCloseTests()
    {
        _hub = new DeviceSocketHub(_time);
        _hub.MessageReceived += m => { lock (_routed) _routed.Add(m); };
    }

    public void Dispose()
    {
        _cts.Cancel();
        _hub.Dispose();
    }

    /// <summary>A socket whose sends wait for the test, and which a cancelled call cuts, as the real one does.</summary>
    private sealed class HeldSocket : WebSocket
    {
        private readonly Channel<string?> _in = Channel.CreateUnbounded<string?>();
        private volatile WebSocketState _state = WebSocketState.Open;
        public Channel<string> Wire { get; } = Channel.CreateUnbounded<string>();
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCut { get; private set; }

        public void Deliver(string text) => _in.Writer.TryWrite(text);
        /// <summary>The phone's answer to the close.</summary>
        public void Answer() => _in.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() { WasCut = true; _state = WebSocketState.Aborted; }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => CloseOutputAsync(s, d, ct);

        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct)
        {
            if (_state == WebSocketState.Aborted) throw new WebSocketException(WebSocketError.InvalidState);
            _state = WebSocketState.CloseSent;
            Wire.Writer.TryWrite($"close {(int)s} {d}");
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            using var cut = ct.Register(Abort);
            if (await _in.Reader.ReadAsync(ct) is not { } text) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            return new WebSocketReceiveResult(Encoding.UTF8.GetBytes(text, buffer), WebSocketMessageType.Text, true);
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType t, bool end, CancellationToken ct)
        {
            Sending.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Abort(); throw; }
            Wire.Writer.TryWrite(Encoding.UTF8.GetString(buffer));
        }
    }

    private static string Frame(string type, object payload) => JsonSerializer.Serialize(new { type, payload });

    /// <summary>A phone with one frame on its way that it has not taken yet.</summary>
    private async Task<(HeldSocket Socket, Task Run)> BusyPhoneAsync()
    {
        var socket = new HeldSocket();
        Assert.True(_hub.TryReserve("dev-a"));
        var run = _hub.RunAsync(socket, new DeviceSession("dev-a", "dev-a", [DeviceGate.Observe, DeviceGate.Respond], _time.GetUtcNow().AddHours(12)), _cts.Token);
        _hub.Send(Frame("post:changed", new { n = 0 }));
        await socket.Sending.Task.WaitAsync(TestTimeouts.Hang);
        return (socket, run);
    }

    private void Revoke() => Assert.Equal(1, _hub.Cut("dev-a", DeviceSocketHub.ClosedRevoked, "revoked"));

    private static async Task<string> NextAsync(HeldSocket socket) => await socket.Wire.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task NothingQueuedGoesOutAfterTheRevoke_TheCloseIsNext()
    {
        var (phone, run) = await BusyPhoneAsync();
        for (var i = 1; i <= 5; i++) _hub.Send(Frame("post:changed", new { n = i }));
        Revoke();
        phone.Release.SetResult();

        Assert.Contains("\"n\":0", await NextAsync(phone));   // it was on its way already
        Assert.Equal("close 4403 revoked", await NextAsync(phone));
        phone.Answer();
        await run.WaitAsync(TestTimeouts.Hang);
        Assert.False(phone.WasCut);
    }

    [Fact]
    public async Task NothingTheDeviceSendsAfterTheRevokeIsPassedOn()
    {
        var (phone, run) = await BusyPhoneAsync();
        Revoke();   // the close cannot go out yet: the phone has not taken the frame before it
        phone.Deliver(Frame("screen:watch", new { processId = "p1", correlationId = "c1" }));
        phone.Answer();
        phone.Release.SetResult();
        await run.WaitAsync(TestTimeouts.Hang);
        lock (_routed) Assert.Empty(_routed);
    }

    [Fact]
    public async Task ThePhonesTimeToAnswer_StartsWhenTheCloseIsSent()
    {
        var (phone, run) = await BusyPhoneAsync();
        Revoke();
        _time.Advance(AlmostGrace);
        phone.Release.SetResult();
        await NextAsync(phone);
        Assert.Equal("close 4403 revoked", await NextAsync(phone));
        await _time.AnswerTimeStarted.Task.WaitAsync(TestTimeouts.Hang);   // the hub starts it a moment after the close is seen

        _time.Advance(AlmostGrace);
        Assert.False(phone.WasCut);
        Assert.False(run.IsCompleted);
        phone.Answer();
        await run.WaitAsync(TestTimeouts.Hang);
        Assert.False(phone.WasCut);
    }

    [Fact]
    public async Task APhoneThatNeverAnswers_IsLeftInOrder_NotCut()
    {
        var (phone, run) = await BusyPhoneAsync();
        Revoke();
        phone.Release.SetResult();
        await NextAsync(phone);
        Assert.Equal("close 4403 revoked", await NextAsync(phone));

        await AdvanceUntilAsync(run);
        Assert.False(phone.WasCut);
        Assert.Equal(0, _hub.SocketCount);
        Assert.Empty(_hub.Connected);
    }

    [Fact]
    public async Task APhoneThatTakesNothing_IsCut()
    {
        var (phone, run) = await BusyPhoneAsync();
        Revoke();
        await AdvanceUntilAsync(run);
        Assert.True(phone.WasCut);
        Assert.False(phone.Wire.Reader.TryRead(out _));
        Assert.Equal(0, _hub.SocketCount);
    }

    /// <summary>Moves the clock on until <paramref name="run"/> ends: the hub may start its wait a moment after the close is seen.</summary>
    private async Task AdvanceUntilAsync(Task run)
    {
        using var hang = TestTimeouts.HangToken();
        while (!run.IsCompleted)
        {
            _time.Advance(PastGrace);
            await Task.Delay(10, hang.Token);
        }
        await run;
    }
}
