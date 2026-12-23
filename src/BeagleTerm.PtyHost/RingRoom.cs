namespace BeagleTerm.PtyHost;

/// <summary>
/// Whether the host may read more of a terminal's output, or has to wait because its ring is full of output nobody has
/// taken yet. Waiting is what slows a program down: its terminal fills up and its next write blocks, exactly as when a
/// session server reads the terminal itself. Without it the ring wrapped over output that had not been sent, and a
/// normal window lost lines out of the middle of a listing without a word.
///
/// <para>
/// A wait never lasts for ever. With no session server attached, or one that is attached and takes nothing, the ring
/// stays full; after <see cref="Longest"/> the program runs on, and what is then written over is reported as a gap.
/// It is allowed to wait again once output is taken or a session server attaches.
/// </para>
///
/// <para>
/// Not synchronized: the session's lock covers it. Model: tests/Statewalk/models/checked/host-output-flow.kdl.
/// </para>
/// </summary>
internal sealed class RingRoom(TimeProvider clock, int ringBytes, TimeSpan? longest = null)
{
    /// <summary>The longest a program is held up by output that nobody takes, counted from when the ring is full.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    /// <summary><see cref="Longest"/>, except in a test of a real host.</summary>
    public TimeSpan Limit { get; } = longest ?? Longest;

    private long? _fullSince;

    /// <summary>The limit has passed with nothing taken: the program runs on, over output that was not sent.</summary>
    public bool RanOn { get; private set; }

    /// <summary>
    /// How much longer to wait before the next read, or null when it may be made now.
    /// </summary>
    /// <param name="end">The offset the next byte read will get.</param>
    /// <param name="taken">The offset up to which the output was taken.</param>
    /// <param name="next">The most the next read can return.</param>
    public TimeSpan? Wait(long end, long taken, int next)
    {
        if (RanOn) return null;
        if (end + next - taken <= ringBytes)
        {
            _fullSince = null;
            return null;
        }
        var left = Limit - clock.GetElapsedTime(_fullSince ??= clock.GetTimestamp());
        if (left > TimeSpan.Zero) return left;
        RanOn = true;
        return null;
    }

    /// <summary>Output was taken, or a session server attached: a wait after this starts from the beginning.</summary>
    public void Progress()
    {
        _fullSince = null;
        RanOn = false;
    }
}
