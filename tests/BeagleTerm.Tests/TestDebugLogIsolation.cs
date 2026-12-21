using System.Runtime.CompilerServices;

namespace BeagleTerm.Tests;

/// <summary>
/// Redirects the GUI's <c>DiagnosticLog</c> for the whole test run, as
/// <see cref="TestServerLogIsolation"/> does for the daemon's log.
///
/// <para>
/// <c>DiagnosticLog</c> is a static logger that creates <c>debug-&lt;stamp&gt;-&lt;pid&gt;.log</c>
/// on first use and prunes all but the newest ten. Every test that reached it — any handler, any
/// transport — wrote a file into the user's REAL <c>%APPDATA%\BeagleTerm</c>, from every agent
/// worktree's test host, and those files then pushed the app's own logs out of the retention
/// window. A <see cref="ModuleInitializerAttribute"/> runs before any test (and is exempt from the
/// R1 hygiene rule for that reason); an explicitly-set value is respected. The variable name is
/// duplicated rather than referenced so nothing here forces the logger's static constructor.
/// </para>
/// </summary>
internal static class TestDebugLogIsolation
{
    internal const string DirectoryOverrideEnvVar = "BEAGLE_DEBUG_LOG_DIR";

    /// <summary>Where this run's GUI debug logs go: a directory in the run's private root.</summary>
    internal static string Directory { get; private set; } = string.Empty;

    [ModuleInitializer]
    internal static void Redirect()
    {
        var existing = Environment.GetEnvironmentVariable(DirectoryOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            Directory = existing;
            return;
        }

        // Inside the run's private root, which goes with the run.
        Directory = Path.Combine(TestTemp.Root, "debug-log");
        System.IO.Directory.CreateDirectory(Directory);
        Environment.SetEnvironmentVariable(DirectoryOverrideEnvVar, Directory);
    }
}
