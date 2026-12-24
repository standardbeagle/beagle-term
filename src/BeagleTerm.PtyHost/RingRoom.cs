namespace BeagleTerm.PtyHost;

/// <summary>
/// How far the host may read a terminal's output ahead of what has been taken from its ring. It reads no further than that, and this
/// is what slows a program down: its terminal fills up and its next write blocks, exactly as when a session server reads the terminal
/// itself. Without it the ring wrapped over output that had not been sent, and a normal window lost lines out of the middle of a
/// listing without a word.
///
/// <para>
/// <b>What is taken.</b> A session server that acknowledges output (<see cref="PtyHostProtocol.Features.Ack"/>) has it in its
/// screen; from one that does not, output counts as taken once its pipe has accepted it.
/// </para>
///
/// <para>
/// <b>The reserve.</b> On Windows a program is given a key only while its output is being read. Towards a session server that
/// acknowledges, output alone may therefore fill the ring only up to <see cref="InputReserve"/> below its size, and each input lets
/// the host read up to <see cref="InputAllowance"/> more (<see cref="Input"/>). An acknowledgement frees the reserve first: it is
/// the part furthest from what was acknowledged. With the reserve used up, input waits in order like the output does.
/// So does what a terminal has not accepted of a long paste, and the input behind it: an input gets its allowance when its turn comes.
/// </para>
///
/// <para>
/// A wait never lasts for ever. With no session server attached, or one that is attached and takes nothing, the ring
/// stays full; after <see cref="Longest"/> the program runs on, and what is then written over is reported as a gap.
/// It is allowed to wait again once output is taken or a session server attaches. Input does not lengthen that time.
/// </para>
///
/// <para>
/// Not synchronized: the session's lock covers it. Models: host-output-flow.kdl, host-output-ack.kdl and host-held-input.kdl in
/// tests/Statewalk/models/checked.
/// </para>
/// </summary>
internal sealed class RingRoom(TimeProvider clock, int ringBytes, TimeSpan? longest = null)
{
    /// <summary>The longest a program is held up by output that nobody takes, counted from when it is held up.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How much further the host reads for one input while output is held up. Measured on Windows 10.0.26300 (conhost 10.0.26100.10248):
    /// 40 keys each in cmd, PowerShell and a program that reads raw keys, and four pastes of 2,000 characters, were all taken
    /// after the first 4 KiB read; without reading, none was. Twice that, and HostHeldInputTests checks it on the Windows that
    /// runs it.
    /// </summary>
    public const int InputAllowance = 8 * 1024;

    /// <summary>The part of the ring only input may use: 32 inputs, more than are typed in the five seconds a window is waited for.</summary>
    public const int InputReserve = 256 * 1024;

    /// <summary><see cref="Longest"/>, except in a test of a real host.</summary>
    public TimeSpan Limit { get; } = longest ?? Longest;

    private long? _heldSince;
    private long _inputUpTo;

    /// <summary>The limit has passed with nothing taken: the program runs on, over output that was not sent.</summary>
    public bool RanOn { get; private set; }

    /// <summary>How many bytes may be read now, at most <paramref name="want"/>; 0 while the program has to wait.</summary>
    /// <param name="end">The offset the next byte will get.</param>
    /// <param name="taken">The offset up to which the output was taken.</param>
    /// <param name="acknowledged">Whether <paramref name="taken"/> is what a session server acknowledged.</param>
    public int MayRead(long end, long taken, bool acknowledged, int want)
    {
        if (RanOn) return want;
        var full = taken + ringBytes;
        var upTo = acknowledged ? Math.Max(full - InputReserve, Math.Min(_inputUpTo, full)) : full;
        return (int)Math.Clamp(upTo - end, 0, want);
    }

    /// <summary>
    /// Whether what was read may be put into the ring. Asked again where it is written: a session server that attached since the
    /// read was started may want output from further back than the one before it had taken.
    /// </summary>
    public bool Fits(long end, long taken, int read) => RanOn || end + read - taken <= ringBytes;

    /// <summary>How much longer to wait for room, or null when the limit has passed and the program runs on.</summary>
    public TimeSpan? Hold()
    {
        var left = Limit - clock.GetElapsedTime(_heldSince ??= clock.GetTimestamp());
        if (left > TimeSpan.Zero) return left;
        RanOn = true;
        return null;
    }

    /// <summary>
    /// The program was given one input. What it may still use of an earlier one is topped up, not added to: held-down keys would
    /// use up the reserve while the host is still reading.
    /// </summary>
    public void Input(long end) => _inputUpTo = end + InputAllowance;

    /// <summary>Output was taken, or a session server attached: a wait after this starts from the beginning.</summary>
    public void Progress()
    {
        _heldSince = null;
        RanOn = false;
    }
}
