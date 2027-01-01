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
