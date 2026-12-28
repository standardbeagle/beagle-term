using System.Runtime.CompilerServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.Tests;

/// <summary>
/// Points <see cref="PathSettings"/> at a settings file that does not exist, for the whole run, and
/// points every location variable a developer's shell might carry at the run's own private root
/// (<see cref="TestTemp.Root"/>), runtime excepted. Without this a developer's own
/// <c>~/.config/beagleterm/paths.conf</c> (a short <c>runtime</c> for a long TEMP, a moved
/// <c>data</c>) would silently change where every socket, database and log in the suite goes —
/// a test green on one machine and red on the next for a reason no test names.
/// Tests that exercise the settings use <see cref="PathSettings.Resolve"/> with explicit inputs.
/// </summary>
internal static class TestPathSettingsIsolation
{
    /// <summary>The settings a test host points at its own run root: everything but runtime (see below) and the two exact files.</summary>
    internal static readonly PathSetting[] Redirected =
        [PathSetting.Data, PathSetting.State, PathSetting.Logs, PathSetting.Crash, PathSetting.Plugins, PathSetting.Screens];

    /// <summary>
    /// The settings of a machine that configures nothing: what a test pinning the DEFAULT locations asks,
    /// since this test host itself configures them (below).
    /// </summary>
    internal static PathSettings Unconfigured(string? home = null) => PathSettings.Resolve(_ => null, null, null,
        home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    [ModuleInitializer]
    internal static void Isolate()
    {
        // A file that does not exist, inside the run's own root: no paths.conf steers the run.
        Environment.SetEnvironmentVariable(PathSettings.FileVariable, TestTemp.NewPath("no-paths-", ".conf"));
        var app = TestTemp.NewPath("app-");
        foreach (var info in PathSettings.All)
        {
            // The two exact variables predate paths.conf and the other isolations set them on
            // purpose (history, transcripts); only the new roots are touched.
            if (info.ExactVariable) continue;
            // Every location the product computes for itself goes under the run's private root, the way a
            // user moves them (BEAGLE_*_DIR), so a test reaches its files through BeagleTermPaths and never
            // the developer's real ~/.config or %APPDATA%. Runtime stays the default: it holds sockets, a
            // configured runtime root is never fallen back from (sun_path), and a daemon a test starts must
            // be discoverable where every other process looks.
            Environment.SetEnvironmentVariable(info.Variable,
                Redirected.Contains(info.Setting) ? Path.Combine(app, info.Key) : null);
        }
    }
}
