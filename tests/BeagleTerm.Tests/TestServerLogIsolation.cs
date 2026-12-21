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

    [ModuleInitializer]
    internal static void Redirect()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PathOverrideEnvVar)))
            return;

        // Inside the run's private root, which goes with the run (and a killed host's with the next
        // host's sweep): it used to be a fixed directory in the shared temp directory, one file per host,
        // with an age sweep of its own.
        Environment.SetEnvironmentVariable(PathOverrideEnvVar, Path.Combine(TestTemp.Root, "server.log"));
    }
}
