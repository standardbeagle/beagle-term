using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies that <see cref="LocalPtyTransport"/> starts up cleanly and that both
/// ReaderStream and WriterStream are immediately functional after StartAsync returns.
/// No timing workarounds: streams must be ready the moment StartAsync completes.
/// </summary>
[Trait("Category", "Integration")]
public class LocalPtyTransportStartupTests
{
    // Use the same shell as the session server default — pwsh on Windows, sh on Linux.
    private static string DefaultShell => OperatingSystem.IsWindows() ? "pwsh" : "sh";

    // Args for an interactive (long-running) shell session.
    private static string[] InteractiveArgs => OperatingSystem.IsWindows()
        ? ["-NoProfile"]
        : [];

    // Args for a fast-exit command that prints a known marker.
    private static (string[] args, string marker) FastExitArgs(string marker) =>
        OperatingSystem.IsWindows()
            ? (["-NoProfile", "-NonInteractive", "-Command", $"Write-Output '{marker}'"], marker)
            : (["-c", $"echo {marker}"], marker);

    [Fact]
    public async Task StartAsync_Pid_IsPositiveAfterStart()
    {
        // Pid must reflect a real OS process; -1 means the transport was not started.
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        Assert.True(transport.Pid > 0,
            $"Expected Pid > 0 immediately after StartAsync, got {transport.Pid}. " +
            "A positive PID confirms a real OS process was spawned.");

        transport.Kill();
    }

    [Fact]
    public async Task StartAsync_ReaderStream_IsNonNull()
    {
        // ReaderStream must be assigned synchronously by StartAsync — no lazy init.
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        Assert.NotNull(transport.ReaderStream);
        Assert.True(transport.ReaderStream.CanRead,
            "ReaderStream.CanRead must be true immediately after StartAsync");

        transport.Kill();
    }

    [Fact]
    public async Task StartAsync_WriterStream_IsNonNull()
    {
        // WriterStream must be assigned synchronously by StartAsync — no lazy init.
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        Assert.NotNull(transport.WriterStream);
        Assert.True(transport.WriterStream.CanWrite,
            "WriterStream.CanWrite must be true immediately after StartAsync");

        transport.Kill();
    }

    [Fact]
    public async Task StartAsync_ReaderStream_ReceivesProcessOutput()
    {
        // The process must emit output that flows through ReaderStream with no
        // additional initialization. Reading must succeed immediately after StartAsync.
        var (args, marker) = FastExitArgs("local-pty-read-test");
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = args,
            Cols = 80,
            Rows = 24
        });

        var output = await TransportStartupHelpers.ReadUntilAsync(
            transport.ReaderStream,
            text => text.Contains(marker),
            TestTimeouts.Hang);

        Assert.True(output.Contains(marker),
            $"Expected '{marker}' in ReaderStream output after StartAsync. " +
            $"Got {output.Length} chars: {(output.Length > 300 ? output[..300] : output)}");
    }

    [Fact]
    public async Task StartAsync_WriterStream_ForwardsInputToProcess()
    {
        // WriterStream must accept writes immediately after StartAsync — no startup delay.
        // ConPTY buffers input until the shell process reads from stdin, so it is safe
        // to write before the prompt appears.
        const string marker = "local-pty-write-test";
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        // Start draining ReaderStream in the background so the pipe never backs up.
        var accumulated = new StringBuilder();
        var markerFound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readCts = TestTimeouts.HangToken();

        var readTask = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!readCts.Token.IsCancellationRequested)
                {
                    var n = await transport.ReaderStream.ReadAsync(buf, readCts.Token);
                    if (n == 0) break;
                    lock (accumulated)
                        accumulated.Append(Encoding.UTF8.GetString(buf, 0, n));
                    if (accumulated.ToString().Contains(marker))
                    {
                        markerFound.TrySetResult();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        // Write the command immediately — ConPTY buffers it until the shell is ready.
        // Use \r\n on Windows (required by ConPTY / PSReadLine).
        var cmd = OperatingSystem.IsWindows()
            ? $"Write-Output '{marker}'\r\n"
            : $"echo {marker}\n";
        await transport.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(cmd));
        await transport.WriterStream.FlushAsync();

        var completed = await Task.WhenAny(markerFound.Task, Task.Delay(TestTimeouts.Hang));
        var snapshot = accumulated.ToString();

        Assert.True(completed == markerFound.Task,
            $"Marker '{marker}' not found in WriterStream-forwarded output within timeout. " +
            $"Got {snapshot.Length} chars: {(snapshot.Length > 300 ? snapshot[..300] : snapshot)}");

        await readCts.CancelAsync();
        transport.Kill();
        await readTask;
    }

    [Fact]
    public async Task ProcessExited_FiresOnNaturalExit()
    {
        // ProcessExited must fire when the process exits naturally (not killed).
        // This verifies the entire exit notification path from PtyProvider through the event.
        var (args, _) = FastExitArgs("local-pty-exit-test");
        using var transport = new LocalPtyTransport();

        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = args,
            Cols = 80,
            Rows = 24
        });

        // Drain output so the PTY pipe never blocks the process from exiting.
        using var exited = new CancellationTokenSource();
        var drainTask = TransportStartupHelpers.DrainAsync(
            transport.ReaderStream, TestTimeouts.Hang, exited.Token);

        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == exitTcs.Task,
            "ProcessExited did not fire within timeout after process naturally exited.");

        var exitCode = await exitTcs.Task;
        Assert.Equal(0, exitCode);
        // A Windows pseudoconsole's output has no end until it is closed, so the drain ran its whole two minutes.
        await exited.CancelAsync();
        await drainTask;
    }

    [Fact]
    public async Task Kill_TerminatesProcess_ProcessExitedFires()
    {
        // Kill() must terminate the process and trigger ProcessExited.
        using var transport = new LocalPtyTransport();

        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        // Drain in background to avoid blocking Kill.
        _ = TransportStartupHelpers.DrainAsync(transport.ReaderStream, TestTimeouts.Hang);

        // Wait for at least some output (shell started) before killing.
        // This verifies Kill works on a running process, not just a starting one.
        await TransportStartupHelpers.ReadUntilAsync(
            transport.ReaderStream, t => t.Length > 0, TestTimeouts.Hang);

        transport.Kill();

        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(completed == exitTcs.Task,
            "ProcessExited did not fire within timeout after Kill().");
    }

    [Fact]
    public async Task Resize_AfterStart_DoesNotThrow()
    {
        // Resize must be usable immediately after StartAsync — no deferred initialization.
        using var transport = new LocalPtyTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        var ex = Record.Exception(() => transport.Resize(120, 40));
        Assert.Null(ex);

        transport.Kill();
    }
}
