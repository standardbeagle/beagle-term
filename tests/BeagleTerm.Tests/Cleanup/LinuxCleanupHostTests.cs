using System.Diagnostics;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>What the real host sees of this very process.</summary>
public sealed class LinuxCleanupHostTests
{
    [SkippableFact]
    public void AnOpenFile_AWorkingFolder_AndAnEndedProcess()
    {
        Skip.IfNot(LinuxCleanupHost.Create() is not null, "Linux with /proc only");
        using var dir = TestTempDir.Create("cleanup-host");
        var host = LinuxCleanupHost.Create()!;
        Assert.False(host.Open().Holds(dir));
        using (File.Create(dir.File("open")))
        {
            Assert.True(host.Open().Holds(dir));
            Assert.True(host.Open().Holds(dir.File("open")));
        }
        Assert.False(host.Open().Holds(dir));
        Assert.NotNull(host.Process(Environment.ProcessId)?.UtcTicks);
        Assert.Null(host.Process(int.MaxValue));
        Assert.InRange(host.FullPercent(dir)!.Value, 0, 100);
    }

    [SkippableFact]
    public void AFileOpenByAnotherPath_IsOpen()
    {
        Skip.IfNot(LinuxCleanupHost.Create() is not null, "Linux with /proc only");
        using var dir = TestTempDir.Create("cleanup-host");
        var (one, two, other) = (dir.File("one"), dir.File("two"), dir.File("other"));
        File.WriteAllText(one, "");
        File.WriteAllText(other, "");
        FileFacts.Link(one, two);
        using (File.OpenRead(two))
        {
            var open = LinuxCleanupHost.Create()!.Open();
            Assert.True(open.Holds(one));
            Assert.False(open.Holds(other));
        }
        Assert.False(LinuxCleanupHost.Create()!.Open().Holds(one));
    }

    /// <summary>A real bind mount, in a mount namespace of the child's own, where no root is needed. Its files are seen through /proc.</summary>
    [SkippableFact]
    public async Task AFileOpenThroughABindMount_IsOpen_AndTheMountIsTheSameFolder()
    {
        Skip.IfNot(LinuxCleanupHost.Create() is not null, "Linux with /proc only");
        using var dir = TestTempDir.Create("cleanup-mount");
        var (shared, account) = (Directory.CreateDirectory(dir.File("shared")).FullName, Directory.CreateDirectory(dir.File("account")).FullName);
        var transcript = Path.Combine(shared, "t.jsonl");
        File.WriteAllText(transcript, "");
        using var child = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("unshare"),
            ["--user", "--map-root-user", "--mount", "sh", "-c", "mount --bind \"$1\" \"$2\" && exec 3<\"$2/t.jsonl\" && echo ready && read -r _", "sh", shared, account])
            { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var said = await child.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            Skip.If(said != "ready", "this machine lets nobody but root make a mount");
            var mounted = $"/proc/{child.Id}/root{account}";
            Assert.Equal(FileFacts.Of(shared, follow: true)!.Value.Identity, FileFacts.Of(mounted, follow: true)!.Value.Identity);
            Assert.NotEqual(FileFacts.Of(shared)!.Value.Identity, FileFacts.Of(account)!.Value.Identity); // the folder beneath, here
            Assert.True(LinuxCleanupHost.Create()!.Open().Holds(transcript));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        }
    }

    [Fact]
    public void Holds_IsByWholeNames()
    {
        var open = new OpenFiles(["/work/a/b", "/work/ab", "/work/a-b"], new HashSet<ulong>());
        Assert.True(open.Holds("/work/a"));
        Assert.True(open.Holds("/work/a/b"));
        Assert.True(open.Holds("/work"));
        Assert.False(open.Holds("/work/a/b/c"));
        Assert.False(open.Holds("/work/b"));
        Assert.False(open.Holds("/wor"));
    }
}
