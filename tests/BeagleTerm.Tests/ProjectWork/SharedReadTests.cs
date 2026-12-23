using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>
/// One read shared by everyone who asks, in the orders tests/Statewalk/models/checked/shared-read-refresh.kdl walks: every read is held
/// open, so a test decides what is asked while it runs.
/// </summary>
public sealed class SharedReadTests
{
    private sealed record Box(string Value);

    private sealed class Reads
    {
        private readonly SemaphoreSlim _began = new(0);
        private readonly Lock _gate = new();
        private readonly List<TaskCompletionSource<Box>> _open = [];
        public List<bool> Refreshes { get; } = [];
        public bool Fresh { get; set; } = true;
        public SharedRead<Box> Shared { get; }

        public Reads() => Shared = new SharedRead<Box>(Read, _ => Fresh);

        private Task<Box> Read(bool refresh)
        {
            var tcs = new TaskCompletionSource<Box>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) { _open.Add(tcs); Refreshes.Add(refresh); }
            _began.Release();
            return tcs.Task;
        }

        public async Task Began() => Assert.True(await _began.WaitAsync(TestTimeouts.Hang), "no read began");
        public int Count { get { lock (_gate) return _open.Count; } }
        public TaskCompletionSource<Box> this[int i] { get { lock (_gate) return _open[i]; } }
    }

    private static async Task<string> Of(Task<Box> t) => (await t.WaitAsync(TestTimeouts.Hang)).Value;

    [Fact]
    public async Task ARefreshDuringARead_IsAnsweredByTheReadAfterIt_AndRefreshesShareThatOne()
    {
        var reads = new Reads();
        var first = reads.Shared.GetAsync(false, default);
        await reads.Began();
        var refresh = reads.Shared.GetAsync(true, default);
        var another = reads.Shared.GetAsync(true, default);
        var plain = reads.Shared.GetAsync(false, default);

        Assert.Equal(1, reads.Count); // one at a time
        reads[0].SetResult(new("before"));
        Assert.Equal("before", await Of(first));
        Assert.Equal("before", await Of(plain));
        await reads.Began();
        Assert.False(refresh.IsCompleted);
        reads[1].SetResult(new("after"));

        Assert.Equal("after", await Of(refresh));
        Assert.Equal("after", await Of(another));
        Assert.Equal("after", await Of(reads.Shared.GetAsync(false, default)));
        Assert.Equal([false, true], reads.Refreshes);
    }

    [Fact]
    public async Task ARefreshDuringTheReadARefreshStarted_GetsAThird()
    {
        var reads = new Reads();
        var first = reads.Shared.GetAsync(true, default);
        await reads.Began();
        var second = reads.Shared.GetAsync(true, default);
        reads[0].SetResult(new("1"));
        await reads.Began();
        var third = reads.Shared.GetAsync(true, default);
        reads[1].SetResult(new("2"));
        await reads.Began();
        reads[2].SetResult(new("3"));
        Assert.Equal(["1", "2", "3"], [await Of(first), await Of(second), await Of(third)]);
    }

    [Fact]
    public async Task WhoeverLeaves_DoesNotEndTheReadForTheOthers()
    {
        var reads = new Reads();
        using var left = new CancellationTokenSource();
        var leaver = reads.Shared.GetAsync(false, left.Token);
        await reads.Began();
        var stays = reads.Shared.GetAsync(false, default);
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaver.WaitAsync(TestTimeouts.Hang));
        reads[0].SetResult(new("read"));
        Assert.Equal("read", await Of(stays));
    }

    [Fact]
    public async Task AFailedRead_FailsItsOwnAskersOnly_AndTheNextAskReadsAgain()
    {
        var reads = new Reads();
        var first = reads.Shared.GetAsync(false, default);
        await reads.Began();
        var refresh = reads.Shared.GetAsync(true, default);
        reads[0].SetException(new IOException("gone"));
        await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TestTimeouts.Hang));
        await reads.Began();
        reads[1].SetException(new IOException("gone"));
        await Assert.ThrowsAsync<IOException>(() => refresh.WaitAsync(TestTimeouts.Hang));

        var again = reads.Shared.GetAsync(false, default);
        await reads.Began();
        reads[2].SetResult(new("back"));
        Assert.Equal("back", await Of(again));
        reads.Fresh = false;
        var stale = reads.Shared.GetAsync(false, default);
        await reads.Began();
        reads[3].SetResult(new("newer"));
        Assert.Equal("newer", await Of(stale));
    }
}
