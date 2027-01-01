using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProcessStop;

/// <summary>
/// How a program is ended at a deadline: by what it writes, and asked to stop before it is killed. The programs and signals are
/// real. The time is not: a test moves it once the program has said that it is up.
/// </summary>
public sealed class ProcessRunnerStopTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("runner-stop");
    private readonly FakeTimeProvider _clock = new();
    private readonly SemaphoreSlim _heard = new(0);
    private readonly TaskCompletionSource _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _endings;

    public void Dispose() => _temp.Dispose();

    private Task<ProcessRunner.BoundedResult> Sh(string script, TimeSpan quiet, bool askToStop = false) =>
        ProcessRunner.RunCappedAsync("sh", ["-c", script], CancellationToken.None, new()
        {
            WorkingDirectory = _temp.Path, NullStandardInput = true, QuietTimeout = quiet, Timeout = TestTimeouts.Hang, AskToStop = askToStop,
            Clock = _clock, Heard = () => _heard.Release(),
            Ending = () => { Interlocked.Increment(ref _endings); _ending.TrySetResult(); },
        });

    private async Task HeardAsync(Task run)
    {
        var heard = _heard.WaitAsync(TestTimeouts.Hang);
        Assert.True(await Task.WhenAny(heard, run) == heard && await heard, "the program was ended, or wrote nothing");
    }

    /// <summary>In steps, as the runner may begin to wait only after one of them.</summary>
    private async Task MoveClockUntilAsync(Task done)
    {
        using var bound = TestTimeouts.HangToken();
        while (!done.IsCompleted)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(done, Task.Delay(10, bound.Token));
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    [SkippableFact]
    public async Task One_that_goes_on_writing_is_not_ended_by_the_quiet_limit()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var run = Sh("for i in 1 2 3 4; do echo $i >&2; while [ ! -e seen$i ]; do sleep 0.01; done; done", TimeSpan.FromSeconds(8));
        for (var i = 1; i <= 4; i++)
        {
            await HeardAsync(run);
            _clock.Advance(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(_temp.File($"seen{i}"), "");
        }
        var r = await run;
        Assert.False(r.TimedOut);
        Assert.Equal(0, r.ExitCode);
    }

    [SkippableFact]
    public async Task One_that_writes_nothing_any_more_is_ended_and_that_is_said_before()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var run = Sh("echo one; sleep 60", TimeSpan.FromSeconds(2));
        await HeardAsync(run);
        await MoveClockUntilAsync(run);
        var r = await run;
        Assert.True(r.TimedOut);
        Assert.Equal("one\n", r.Stdout);
        Assert.Equal(1, _endings);
    }

    [SkippableFact]
    public async Task Asked_to_stop_it_cleans_up_first_and_its_children_are_asked_too()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        // The child has a clean-up of its own, and its parent does not wait for it.
        await File.WriteAllTextAsync(_temp.File("child.sh"), "trap 'echo child >> asked; exit 0' TERM\necho up\nwhile :; do sleep 0.1; done\n");
        var run = Sh("trap 'echo parent >> asked; exit 0' TERM; sh child.sh & while :; do sleep 0.1; done", TimeSpan.FromSeconds(5), askToStop: true);
        string[] all = OperatingSystem.IsLinux() ? ["child", "parent"] : ["parent"];
        string[] Asked() => File.Exists(_temp.File("asked")) ? [.. File.ReadAllLines(_temp.File("asked")).Order()] : [];

        await HeardAsync(run);
        await MoveClockUntilAsync(_ending.Task);
        // The clock stands still meanwhile, so a slow clean-up is not cut off.
        using var bound = TestTimeouts.HangToken();
        while (!run.IsCompleted && Asked().Length < all.Length && !bound.IsCancellationRequested) await Task.Delay(10);
        await MoveClockUntilAsync(run);
        Assert.True((await run).TimedOut);
        Assert.Equal(all, Asked());
    }

    [SkippableFact]
    public async Task One_that_does_not_stop_is_killed()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var run = Sh("trap '' TERM; echo $$; while :; do sleep 0.1; done", TimeSpan.FromSeconds(5), askToStop: true);
        await HeardAsync(run);
        await MoveClockUntilAsync(run);
        var r = await run;
        Assert.True(r.TimedOut);
        // A killed one counts as there until it is waited for.
        var pid = int.Parse(r.Stdout, System.Globalization.CultureInfo.InvariantCulture);
        using var bound = TestTimeouts.HangToken();
        while (IsThere(pid)) await Task.Delay(20, bound.Token);
    }

    private static bool IsThere(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}
