using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The pipe transport for children that speak a line protocol rather than draw a screen.
///
/// These drive a REAL child process, because every property that matters here is a property of
/// the OS plumbing: whether stdin reaches the child, whether stdout comes back, whether the exit
/// event carries the code. A fake would assert only that the class calls itself correctly.
/// </summary>
public class PipeProcessConnectionTests
{
    /// <summary>A tiny cross-platform echo loop: reads a line, writes it back, repeats.</summary>
    private static (string command, string[] args) EchoLoop()
        => OperatingSystem.IsWindows()
            ? ("powershell.exe", ["-NoProfile", "-Command",
                "while (($line = [Console]::In.ReadLine()) -ne $null) { [Console]::Out.WriteLine($line); [Console]::Out.Flush() }"])
            : ("/bin/sh", ["-c", "while IFS= read -r line; do printf '%s\\n' \"$line\"; done"]);

    private static (string command, string[] args) ExitWith(int code)
        => OperatingSystem.IsWindows()
            ? ("powershell.exe", ["-NoProfile", "-Command", $"exit {code}"])
            : ("/bin/sh", ["-c", $"exit {code}"]);

    /// <summary>
    /// The stderr drain used <c>ReadLineAsync</c>, which accumulates until a newline however far
    /// away it is: a child writing megabytes with no newline grew one string in the daemon without
    /// bound. Each logged line is now capped, the excess counted, and line framing kept.
    /// </summary>
    [Fact]
    public async Task StderrDrain_CapsANewlineFreeFlood_AndKeepsLineFraming()
    {
        const int cap = 100;
        var flood = new string('x', 1_000_000);
        var lines = new List<string>();

        await PipeProcessConnection.DrainLinesAsync(
            new StringReader("short\r\n" + flood + "\nlast"), cap, lines.Add)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(3, lines.Count);
        Assert.Equal("short", lines[0]);
        Assert.StartsWith(new string('x', cap) + " [beagleterm: ", lines[1]);
        Assert.Contains($"{flood.Length - cap} more characters dropped", lines[1]);
        Assert.True(lines[1].Length < cap + 80);
        Assert.Equal("last", lines[2]);
    }

    [Fact]
    public async Task RoundTripsALineOverStdioWhileStayingAlive()
    {
        // The whole point of the pipe path: the child keeps running between messages, which is
        // what a PTY-hosted `claude --print` could not do — it answered once and exited.
        var (command, args) = EchoLoop();
        using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);

        var writer = new StreamWriter(connection.WriterStream, new UTF8Encoding(false)) { AutoFlush = true };
        var reader = new StreamReader(connection.ReaderStream, Encoding.UTF8);

        await writer.WriteLineAsync("first");
        var first = await ReadLineWithTimeoutAsync(reader);
        Assert.Equal("first", first?.Trim());

        // A second message on the SAME process: no respawn, no lost session.
        await writer.WriteLineAsync("second");
        var second = await ReadLineWithTimeoutAsync(reader);
        Assert.Equal("second", second?.Trim());
    }

    /// <summary>
    /// A pipes child spawned without a folder starts at home, never in the daemon's own working directory — which is
    /// <c>/</c> on purpose (<c>LaunchDirectory.ForDaemon</c>), and was <c>~</c> by accident before.
    /// </summary>
    [SkippableFact]
    public async Task AChildSpawnedWithoutAFolder_StartsAtHome_NotInTheDaemonsDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "the child is /bin/sh");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Skip.If(string.IsNullOrEmpty(home) || !Directory.Exists(home), "no home directory");

        // Physical paths on both sides: a home reached through a symlink is still home.
        using var connection = PipeProcessConnection.Spawn("/bin/sh",
            ["-c", "if [ \"$(pwd -P)\" = \"$(cd \"$1\" && pwd -P)\" ]; then echo HOME; else pwd -P; fi", "sh", home],
            cwd: null, environment: null);
        var reader = new StreamReader(connection.ReaderStream, Encoding.UTF8);

        Assert.Equal("HOME", (await ReadLineWithTimeoutAsync(reader))?.Trim());
    }

    [Fact]
    public async Task RaisesProcessExitedWithTheExitCode()
    {
        // ManagedProcess.OnProcessExited reads e.ExitCode to record how a process ended. The
        // library's event args have only an internal constructor, so this also covers the
        // reflection that builds them — a signature change would surface here.
        var (command, args) = ExitWith(3);
        using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);

        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ProcessExited += (_, e) => exited.TrySetResult(e.ExitCode);

        var completed = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(completed == exited.Task, "ProcessExited never fired");
        Assert.Equal(3, await exited.Task);
        Assert.Equal(3, connection.ExitCode);
    }

    [Fact]
    public void OnceWaitForExitSaysExited_ExitCodeIsTheRealCode()
    {
        // PtyExitTracker takes the code from the connection when the read loop ends before the exit
        // event: it asks WaitForExit(0) and then reads ExitCode. The code used to be recorded only by
        // the Exited handler, which can still be running on the thread pool when the wait already
        // answers true, so that read could see 0 for a child that exited nonzero.
        for (var i = 0; i < 5; i++)
        {
            var (command, args) = ExitWith(42);
            using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);
            Assert.True(connection.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds), "the child never exited");
            Assert.Equal(42, connection.ExitCode);
        }
    }

    [Fact]
    public async Task AHandlerAddedAfterTheExit_StillHearsIt()
    {
        // Every real subscriber (ManagedProcess) adds its handler after Spawn returns, so a process that
        // exits at once would otherwise raise the event to nobody and stay "running" for good.
        var (command, args) = ExitWith(4);
        using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ProcessExited += (_, e) => first.TrySetResult(e.ExitCode);
        Assert.Equal(4, await first.Task.WaitAsync(TimeSpan.FromSeconds(20)));

        var late = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ProcessExited += (_, e) => late.TrySetResult(e.ExitCode);
        Assert.Equal(4, await late.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void ResizeIsANoOpRatherThanAFailure()
    {
        // Callers hold an IPtyConnection without knowing which kind it is; a pipe has no geometry,
        // and refusing the call would make every generic resize path branch on transport.
        var (command, args) = EchoLoop();
        using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);

        connection.Resize(120, 40);
        connection.Resize(0, 0);
    }

    [Fact]
    public void ReportsARealPid()
    {
        var (command, args) = EchoLoop();
        using var connection = PipeProcessConnection.Spawn(command, args, cwd: null, environment: null);

        Assert.True(connection.Pid > 0, $"expected a real pid, got {connection.Pid}");
    }

    private static async Task<string?> ReadLineWithTimeoutAsync(StreamReader reader)
    {
        var read = reader.ReadLineAsync();
        var completed = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(completed == read, "timed out waiting for a line from the child");
        return await read;
    }
}
