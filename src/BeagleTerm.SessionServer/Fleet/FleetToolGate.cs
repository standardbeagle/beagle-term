namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The one door from the daemon to a fleet tool's process: tman, fleet-run, and the ssh or wsl that reaches them on another
/// machine. Every place that starts one (<see cref="TmanExec.RunProcessAsync"/>, <see cref="ProcessHoldLauncher"/>, the
/// poller's <c>tman watch</c>) asks it first.
/// <para>
/// The test assembly closes it before any test runs, so no test can reach a real runner, whatever transport it wires in: a
/// test runs on a fleet runner, and a <c>tman kill</c> there would end somebody's run. A refused start is answered as a
/// tool that could not be started, and counted.
/// </para>
/// </summary>
internal static class FleetToolGate
{
    internal const string Refused = "fleet tools are not started in tests";
    private static volatile bool _closed;
    private static int _refusals;

    /// <summary>For the test assembly's module initializer only; it cannot be opened again.</summary>
    internal static void CloseForTests() => _closed = true;

    internal static bool IsClosed => _closed;

    /// <summary>How many starts were refused.</summary>
    internal static int Refusals => Volatile.Read(ref _refusals);

    /// <summary>Whether <paramref name="file"/> may be started now with <paramref name="args"/> (named in the log when it may not).</summary>
    internal static bool Allows(string file, IReadOnlyList<string> args)
    {
        if (!_closed) return true;
        Interlocked.Increment(ref _refusals);
        var line = string.Join(' ', args);
        ServerLog.Log($"fleet: refused to start in a test: {Path.GetFileName(file)} {(line.Length > 200 ? line[..200] : line)}");
        return false;
    }
}
