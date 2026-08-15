using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Covers cross-namespace daemon discovery.
///
/// The runtime namespace is <c>{TEMP}/beagle-term-{UID|UserName}</c>. An isolated E2E backend
/// sets <c>UID</c> to separate itself, so a namespace-local stop reported "No running local
/// session daemon" while a stale daemon was live and serving requests with pre-rebuild code.
/// It then presented as a code regression — that is the failure these lock down.
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public class LocalServerDiscoveryNamespaceTests : IDisposable
{
    private readonly string? _priorUid;
    private readonly string? _priorXdg;
    private readonly List<string> _createdDirs = [];

    public LocalServerDiscoveryNamespaceTests()
    {
        _priorUid = Environment.GetEnvironmentVariable("UID");
        _priorXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        // XDG would short-circuit the temp-sibling scan these tests exercise.
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("UID", _priorUid);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _priorXdg);
        foreach (var dir in _createdDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>Writes a discovery entry into a namespace, pointing at the given pid.</summary>
    private string WriteEntry(string uid, int pid)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "local-server.info"),
            $"{Path.Combine(dir, "session-server.sock")}\n{pid}");
        return dir;
    }

    private static string UniqueUid() => $"test-{Guid.NewGuid():N}"[..16];

    [Fact]
    public void FindAll_SeesADaemonInADifferentNamespace()
    {
        // The exact shape of the trap: current namespace is A, the live daemon is in B.
        var uidA = UniqueUid();
        var uidB = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uidA);

        // This test process is a convenient "live pid" that is genuinely ours.
        var dirB = WriteEntry(uidB, Environment.ProcessId);

        var found = LocalServerDiscovery.FindAll();

        Assert.Contains(found, d =>
            string.Equals(d.Namespace, dirB, StringComparison.OrdinalIgnoreCase)
            && d.Endpoint.Pid == Environment.ProcessId);
    }

    [Fact]
    public void ReadLive_DoesNotSeeADaemonInADifferentNamespace()
    {
        // Documents the old behaviour that made the trap possible, so the contrast with
        // FindAll above is explicit rather than implied.
        var uidA = UniqueUid();
        var uidB = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uidA);

        WriteEntry(uidB, Environment.ProcessId);

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void FindAll_IgnoresStaleEntriesWhoseProcessIsGone()
    {
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        // A pid that cannot be running: allocate one and let it exit.
        using var doomed = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "-c 'exit 0'",
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
        doomed.WaitForExit();

        var dir = WriteEntry(uid, doomed.Id);

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_IgnoresMalformedEntries()
    {
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "local-server.info"), "garbage-with-no-pid");

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_ToleratesNamespaceDirsWithNoDiscoveryFile()
    {
        // Left behind by a daemon that shut down cleanly. Must not throw or be reported.
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);

        var found = LocalServerDiscovery.FindAll();
        Assert.DoesNotContain(found,
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StopAll_ReturnsEmptyWhenNothingIsRunning()
    {
        Environment.SetEnvironmentVariable("UID", UniqueUid());

        // Must not throw even when sibling namespaces exist that are not ours to touch.
        Assert.NotNull(LocalServerDiscovery.StopAll());
    }
}
