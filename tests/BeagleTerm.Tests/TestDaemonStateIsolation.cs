using System.Runtime.CompilerServices;

namespace BeagleTerm.Tests;

/// <summary>
/// Puts every in-process test daemon's state root (<c>new SessionServer(seed)</c>,
/// <c>SessionServer.CreateIsolatedForTests()</c>) under this run's own <see cref="TestTemp.Root"/>.
/// A daemon removes its root on dispose; one a test failed to dispose goes with the run's root when
/// the run ends. The roots used to sit in one <c>$TMPDIR/beagleterm-test-daemon/</c> shared by every
/// run on the machine, and a CI runner's RAM-backed <c>/tmp</c> held 2430 of them (1.3 GB) after two
/// days. A <see cref="ModuleInitializerAttribute"/> runs before any test can make a daemon.
///
/// <para>Their sockets go in one <see cref="ShortSocketDir"/> of this test host, removed when it exits. A host that
/// is killed, or that vstest does not wait for, leaves the directory to the next host's sweep. They used to be bound
/// in the user's shared socket directory, where each daemon left its <c>&lt;socket&gt;.bind</c> lock file for good: one
/// build machine held about 19,500.</para>
/// </summary>
internal static class TestDaemonStateIsolation
{
    /// <summary>The directory this test host's daemons bind their sockets in.</summary>
    internal static string SocketRoot { get; private set; } = "";

    [ModuleInitializer]
    internal static void Redirect()
    {
        BeagleTerm.SessionServer.SessionServer.TestStateRootParent = TestTemp.Root;
        // Run from an agent's terminal, this names a real Claude account, whose settings a start would change.
        Environment.SetEnvironmentVariable(BeagleTerm.SessionServer.ClaudeConversationAccount.Variable, null);

        var sockets = ShortSocketDir.Create("daemons");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => sockets.Dispose();
        SocketRoot = sockets.Path;
        BeagleTerm.SessionServer.SessionServer.TestSocketRoot = sockets.Path;
    }
}
