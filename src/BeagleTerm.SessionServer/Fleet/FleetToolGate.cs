using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The one door from the daemon to a fleet tool's process: tman, fleet-run, and the ssh or wsl that reaches them on another
/// machine. The user's <see cref="FleetFixer"/> goes through it too. Every place that starts one
/// (<see cref="TmanExec.RunProcessAsync"/>, <see cref="ProcessHoldLauncher"/>, the poller's <c>tman watch</c>,
/// <see cref="FleetFixer.Start"/>) asks it first.
/// <para>
/// The test assembly closes it before any test runs, so no test can reach a real runner, whatever transport it wires in: a
/// test runs on a fleet runner, and a <c>tman kill</c> there would end somebody's run. A refused start is answered as a
/// tool that could not be started, and counted.
/// </para>
/// <para>
/// A daemon in its own process is closed by <c>BEAGLE_FLEET_TOOLS=off</c> in its environment, which the test assembly sets
/// for every child it starts. A test that started a real daemon (<c>LocalSessionBridge</c>) used to leave that daemon's
/// fleet poller free to ssh into the machines of the developer's inventory, and the ssh it had in flight when the daemon
/// was stopped outlived the run. The same switch keeps any other daemon off the fleet.
/// </para>
/// </summary>
internal static class FleetToolGate
{
    internal const string Refused = "fleet tools are not started in tests";

    /// <summary>The environment switch that closes the gate in a process: <c>off</c> (any case).</summary>
    internal const string OffVariable = "BEAGLE_FLEET_TOOLS";

    private static volatile bool _closed = SaysOff(Environment.GetEnvironmentVariable(OffVariable));
    private static int _refusals;

    /// <summary>For the test assembly's module initializer only; it cannot be opened again.</summary>
    internal static void CloseForTests() => _closed = true;

    internal static bool IsClosed => _closed;

    /// <summary>Whether a value of <see cref="OffVariable"/> closes the gate.</summary>
    internal static bool SaysOff(string? value) => string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>How many starts were refused.</summary>
    internal static int Refusals => Volatile.Read(ref _refusals);

    /// <summary>Whether <paramref name="file"/> may be started now with <paramref name="args"/> (named in the log when it may not).</summary>
    internal static bool Allows(string file, IReadOnlyList<string> args)
    {
        if (!_closed) return true;
        Interlocked.Increment(ref _refusals);
        ServerLog.Log($"fleet: refused to start in a test: {CommandLog.Name(file, args)}");
        return false;
    }
}
