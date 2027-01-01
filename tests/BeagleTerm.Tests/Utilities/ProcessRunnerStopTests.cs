using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.ProcessStop;

/// <summary>How a program is ended at a deadline: by what it writes, and asked to stop before it is killed.</summary>
public sealed class ProcessRunnerStopTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("runner-stop");
    public void Dispose() => _temp.Dispose();

    private Task<ProcessRunner.BoundedResult> Sh(string script, ProcessRunner.Options options) =>
        ProcessRunner.RunCappedAsync("sh", ["-c", script], CancellationToken.None, options with { WorkingDirectory = _temp.Path, NullStandardInput = true });

    [SkippableFact]
    public async Task One_that_goes_on_writing_is_not_ended_by_the_quiet_limit()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var r = await Sh("for i in $(seq 1 60); do echo $i >&2; sleep 0.2; done", new() { QuietTimeout = TimeSpan.FromSeconds(8), Timeout = TestTimeouts.Hang });
        Assert.False(r.TimedOut);
        Assert.Equal(0, r.ExitCode);
    }

    [SkippableFact]
    public async Task One_that_writes_nothing_any_more_is_ended_and_that_is_said_before()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var told = 0;
        var r = await Sh("echo one; sleep 60", new() { QuietTimeout = TimeSpan.FromSeconds(2), Timeout = TestTimeouts.Hang, Ending = () => told++ });
        Assert.True(r.TimedOut);
        Assert.Equal("one\n", r.Stdout);
        Assert.Equal(1, told);
    }

    [SkippableFact]
    public async Task Asked_to_stop_it_cleans_up_first_and_its_children_are_asked_too()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        // The child has a clean-up of its own, and its parent does not wait for it.
        await File.WriteAllTextAsync(_temp.File("child.sh"), "trap 'echo child >> asked; exit 0' TERM\necho up\nwhile :; do sleep 0.1; done\n");
        var r = await Sh("trap 'echo parent >> asked; exit 0' TERM; sh child.sh & while :; do sleep 0.1; done",
            new() { QuietTimeout = TimeSpan.FromSeconds(5), Timeout = TestTimeouts.Hang, AskToStop = true });
        Assert.True(r.TimedOut);
        Assert.Equal(OperatingSystem.IsLinux() ? ["child", "parent"] : ["parent"], (await File.ReadAllLinesAsync(_temp.File("asked"))).Order());
    }

    [SkippableFact]
    public async Task One_that_does_not_stop_is_killed()
    {
        Skip.If(OperatingSystem.IsWindows(), "a program there is not asked to stop, and has no sh");
        var r = await Sh("trap '' TERM; echo $$; while :; do sleep 0.1; done", new() { QuietTimeout = TimeSpan.FromSeconds(5), Timeout = TestTimeouts.Hang, AskToStop = true });
        Assert.True(r.TimedOut);
        // A killed one counts as there until it is waited for.
        var pid = int.Parse(r.Stdout, System.Globalization.CultureInfo.InvariantCulture);
        using var bound = new CancellationTokenSource(TestTimeouts.Hang);
        while (IsThere(pid)) await Task.Delay(20, bound.Token);
    }

    private static bool IsThere(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }
}
