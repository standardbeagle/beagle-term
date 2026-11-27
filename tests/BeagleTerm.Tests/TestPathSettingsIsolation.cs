using System.Runtime.CompilerServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.Tests;

/// <summary>
/// Points <see cref="PathSettings"/> at a settings file that does not exist, for the whole run, and
/// clears the location variables a developer's shell might carry. Without this a developer's own
/// <c>~/.config/beagleterm/paths.conf</c> (a short <c>runtime</c> for a long TEMP, a moved
/// <c>data</c>) would silently change where every socket, database and log in the suite goes —
/// a test green on one machine and red on the next for a reason no test names.
/// Tests that exercise the settings use <see cref="PathSettings.Resolve"/> with explicit inputs.
/// </summary>
internal static class TestPathSettingsIsolation
{
    [ModuleInitializer]
    internal static void Isolate()
    {
        Environment.SetEnvironmentVariable(PathSettings.FileVariable,
            Path.Combine(Path.GetTempPath(), $"beagle-test-no-paths-{Environment.ProcessId}.conf"));
        foreach (var info in PathSettings.All)
        {
            // The two exact variables predate paths.conf and the other isolations set them on
            // purpose (history, transcripts); only the new roots are cleared.
            if (info.ExactVariable) continue;
            Environment.SetEnvironmentVariable(info.Variable, null);
        }
    }
}
