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
///
/// <para>
/// The directory is this test host's own, under <see cref="TestTemp.Root"/>. It used to be one
/// <c>%TEMP%\beagle-test-debug-log</c> for every host on the machine, which the logger prunes as
/// one set (the newest ten, then a week under 64 MB): hosts side by side (the suite in batches, two
/// worktrees) pruned each other's files, and every host's log stayed there for a week. The run's
/// temp root goes when the run ends; a host killed outright leaves it to the next run's sweep.
/// </para>
/// </summary>
internal static class TestDebugLogIsolation
{
    internal const string DirectoryOverrideEnvVar = "BEAGLE_DEBUG_LOG_DIR";

    /// <summary>Where this test host's GUI debug logs go: a directory no other host writes, pruned by the logger itself.</summary>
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

        Directory = TestTemp.CreateSubdirectory("debug-log-").FullName;
        Environment.SetEnvironmentVariable(DirectoryOverrideEnvVar, Directory);
    }
}
