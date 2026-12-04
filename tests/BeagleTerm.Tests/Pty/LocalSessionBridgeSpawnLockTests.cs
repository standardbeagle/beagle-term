using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The spawn guard serialises "probe for a daemon, then spawn one" across concurrently launching
/// GUIs. Two properties matter: a HELD lock is waited for (that is the guard working), and a lock
/// that cannot work here is given up on at once rather than after the whole wait budget.
/// </summary>
public class LocalSessionBridgeSpawnLockTests
{
    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(FileNotFoundException), false)]
    [InlineData(typeof(DirectoryNotFoundException), false)]
    [InlineData(typeof(PathTooLongException), false)]
    [InlineData(typeof(UnauthorizedAccessException), false)]
    [InlineData(typeof(InvalidOperationException), false)]
    public void IsSpawnLockContention_RetriesOnlyABusyLock(Type exceptionType, bool expected)
    {
        // A sharing violation (Windows) or a failed non-blocking flock (Unix) both surface as a
        // plain IOException: another launcher is in the critical section, so waiting is right.
        // The path-shaped subtypes and UnauthorizedAccessException describe a runtime directory
        // that will look exactly the same in 20 seconds.
        var ex = (Exception)Activator.CreateInstance(exceptionType)!;

        Assert.Equal(expected, LocalSessionBridge.IsSpawnLockContention(ex));
    }

    [Fact]
    public async Task HeldLock_IsWaitedFor_AndReleasingLeavesAReusableFileBehind()
    {
        var dir = Path.Combine(Path.GetTempPath(), "beagle-spawnlock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session-server.spawn.lock");
        try
        {
            using (var holder = await LocalSessionBridge.AcquireSpawnLockAsync(path, (int)TestTimeouts.Hang.TotalMilliseconds, CancellationToken.None))
            {
                Assert.NotNull(holder);

                // A second launcher waits for the holder; past its budget it proceeds unguarded.
                var sw = Stopwatch.StartNew();
                var waiter = await LocalSessionBridge.AcquireSpawnLockAsync(path, 300, CancellationToken.None);
                Assert.Null(waiter);
                Assert.True(sw.ElapsedMilliseconds >= 250,
                    $"a held lock must be waited for; gave up after {sw.ElapsedMilliseconds}ms");
            }

            // No DeleteOnClose: the name survives the holder, so the next launcher locks the SAME
            // inode rather than racing a fresh one (see AcquireSpawnLockAsync remarks).
            Assert.True(File.Exists(path));

            using var next = await LocalSessionBridge.AcquireSpawnLockAsync(path, (int)TestTimeouts.Hang.TotalMilliseconds, CancellationToken.None);
            Assert.NotNull(next);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task NonRetryableFailure_FallsToUnguardedImmediately()
    {
        // A missing runtime directory used to be retried every 100ms for the full 20s budget
        // before yielding the same null.
        var path = Path.Combine(Path.GetTempPath(),
            "beagle-spawnlock-missing-" + Guid.NewGuid().ToString("N"), "session-server.spawn.lock");

        // The outcome is the proof: the wait budget is far past the hang bound, so an
        // implementation that retried would consume it and fail on the hang bound's
        // TimeoutException. How fast it fell through is a budget, reported when over.
        var sw = Stopwatch.StartNew();
        var stream = await LocalSessionBridge.AcquireSpawnLockAsync(path, 600_000, CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Null(stream);
        PerfBudget.Check("a non-retryable spawn-lock open failure falling through", sw.Elapsed, TimeSpan.FromSeconds(2));
    }
}
