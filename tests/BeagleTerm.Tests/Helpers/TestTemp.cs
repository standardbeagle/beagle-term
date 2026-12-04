using System.Diagnostics;
using System.Text.Json;

namespace BeagleTerm.Tests;

/// <summary>
/// Where the suite's own throwaway files go: the run's temp root, never the bare temp directory.
///
/// <para>
/// <c>scripts/run-tests.ps1</c> creates <c>&lt;temp&gt;/beagle-run-&lt;runId&gt;/</c> for each run,
/// passes it as <c>BEAGLE_TEST_TEMP_ROOT</c>, and removes it when the run ends, pass or fail. A test
/// host started some other way (a raw <c>dotnet test</c>, an IDE) makes its own
/// <c>beagle-run-testhost-&lt;pid&gt;</c> with the same <c>owner.json</c> (pid, process start time,
/// machine), removes it at exit, and the next wrapped run's sweep removes it if that exit never ran.
/// Before this, <see cref="TempStore"/> alone left ~500 <c>beagle-test-*.db</c> files per day on a
/// Windows box, which does not empty its temp directory on its own.
/// </para>
///
/// <para>
/// TEMP itself is not redirected: socket paths and local daemon discovery are derived from it, and
/// a daemon a test starts must be findable where every other process looks.
/// </para>
/// </summary>
internal static class TestTemp
{
    internal const string RootEnvVar = "BEAGLE_TEST_TEMP_ROOT";

    private static readonly Lazy<string> RootValue = new(Resolve);

    /// <summary>The directory new temp files and directories go in.</summary>
    public static string Root => RootValue.Value;

    /// <summary>A path under <see cref="Root"/> that does not exist yet.</summary>
    public static string NewPath(string prefix, string extension = "")
        => Path.Combine(Root, $"{prefix}{Guid.NewGuid():N}{extension}");

    /// <summary>A new, empty directory under <see cref="Root"/>.</summary>
    public static DirectoryInfo CreateSubdirectory(string prefix) => Directory.CreateDirectory(NewPath(prefix));

    private static string Resolve()
    {
        var given = Environment.GetEnvironmentVariable(RootEnvVar);
        if (!string.IsNullOrWhiteSpace(given) && Directory.Exists(given)) return given;

        try
        {
            var root = Path.Combine(Path.GetTempPath(), $"beagle-run-testhost-{Environment.ProcessId}");
            Directory.CreateDirectory(root);
            using var self = Process.GetCurrentProcess();
            File.WriteAllText(Path.Combine(root, "owner.json"), JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                startTicks = self.StartTime.ToUniversalTime().Ticks,
                start = self.StartTime.ToUniversalTime().ToString("o"),
                machine = Environment.MachineName,
                runId = $"testhost-{Environment.ProcessId}",
                kind = "testhost",
                createdAt = DateTime.UtcNow.ToString("o"),
            }));
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                // Best effort: a file still open stays, and the next wrapped run's sweep takes it.
                try { Directory.Delete(root, recursive: true); } catch { }
            };
            return root;
        }
        catch
        {
            return Path.GetTempPath();
        }
    }
}
