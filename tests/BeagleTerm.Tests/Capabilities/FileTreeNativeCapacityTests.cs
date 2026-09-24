using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public class FileTreeNativeCapacityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutReleasesDispatchButRetainsSharedNativeCapacityUntilWorkEnds(bool fault)
    {
        using var nativeSlots = new SemaphoreSlim(1, 1);
        using var handler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromMilliseconds(50));
        using var reconnectedHandler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromSeconds(30));
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new ClientDispatchScheduler(_ => { });

        await scheduler.RunAsync(null, () => handler.OffloadAndRespond(client, 1, CancellationToken.None, _ =>
        {
            started.SetResult();
            release.Wait();
            if (fault) throw new IOException("native failure after timeout");
            return new { found = false };
        }), CancellationToken.None, () =>
        {
            dispatchFinished.SetResult();
            return ValueTask.CompletedTask;
        });

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatchFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, nativeSlots.CurrentCount);
            Assert.False(handler.WaitForInFlightAsync().IsCompleted);
            using (var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())))
            {
                Assert.Equal(1, reply.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("Filesystem operation timed out",
                    reply.RootElement.GetProperty("error").GetProperty("message").GetString());
            }

            output.SetLength(0);
            var nativeRan = false;
            await reconnectedHandler.OffloadAndRespond(client, 2, CancellationToken.None, _ =>
            {
                nativeRan = true;
                return new { found = false };
            }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(nativeRan);
            using (var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())))
            {
                Assert.Equal(2, reply.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("Filesystem operation capacity reached",
                    reply.RootElement.GetProperty("error").GetProperty("message").GetString());
            }

            // All general slots are reusable even though the native call is still stuck.
            var controlRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                for (var i = 0; i < ClientDispatchScheduler.MaxOutstanding; i++)
                    await scheduler.RunAsync(null, () => controlRelease.Task, CancellationToken.None);
            }
            finally { controlRelease.TrySetResult(); }
            await scheduler.DrainAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await handler.WaitForInFlightAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, nativeSlots.CurrentCount);
        output.SetLength(0);
        await reconnectedHandler.OffloadAndRespond(client, 3, CancellationToken.None,
            _ => new { found = true }).WaitAsync(TimeSpan.FromSeconds(5));
        using var recoveredReply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()));
        Assert.True(recoveredReply.RootElement.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.Equal(1, nativeSlots.CurrentCount);
    }
}
