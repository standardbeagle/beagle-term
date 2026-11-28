using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>F015 / F048: admission is bounded in bytes, and size limits apply to the serialized UTF-8.</summary>
public sealed class TranscriptByteBudgetTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "transcripts-bytes-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static async Task<(ManualResetEventSlim entered, ManualResetEventSlim release)> StallWriterAsync(TranscriptStore store)
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "k", h =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return h;
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Task.CompletedTask;
        return (entered, release);
    }

    [Fact]
    public async Task StalledWriter_AppendsBeyondByteBudget_AreDroppedAndCounted_ControlsStillAdmitted()
    {
        await using var store = new TranscriptStore(_root, maxQueuedAppendBytes: 1000, maxQueuedControlBytes: 100_000);
        store.Begin("console", "k", new TranscriptHeader());
        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var (entered, release) = await StallWriterAsync(store);
        using var _e = entered;
        using var _r = release;
        try
        {
            var line = new string('x', 399); // 400 bytes serialized
            store.Append("console", "k", line);
            store.Append("console", "k", line);
            store.Append("console", "k", line); // 1200 > 1000
            Assert.Equal(1, store.DroppedWrites);
            Assert.Equal(800, store.QueuedAppendBytes);

            // A control is not starved by the saturated append budget.
            var flush = store.FlushAsync();
            store.Delete("console", "other");
            release.Set();
            await flush.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); }

        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, store.QueuedAppendBytes);
        Assert.Equal(2, (await store.LoadAsync("console", "k"))!.Lines.Count);
    }

    [Fact]
    public async Task MultibyteLine_OverLimitInBytes_IsDropped_EvenWhenShortInChars()
    {
        await using var store = new TranscriptStore(_root);
        store.Begin("console", "k", new TranscriptHeader());
        // 1.5M chars of 3-byte codepoints = 4.5MB UTF-8, under MaxLineBytes in chars.
        store.Append("console", "k", new string('€', 1_500_000));
        store.Append("console", "k", "ok");
        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, store.DroppedWrites);
        Assert.Equal(new[] { "ok" }, (await store.LoadAsync("console", "k"))!.Lines);
    }

    [Fact]
    public async Task ArchiveLeavesRoomForIncomingRecord_LiveFileNeverExceedsCap_NothingLost()
    {
        const long cap = 2048;
        await using var store = new TranscriptStore(_root, maxFileBytes: cap);
        store.Begin("console", "k", new TranscriptHeader());
        for (var i = 0; i < 40; i++) store.Append("console", "k", new string('a', 90) + i);
        store.Append("console", "k", new string('b', 1500)); // needs most of the file
        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var info = new FileInfo(store.PathFor("console", "k"));
        Assert.True(info.Length <= cap, $"file is {info.Length} bytes, cap {cap}");
        var t = await store.LoadAsync("console", "k");
        Assert.EndsWith(new string('b', 1500), t!.Lines[^1]);
        var full = await store.LoadAsync("console", "k", includeArchive: true);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => new string('a', 90) + i).Append(new string('b', 1500)), full!.Lines);
        Assert.Equal(0, store.DroppedWrites);
    }

    [Fact]
    public async Task EscapedLines_AreBudgetedOnWrittenBytes_InRewrite()
    {
        const long cap = 1024;
        await using var store = new TranscriptStore(_root, maxFileBytes: cap);
        // Each line has many backslashes; escaping doubles them, so raw-length budgeting overflows.
        var lines = Enumerable.Range(0, 20).Select(i => new string('\\', 40) + "\n" + i).ToList();
        store.Reset("console", "k", new TranscriptHeader(), lines);
        await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(new FileInfo(store.PathFor("console", "k")).Length <= cap);
        // What does not fit the live file is archived, not dropped.
        Assert.Equal(lines, (await store.LoadAsync("console", "k", includeArchive: true))!.Lines);
    }
}
