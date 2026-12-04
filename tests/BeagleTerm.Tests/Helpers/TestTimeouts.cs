namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The one bound a test puts on a wait for an outcome. It exists so a missed message FAILS the test
/// instead of hanging the run (test-hygiene R4). It is not a speed limit: it is far above anything a
/// healthy run takes on the slowest, most loaded runner, so reaching it means the outcome is never
/// coming, never that the machine was slow. It sits under vstest's blame-hang (4m of inactivity), so
/// the test still fails with its own message rather than being killed.
///
/// <para>A test that is ABOUT time controls the clock (<c>FakeTimeProvider</c>,
/// <see cref="CompressedTimeProvider"/>, the production code's test overrides). A test that wants to
/// know whether something got slower reports a <see cref="PerfBudget"/> and does not fail on it.
/// Never a tight per-test number that decides pass or fail (test-hygiene R8).</para>
/// </summary>
internal static class TestTimeouts
{
    /// <summary>Waiting for an outcome: fail only if it is never coming.</summary>
    public static readonly TimeSpan Hang = TimeSpan.FromMinutes(2);

    /// <summary>A token cancelled at <see cref="Hang"/>, for APIs that take a token rather than a timeout.</summary>
    public static CancellationTokenSource HangToken() => new(Hang);
}
