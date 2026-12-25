using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="ReadLine{T}"/>: one place is read once at a time, and one that hangs keeps nobody else waiting. Things are written "place/thing".</summary>
public sealed class ReadLineTests : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new();
    private readonly Lock _gate = new();
    private readonly List<string> _began = [];
    private readonly SemaphoreSlim _begins = new(0);
    /// <summary>What a read waits for, whatever its token says; the others end at once.</summary>
    private readonly Dictionary<string, TaskCompletionSource> _held = [];
    private readonly ReadLine<string> _line;

    public ReadLineTests() => _line = new ReadLine<string>(2, Limit, _time, ReadAsync, what => what.Split('/')[0]);

    public async ValueTask DisposeAsync()
    {
        foreach (var held in _held.Values) held.TrySetResult();
        await _line.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
    }

    private Task ReadAsync(string what, ReadLine<string>.Turn turn, CancellationToken ct)
    {
        lock (_gate) _began.Add(what);
        _begins.Release();
        return _held.TryGetValue(what, out var held) ? held.Task : Task.CompletedTask;
    }

    private void Hold(string what) => _held[what] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Ask(params string[] things) => _line.Ask(things.Select(t => (t, false)));
    private string[] Began { get { lock (_gate) return [.. _began]; } }
    private async Task Begins(int reads) { for (; reads > 0; reads--) Assert.True(await _begins.WaitAsync(TestTimeouts.Hang)); }

    [Fact]
    public async Task OnePlace_HoldsOneReader_AndTheOthersGoOnBesideIt()
    {
        Hold("slow/1");
        Ask("slow/1", "slow/2", "a/1", "b/1", "c/1");
        await Begins(4);
        Assert.Equal(["a/1", "b/1", "c/1", "slow/1"], Began.Order());
        Assert.True(_line.IsComing("slow/2"));

        _held["slow/1"].SetResult();
        await Begins(1);
        Assert.Equal("slow/2", Began[^1]);
    }

    [Fact]
    public async Task AReadThatHangs_IsGivenUp_AndItsPlaceIsLeftAloneUntilItEnds()
    {
        Hold("gone/1");
        Ask("gone/1", "gone/2");
        await Begins(1);
        _time.Advance(Limit);
        await _line.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.False(_line.IsComing("gone/1") || _line.IsComing("gone/2"));

        _line.Ask([("gone/1", false), ("gone/2", false), ("a/1", false)], refresh: true);
        Assert.False(_line.IsComing("gone/1") || _line.IsComing("gone/2"));
        await Begins(1);
        Assert.Equal(["gone/1", "a/1"], Began);

        _held["gone/1"].SetResult();
        using var hang = TestTimeouts.HangToken();
        while (!Began.Contains("gone/2"))
        {
            Ask("gone/2");
            await Task.Delay(5, hang.Token);
        }
    }

    [Fact]
    public async Task OnceDisposed_NothingInLineIsStarted_AndNobodyWaitsForWhatHangs()
    {
        Hold("gone/1");
        Ask("gone/1", "gone/2");
        await Begins(1);
        await _line.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        Ask("a/1");
        Assert.Equal(["gone/1"], Began);
        Assert.False(_line.IsComing("a/1"));
    }
}
