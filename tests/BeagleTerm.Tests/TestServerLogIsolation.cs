using System.Runtime.CompilerServices;

namespace BeagleTerm.Tests;

/// <summary>
/// Redirects the session-server daemon log for the whole test run.
///
/// <c>ServerLog</c> is a static logger that opens its file on first use and writes a
/// "=== session-server started ===" banner. Every test that touched a <c>SessionServer</c>,
/// a <c>ManagedSession</c> or a handler therefore appended that banner to the developer's REAL
/// <c>~/.beagle-term/server.log</c> and held the file open for the rest of the run — which is
/// also what made rotation of that file fail while tests ran.
///
/// A <see cref="ModuleInitializerAttribute"/> runs at assembly load, before any test, so the
/// override is in place no matter which test first touches the logger. An explicitly-set value
/// is respected. The variable name is duplicated rather than referenced so this file has no
/// dependency on the SessionServer assembly's internals being loaded first.
/// </summary>
internal static class TestServerLogIsolation
{
    internal const string PathOverrideEnvVar = "BEAGLE_SERVER_LOG";

    /// <summary>
    /// The file, in a directory of this test host's own under <see cref="TestTemp.Root"/>, which
    /// goes when the run ends (or, for a host started outside the wrapper, when it exits; a host
    /// killed outright leaves it to the next run's sweep). It used to be <c>server-&lt;pid&gt;.log</c>
    /// in one <c>%TEMP%\beagle-test-server-log</c> shared by every host on the machine, with an
    /// age sweep of the others' files in it. The file is only evidence while the host is alive (a
    /// failing run's evidence is the TRX under test-results/), and the daemons a test starts inherit
    /// the variable, so they write here too.
    /// </summary>
    [ModuleInitializer]
    internal static void Redirect()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PathOverrideEnvVar)))
            return;

        var dir = TestTemp.CreateSubdirectory("server-log-").FullName;
        Environment.SetEnvironmentVariable(PathOverrideEnvVar, Path.Combine(dir, "server.log"));
    }
}
