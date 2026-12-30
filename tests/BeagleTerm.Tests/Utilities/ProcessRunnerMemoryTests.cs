using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.ProcessMemory;

public class ProcessRunnerMemoryTests
{
    /// <summary>
    /// The cap says how much a program may write, not how much is reserved for it: with 0.5 MB each for stdout and stderr, the
    /// programs of one test run took 21 GB.
    /// </summary>
    [Fact]
    public async Task StartingAProgram_DoesNotReserveItsOutputCap()
    {
        using var hang = TestTimeouts.HangToken();
        var before = GC.GetAllocatedBytesForCurrentThread();
        // Everything up to the first wait runs on this thread.
        var run = ProcessRunner.RunCappedAsync("git", ["--version"], hang.Token, new ProcessRunner.Options { MaxOutputBytes = 50L * 1024 * 1024 });
        var reserved = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.StartsWith("git version", (await run).Stdout);
        Assert.InRange(reserved, 0, 512 * 1024);
    }
}
