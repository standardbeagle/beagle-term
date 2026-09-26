using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests exercising the full Windows -> WSL -> SessionServer -> PTY path
/// with htop through WorkspacePtyTransport — the exact same code path as the real app.
///
/// Tests the actual transport layer: WslConnectionManager -> WslConnection -> wsl.exe ->
/// workspace-server --daemon/--attach -> SessionBridge -> WorkspacePtyTransport (PipeWriter/
/// PipeReader) -> ReaderStream.
///
/// Skips gracefully on non-Windows platforms and when prerequisites are not met.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Platform", "Windows")]
[Collection("WslIntegration")]
public class WslHtopIntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private WslConnectionManager? _manager;
    private bool _available;

    // Cache the WSL+htop probe across all test instances to avoid repeating the expensive
    // bridge bootstrap and session creation for every test method.
    private static readonly Lazy<Task<(bool Available, WslConnectionManager? Manager, string? Reason)>>
        s_probe = new(async () =>
        {
            if (!OperatingSystem.IsWindows())
                return (false, null, "not Windows");

            try
            {
                var manager = WslConnectionManager.Default;
                var config = new WslTransportConfig();
                var bridge = await manager.GetOrCreateBridgeAsync(config);

                var response = await bridge.SendRequestAsync("session.create", new
                {
                    command = "which",
                    args = new[] { "htop" },
                    cols = 80,
                    rows = 24
                });

                if (response.IsError)
                    return (false, null, $"session.create failed: {response.Error?.Message}");

                var sessionId = response.Result!.Value.GetProperty("sessionId").GetString()!;
                var outputBuilder = new StringBuilder();
                var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
                {
                    if (e.Method == "output" && e.Params is { } p &&
                        p.TryGetProperty("data", out var dataEl) &&
                        dataEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        try
                        {
                            var bytes = Convert.FromBase64String(dataEl.GetString()!);
                            outputBuilder.Append(Encoding.UTF8.GetString(bytes));
                        }
                        catch (FormatException) { }
                    }

                    if (e.Method == "session.exited" && e.Params is { } ep &&
                        ep.TryGetProperty("sessionId", out var sid) &&
                        sid.GetString() == sessionId)
                    {
                        exitTcs.TrySetResult();
                    }
                }

                bridge.NotificationReceived += OnNotification;
                await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                bridge.NotificationReceived -= OnNotification;

                var whichOutput = outputBuilder.ToString();
                if (!whichOutput.Contains("htop"))
                    return (false, null, $"htop not found (which output: {whichOutput})");

                await bridge.SendRequestAsync("session.close", new { sessionId });
                return (true, manager, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        });

    public WslHtopIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        var (available, manager, reason) = await s_probe.Value;
        if (!available)
        {
            _output.WriteLine($"Skipping: {reason}");
            return;
        }

        _manager = manager;
        _available = true;
        _output.WriteLine("WSL + htop available, tests will run");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        if (!_available) throw new SkipException("WSL or htop not available");
    }

    /// <summary>
    /// Creates a WorkspacePtyTransport (same as the real app) and starts htop.
    /// Returns the transport for direct stream I/O testing.
    /// </summary>
    private async Task<WorkspacePtyTransport> CreateHtopTransportAsync(
        int cols = 120, int rows = 40)
    {
        var transport = new WorkspacePtyTransport(
            _manager!, new WslTransportConfig(), "wsl");

        await transport.StartAsync(new TransportStartOptions
        {
            Command = "htop",
            Cols = cols,
            Rows = rows
        });

        _output.WriteLine($"htop transport started, pid={transport.Pid}");
        return transport;
    }

    /// <summary>
    /// Reads from transport.ReaderStream until the predicate is satisfied or timeout.
    /// This exercises the actual PipeWriter -> PipeReader -> Stream path.
    /// </summary>
    private async Task<string> ReadOutputUntilAsync(WorkspacePtyTransport transport,
        Func<string, bool> stopWhen, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource(timeout.Value);

        var accumulated = new StringBuilder();
        var buffer = new byte[4096];

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var bytesRead = await transport.ReaderStream.ReadAsync(buffer, cts.Token);
                if (bytesRead == 0)
                {
                    _output.WriteLine($"ReaderStream EOF after {accumulated.Length} chars");
                    break;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                accumulated.Append(text);

                if (stopWhen(accumulated.ToString()))
                    return accumulated.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout
        }

        return accumulated.ToString();
    }

    /// <summary>
    /// Sends input through transport.WriterStream (same as the real app).
    /// </summary>
    private async Task SendInputAsync(WorkspacePtyTransport transport, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await transport.WriterStream.WriteAsync(bytes);
        await transport.WriterStream.FlushAsync();
    }

    [SkippableFact]
    public async Task WslHtop_ActivatesAlternateScreenBuffer()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();
        try
        {
            var output = await ReadOutputUntilAsync(transport,
                text => text.Contains("\x1b[?1049h"));

            Assert.Contains("\x1b[?1049h", output);
        }
        finally
        {
            await SendInputAsync(transport, "q");
        }
    }

    [SkippableFact]
    public async Task WslHtop_EmitsCursorPositioning()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();
        try
        {
            var output = await ReadOutputUntilAsync(transport,
                text => Regex.IsMatch(text, @"\x1b\[\d+;\d+H"));

            Assert.Matches(@"\x1b\[\d+;\d+H", output);
        }
        finally
        {
            await SendInputAsync(transport, "q");
        }
    }

    [SkippableFact]
    public async Task WslHtop_EmitsSgrColorSequences()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();
        try
        {
            var output = await ReadOutputUntilAsync(transport,
                text => Regex.IsMatch(text, @"\x1b\[\d+(;\d+)*m"));

            Assert.Matches(@"\x1b\[\d+(;\d+)*m", output);
        }
        finally
        {
            await SendInputAsync(transport, "q");
        }
    }

    [SkippableFact]
    public async Task WslHtop_ProducesFullScreenRender()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();
        try
        {
            var output = await ReadOutputUntilAsync(transport,
                text => text.Length > 500);

            Assert.True(output.Length > 500,
                $"Expected >500 chars of TUI output, got {output.Length}");
        }
        finally
        {
            await SendInputAsync(transport, "q");
        }
    }

    [SkippableFact]
    public async Task WslHtop_OutputArrivesBeforeProcessExited()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();

        var exitFired = false;
        var outputBytesBeforeExit = 0;
        var exitReceivedAt = DateTime.MinValue;
        var firstOutputAt = DateTime.MinValue;

        transport.ProcessExited += (_, code) =>
        {
            exitFired = true;
            exitReceivedAt = DateTime.UtcNow;
            _output.WriteLine($"ProcessExited fired: code={code}, outputSoFar={outputBytesBeforeExit} bytes");
        };

        // Read output — if ProcessExited fires before any output arrives, that's the bug
        var output = await ReadOutputUntilAsync(transport, text =>
        {
            if (firstOutputAt == DateTime.MinValue)
                firstOutputAt = DateTime.UtcNow;
            if (!exitFired)
                outputBytesBeforeExit = text.Length;
            return text.Length > 500;
        }, TimeSpan.FromSeconds(15));

        _output.WriteLine($"Output collected: {output.Length} chars");
        _output.WriteLine($"Exit fired before output threshold: {exitFired}");
        _output.WriteLine($"Output bytes before exit event: {outputBytesBeforeExit}");

        // THE KEY ASSERTION: output must arrive before exit
        Assert.True(output.Length > 500,
            $"htop produced insufficient output ({output.Length} chars). " +
            $"ProcessExited fired: {exitFired} (this likely means htop exited immediately). " +
            $"First output at: {firstOutputAt:O}, Exit at: {exitReceivedAt:O}");

        Assert.False(exitFired,
            $"ProcessExited fired while htop should still be running! " +
            $"Only {outputBytesBeforeExit} bytes of output arrived before exit. " +
            $"This is the event-ordering bug — session.exited arrives before htop renders.");

        // Now send quit and verify clean exit
        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        await SendInputAsync(transport, "q");

        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(completed == exitTcs.Task, "htop did not exit after 'q'");
        Assert.Equal(0, await exitTcs.Task);
    }

    [SkippableFact]
    public async Task WslHtop_ExitsCleanlyOnQKey()
    {
        SkipIfUnavailable();

        using var transport = await CreateHtopTransportAsync();

        // Wait for htop to render
        var output = await ReadOutputUntilAsync(transport,
            text => text.Length > 500);

        Assert.True(output.Length > 500,
            $"htop produced insufficient output before quit ({output.Length} chars)");

        // Subscribe for exit
        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        await SendInputAsync(transport, "q");

        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(completed == exitTcs.Task,
            "Did not receive ProcessExited within timeout after sending 'q'");
        Assert.Equal(0, await exitTcs.Task);
    }

    /// <summary>
    /// Verifies that WSL sessions start in the Linux home directory (~), not in a
    /// Windows path (e.g. C:\Windows) that was incorrectly forwarded from the client.
    ///
    /// Regression test for: MessageRouter + PtySession were forwarding the Windows
    /// process CWD (Environment.CurrentDirectory = C:\Windows) to the WSL daemon,
    /// causing processes that chdir() at startup (like htop) to fail with exit code 2.
    /// </summary>
    [SkippableFact]
    public async Task WslSession_StartsInLinuxHomeDirectory()
    {
        SkipIfUnavailable();

        // Run `pwd` in WSL with NO cwd specified — the daemon should resolve $HOME.
        var transport = new WorkspacePtyTransport(
            _manager!, new WslTransportConfig(), "wsl");

        await transport.StartAsync(new TransportStartOptions
        {
            Command = "pwd",
            // Deliberately omit Cwd — this is what happens when the fix is correct.
            // Without the fix, Environment.CurrentDirectory (C:\Windows) was sent here.
            Cols = 80,
            Rows = 24
        });

        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        var output = await ReadOutputUntilAsync(transport,
            text => text.TrimEnd().Length > 0 && text.Contains('\n'),
            TimeSpan.FromSeconds(5));

        await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        transport.Dispose();

        var dir = output.Trim();
        _output.WriteLine($"pwd output: '{dir}'");

        // Must be a Linux absolute path
        Assert.True(dir.StartsWith('/'),
            $"Expected Linux path starting with '/', got: '{dir}'. " +
            $"This indicates a Windows CWD (e.g. C:\\Windows) was forwarded to the WSL daemon.");

        // Must not be a Windows drive mount path like /mnt/c/windows
        Assert.DoesNotContain("/mnt/c/windows", dir, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/mnt/c/Windows", dir, StringComparison.Ordinal);

        // Should be the user's home directory
        Assert.True(dir.StartsWith("/home/") || dir.StartsWith("/root"),
            $"Expected home directory (/home/... or /root), got: '{dir}'");
    }
}
