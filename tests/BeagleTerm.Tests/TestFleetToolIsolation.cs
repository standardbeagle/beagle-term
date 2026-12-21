using System.Runtime.CompilerServices;
using BeagleTerm.SessionServer.Fleet;

namespace BeagleTerm.Tests;

/// <summary>
/// Closes the daemon's door to fleet tools (<see cref="FleetToolGate"/>) before any test runs. The suite runs on fleet
/// runners, where tman is real: a test that wired a production transport into a fleet handler once ran <c>tman kill</c> there.
/// Now no test can start tman, fleet-run or the ssh that reaches them, whatever it wires in; a test fakes the runner instead.
/// The variable carries the same to every daemon a test starts in its own process, which inherits this environment.
/// So does <c>FLEET_MACHINES_FILE</c>, pointed at a file that does not exist: no test and no daemon a test starts reads
/// the developer's machine inventory in <c>~/.config/fleet</c> (<c>FleetInventoryIsolationTests</c>).
/// </summary>
internal static class TestFleetToolIsolation
{
    [ModuleInitializer]
    internal static void Close()
    {
        FleetToolGate.CloseForTests();
        Environment.SetEnvironmentVariable(FleetToolGate.OffVariable, "off");
        Environment.SetEnvironmentVariable("FLEET_MACHINES_FILE", TestTemp.NewPath("fleet-machines-absent-", ".kdl"));
    }
}
