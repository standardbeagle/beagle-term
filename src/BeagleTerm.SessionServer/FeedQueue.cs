using System.Threading.Channels;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One subscriber's bounded queue on a revisioned feed (<see cref="DesktopChangeFeed"/>, <see cref="Posts.PostFeed"/>),
/// written by one drain task, so a slow client never holds up the writer of a change. Model: <c>feed-overflow</c>.
///
/// <para>
/// What a full queue cannot take is not queued, and the subscriber still learns of it: the newest change that did not
/// fit is written once everything before it has been. Its revision then skips the ones in between, which is the gap a
/// client lists again on, or it is the one that was missing. Waiting for the next change to show the gap left a window
/// wrong for as long as nobody wrote again.
/// </para>
///
/// <para>
/// The channel is in <see cref="BoundedChannelFullMode.Wait"/> mode because every other mode answers <c>true</c> for the
/// line it drops (<c>BoundedQueueInvariantTests</c>).
/// </para>
/// </summary>
internal sealed class FeedQueue(int capacity, Func<string, Task> write)
{
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    /// <summary>The newest change that did not fit, until it is written or a later one is queued.</summary>
    private string? _missed;

    /// <summary>Queues a line that is somebody's to take; false when it was not taken.</summary>
    public bool TryOffer(string line) => _queue.Writer.TryWrite(line);

    /// <summary>Queues a change. Called by one publisher at a time, in revision order.</summary>
    public void Publish(string line)
    {
        // Before the new one is queued: it shows the gap itself, and an older one after it would be out of order.
        Interlocked.Exchange(ref _missed, null);
        if (_queue.Writer.TryWrite(line)) return;
        Volatile.Write(ref _missed, line);
        // The drain may have emptied the queue, and looked for a missed one, since it was full.
        if (_queue.Writer.TryWrite(line)) Interlocked.CompareExchange(ref _missed, null, line);
    }

    public void Complete() => _queue.Writer.TryComplete();

    /// <summary>Writes what is queued until <see cref="Complete"/>. Ends by throwing when the client cannot be written to.</summary>
    public async Task DrainAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_queue.Reader.TryRead(out var line)) await write(line).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _missed, null) is { } missed) await write(missed).ConfigureAwait(false);
        }
    }
}
