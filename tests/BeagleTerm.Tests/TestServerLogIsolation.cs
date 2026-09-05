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

    /// <summary>A file this host will never be writing to any more is stale after this.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    private static string? _ownLogPath;

    [ModuleInitializer]
    internal static void Redirect()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PathOverrideEnvVar)))
            return;

        var dir = Path.Combine(Path.GetTempPath(), "beagle-test-server-log");
        Directory.CreateDirectory(dir);
        SweepStale(dir);
        _ownLogPath = Path.Combine(dir, $"server-{Environment.ProcessId}.log");
        Environment.SetEnvironmentVariable(PathOverrideEnvVar, _ownLogPath);

        // Several hosts per gate, one file each, and nothing deleted them — green runs included.
        // The file is only evidence while the host is alive (a failing run's evidence is the TRX
        // under test-results/, not this), so it goes with the host.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteOwn();
    }

    private static void DeleteOwn()
    {
        if (_ownLogPath is null) return;
        try { File.Delete(_ownLogPath); }
        catch (IOException) { /* still held by the logger's stream on this platform; the sweep gets it */ }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Removes files left by hosts that died without running ProcessExit (a crashed or killed
    /// test host). Age-based rather than pid-based: a pid is recycled, a day-old log is not
    /// being written by anything this run cares about.
    /// </summary>
    private static void SweepStale(string dir)
    {
        var cutoff = DateTime.UtcNow - StaleAfter;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "server-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
