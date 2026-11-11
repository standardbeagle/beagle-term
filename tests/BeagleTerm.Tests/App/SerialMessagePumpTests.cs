using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class SerialMessagePumpTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DeliversEverythingInOrder_OffThePostingThread()
    {
        var delivered = new List<string>();
        var threads = new HashSet<int>();
        var pump = new SerialMessagePump("test", batch =>
        {
            threads.Add(Environment.CurrentManagedThreadId);
            delivered.AddRange(batch);
        }, maxBatch: 7);

        var expected = Enumerable.Range(0, 500).Select(i => i.ToString()).ToList();
        foreach (var m in expected) Assert.True(pump.Post(m));
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);

        Assert.Equal(expected, delivered);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, threads);
    }

    [Fact]
    public async Task PostDoesNotWaitForADeliveryThatIsBlocked()
    {
        // The UI thread busy: the delivery cannot run. Senders must not park behind it.
        using var release = new ManualResetEventSlim();
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            release.Wait(Bound);
            delivered.AddRange(batch);
        });

        for (var i = 0; i < 100; i++) Assert.True(pump.Post(i.ToString()));
        Assert.Empty(delivered);

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);
        Assert.Equal(100, delivered.Count);
    }

    [Fact]
    public async Task AFailedDelivery_DoesNotStopTheMessagesAfterIt()
    {
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            if (batch.Contains("boom")) throw new InvalidOperationException("delivery failed");
            delivered.AddRange(batch);
        }, maxBatch: 1);

        pump.Post("a");
        pump.Post("boom");
        pump.Post("b");
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);

        Assert.Equal(["a", "b"], delivered);
    }

    [Fact]
    public async Task PostAfterDispose_IsRefused()
    {
        var pump = new SerialMessagePump("test", _ => { });
        pump.Dispose();
        Assert.False(pump.Post("late"));
        await pump.Completion.WaitAsync(Bound);
    }
}
