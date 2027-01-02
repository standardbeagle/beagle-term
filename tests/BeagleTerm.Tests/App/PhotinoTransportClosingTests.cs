using BeagleTerm.App;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A send on Linux runs the window's event loop until the page has answered, so the window can close in the middle of a
/// batch. What is left of it must not be sent: a web view that is gone never answers, and the app never ended.
/// </summary>
public sealed class PhotinoTransportClosingTests
{
    private sealed class ClosingChannel : PhotinoTransport.INativeChannel
    {
        public Action? Close;
        public readonly List<string> Sent = [];
        public readonly ManualResetEventSlim ClosingBatchDone = new();
        private bool _closed;

        public int LogVerbosity { get; set; }

        public void Invoke(Action work)
        {
            work();
            if (_closed) ClosingBatchDone.Set();
        }

        public void Send(string message)
        {
            Sent.Add(message);
            if (message != "closes") return;
            _closed = true;
            Close!();
        }
    }

    [Fact]
    public void AWindowThatClosesDuringASend_GetsNothingMoreOfTheBatch()
    {
        var channel = new ClosingChannel();
        using var transport = new PhotinoTransport(channel);
        channel.Close = transport.Dispose;
        // Queued behind the start gate, so "closes" and what follows it leave as one batch.
        foreach (var message in new[] { "first", "closes", "after", "after that" }) transport.Send(message);

        transport.OnMessageReceived(null, "the page speaks");

        Assert.True(channel.ClosingBatchDone.Wait(TestTimeouts.Hang));
        Assert.Equal(["first", "closes"], channel.Sent);
    }
}
