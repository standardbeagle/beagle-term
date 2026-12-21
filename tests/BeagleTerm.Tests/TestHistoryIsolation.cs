using System.Runtime.CompilerServices;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests;

/// <summary>
/// Redirects the PSReadLine history file for the whole test run.
///
/// <c>SessionManagerInstance.ExecuteAsync</c> appends every executed command to the history file
/// (so ArrowUp recall works — see docs/solutions/…/half-migrated-feature-history-2026-07-26.md).
/// Without this, the many integration tests that drive <c>sm.exec</c>/<c>ps.execute</c> would
/// write their fixture commands (<c>'init'</c>, <c>Set-Location …</c>, probe strings) straight
/// into the developer's real shell history.
///
/// A <see cref="ModuleInitializerAttribute"/> runs once at assembly load, before any test or
/// collection fixture, so the redirect is in place no matter which test executes first. An
/// explicitly-set value (e.g. a test that wants its own path) is respected.
/// </summary>
internal static class TestHistoryIsolation
{
    [ModuleInitializer]
    internal static void Redirect()
    {
        if (!string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable(PowerShellHost.HistoryFileOverrideEnvVar)))
        {
            return;
        }

        // Inside the run's temp root, which goes when the run does: in the bare temp directory one file
        // per test host was left behind for good (about 120 a day in a CI runner's shared /tmp).
        var path = TestTemp.NewPath("beagle-test-history-", ".txt");
        Environment.SetEnvironmentVariable(PowerShellHost.HistoryFileOverrideEnvVar, path);
    }
}
