using System.Runtime.CompilerServices;

namespace BeagleTerm.Tests;

/// <summary>
/// Puts every in-process test daemon's state root (<c>new SessionServer(seed)</c>,
/// <c>SessionServer.CreateIsolatedForTests()</c>) under this run's own <see cref="TestTemp.Root"/>.
/// A daemon removes its root on dispose; one a test failed to dispose goes with the run's root when
/// the run ends. The roots used to sit in one <c>$TMPDIR/beagleterm-test-daemon/</c> shared by every
/// run on the machine, and a CI runner's RAM-backed <c>/tmp</c> held 2430 of them (1.3 GB) after two
/// days. A <see cref="ModuleInitializerAttribute"/> runs before any test can make a daemon.
/// </summary>
internal static class TestDaemonStateIsolation
{
    [ModuleInitializer]
    internal static void Redirect() =>
        BeagleTerm.SessionServer.SessionServer.TestStateRootParent = TestTemp.Root;
}
