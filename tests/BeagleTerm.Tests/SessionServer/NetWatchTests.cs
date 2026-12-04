using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// net.watch starts a polling loop. The poller table used a side-effectful GetOrAdd factory, so
/// concurrent watches for one client could each start a loop while only one stayed registered,
/// leaving the others running and undisposable.
/// </summary>
public class NetWatchTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task ConcurrentWatches_ForOneClient_StartExactlyOnePoller_AndUnwatchRemovesIt()
    {
        var handler = new NetRpcHandler();
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });

        try
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
            {
                await start.Task.WaitAsync(TestTimeouts.Hang);
                await handler.HandleAsync("net.watch", client,
                    new JsonRpcRequest((long)i + 1, "net.watch", JsonSerializer.SerializeToElement(new { })),
                    CancellationToken.None);
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(calls).WaitAsync(Bound);

            Assert.Equal(1, handler.PollersStartedForTest);
            Assert.Equal(1, handler.PollerCountForTest);

            await handler.HandleAsync("net.unwatch", client,
                new JsonRpcRequest(100L, "net.unwatch", JsonSerializer.SerializeToElement(new { })),
                CancellationToken.None).WaitAsync(Bound);
            Assert.Equal(0, handler.PollerCountForTest);
        }
        finally
        {
            handler.CleanupClient(client.Id);
        }
    }
}
