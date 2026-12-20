namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE rule for "this working terminal's activity is flowing right now": what a window turns its working ring
/// for. A ring that turned for as long as a terminal was <c>working</c> said nothing an agent thinking in silence
/// did not also say, and a 20 s cap on it made a busy agent look dead; a ring that turns while output or tool calls
/// arrive, and holds still (lit, where it stopped) <see cref="Tail"/> after the last of them, says "it is producing
/// something" — the one thing the user wants to see from across the room.
///
/// <para>
/// Decided here because only the daemon sees every terminal's output: a window sees the bytes of the terminals it has
/// attached, and a dock card or rail row usually has none. Published on change (<c>process.flow</c>), never per
/// output chunk, and in its own small frame — not in <c>process.activity</c>, whose full record is bounded per
/// terminal per turn (ActivityScaleTests): an agent streaming in bursts flips this every few seconds.
/// </para>
/// </summary>
internal static class ActivityFlow
{
    /// <summary>How long a ring keeps turning after the last sign of life before it holds still.</summary>
    internal static readonly TimeSpan Tail = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Working in the foreground (not resting on background work, not suspended), and a sign of life — output, a hook
    /// of its agent's, or the report that made it working — within <see cref="Tail"/>.
    /// </summary>
    internal static bool IsFlowing(ActivityClassifier.Verdict? verdict, ActivityQuiet.Facts f, DateTime now) =>
        verdict is { State: ActivityClassifier.Working, InBackground: false }
        && !f.Suspended
        && ActivityQuiet.LastSign(verdict, f) is { } last
        && now - last < Tail;
}
