using System.Threading.Channels;

namespace BeagleTerm.App;

/// <summary>
/// One ordered queue, drained by one background task in batches. <see cref="Post"/> never blocks
/// and never runs the delivery on the caller's thread.
///
/// <see cref="PhotinoTransport"/> uses two: one so inbound messages are handled off the window's
/// UI thread, and one so outbound sends never wait on it. See that class for why both matter.
/// </summary>
internal sealed class SerialMessagePump : IDisposable
{
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Action<IReadOnlyList<string>> _deliver;
    private readonly int _maxBatch;
    private readonly string _name;

    /// <param name="deliver">Called with each batch, in order, on the pump's task. Never concurrently.</param>
    /// <param name="maxBatch">Upper bound on one batch, so one delivery cannot hold its thread for a whole backlog.</param>
    public SerialMessagePump(string name, Action<IReadOnlyList<string>> deliver, int maxBatch = 256)
    {
        _name = name;
        _deliver = deliver;
        _maxBatch = Math.Max(1, maxBatch);
        Completion = Task.Run(DrainAsync);
    }

    /// <summary>Ends when the pump is disposed and everything posted before that has been delivered.</summary>
    public Task Completion { get; }

    /// <summary>Queues a message. False only after <see cref="Dispose"/>.</summary>
    public bool Post(string message) => _queue.Writer.TryWrite(message);

    private async Task DrainAsync()
    {
        var batch = new List<string>(_maxBatch);
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < _maxBatch && _queue.Reader.TryRead(out var message))
                batch.Add(message);
            try
            {
                _deliver(batch);
            }
            catch (Exception ex)
            {
                // A failed delivery must not end the pump: every later message would be lost.
                DiagnosticLog.Log($"[{_name}] delivery of {batch.Count} message(s) failed: {ex}");
            }
        }
    }

    public void Dispose() => _queue.Writer.TryComplete();
}
