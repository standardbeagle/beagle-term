using System.Collections.Concurrent;
using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>rpc:cancel</c>: the frontend abandons a request (a superseded completion) and the GUI
/// backend's handler for it is cancelled, so the cancel can travel on to the daemon. Before this,
/// the abort was local to the page and the backend ran the request to the end.
/// </summary>
public sealed class GuiRequestCancellationTests : IDisposable
{
    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived;
        public void Send(string message) => _messages.Enqueue(message);
        public List<string> Snapshot() => _messages.ToList();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    private readonly RecordingTransport _transport = new();
    private readonly MessageDispatcher _dispatcher;

    public GuiRequestCancellationTests() => _dispatcher = new MessageDispatcher(_transport);

    public void Dispose() => _dispatcher.Dispose();

    /// <summary>A handler that waits on the ambient token, as a bridge RPC would.</summary>
    private TaskCompletionSource<bool> RegisterWaitingHandler(string type)
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.RegisterHandler(type, async _ =>
        {
            var token = GuiRequestCancellation.Token;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                observed.TrySetResult(false);
            }
            catch (OperationCanceledException)
            {
                observed.TrySetResult(true);
                throw;
            }
        });
        return observed;
    }

    [Fact]
    public async Task RpcCancel_CancelsTheRunningHandlerOfThatRequest_AndAnswersNothing()
    {
        var observed = RegisterWaitingHandler("demo:slow");

        _dispatcher.HandleMessage("""{"type":"demo:slow","payload":{"correlationId":"c-1"}}""");
        _dispatcher.HandleMessage("""{"type":"rpc:cancel","payload":{"correlationId":"c-1"}}""");

        Assert.True(await observed.Task.WaitAsync(TestTimeouts.Hang),
            "the handler's ambient token was not cancelled by rpc:cancel");

        // Neither an unknown_type error for rpc:cancel nor a handler_error for the cancelled
        // request: the frontend settled it already, and anything sent now is noise.
        await WaitUntilAsync(() => _dispatcher.InFlightRequestCount == 0);
        Assert.DoesNotContain(_transport.Snapshot(), m => m.Contains("\"error\""));
    }

    [Fact]
    public async Task RpcCancel_ForAnotherRequest_LeavesThisOneRunning()
    {
        var observed = RegisterWaitingHandler("demo:slow");

        _dispatcher.HandleMessage("""{"type":"demo:slow","payload":{"correlationId":"c-keep"}}""");
        _dispatcher.HandleMessage("""{"type":"rpc:cancel","payload":{"correlationId":"c-other"}}""");

        await Task.Delay(200);
        Assert.False(observed.Task.IsCompleted, "a cancel naming another request cancelled this one");
        Assert.Equal(1, _dispatcher.InFlightRequestCount);

        _dispatcher.HandleMessage("""{"type":"rpc:cancel","payload":{"correlationId":"c-keep"}}""");
        Assert.True(await observed.Task.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void Token_OutsideARequest_IsNone()
        => Assert.Equal(CancellationToken.None, GuiRequestCancellation.Token);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached");
            await Task.Delay(10);
        }
    }
}
