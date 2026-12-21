using System.Runtime.CompilerServices;
using BeagleTerm.SessionServer.Fleet;

namespace BeagleTerm.Tests;

/// <summary>
/// Closes the daemon's door to fleet tools (<see cref="FleetToolGate"/>) before any test runs. The suite runs on fleet
/// runners, where tman is real: a test that wired a production transport into a fleet handler once ran <c>tman kill</c> there.
/// Now no test can start tman, fleet-run or the ssh that reaches them, whatever it wires in; a test fakes the runner instead.
/// </summary>
internal static class TestFleetToolIsolation
{
    [ModuleInitializer]
    internal static void Close() => FleetToolGate.CloseForTests();
}
