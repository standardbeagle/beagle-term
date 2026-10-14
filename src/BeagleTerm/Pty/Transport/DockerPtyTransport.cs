using Docker.DotNet;
using Docker.DotNet.Models;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Docker exec transport using Docker.DotNet.
/// Attaches to a running container with TTY enabled.
/// </summary>
public sealed class DockerPtyTransport : IPtyTransport
{
    private readonly DockerTransportConfig _config;
    private DockerClient? _client;
    private MultiplexedStream? _stream;
    private MultiplexedStreamAdapter? _adapter;
    private string? _execId;
    private int _disposed;
    private CancellationTokenSource? _monitorCts;
    // Serialize resizes so concurrent fire-and-forget calls apply in order (last-write-wins);
    // unordered awaits could otherwise leave the TTY at a stale size.
    private readonly SemaphoreSlim _resizeLock = new(1, 1);

    public DockerPtyTransport(DockerTransportConfig config)
    {
        _config = config;
    }

    public int Pid => -1; // Docker exec PID not directly accessible
    public Stream ReaderStream => _adapter ?? throw new InvalidOperationException("Transport not started");
    public Stream WriterStream => _adapter ?? throw new InvalidOperationException("Transport not started");
    public string TransportKind => "docker";
    public string Host => _config.Container;

    public event EventHandler<int>? ProcessExited;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        // Connect to Docker daemon
        var dockerUri = !string.IsNullOrEmpty(_config.DockerHost)
            ? new Uri(_config.DockerHost)
            : new Uri("unix:///var/run/docker.sock");

        _client = new DockerClientConfiguration(dockerUri).CreateClient();

        // Build the command to execute
        var cmd = new List<string>();
        if (!string.IsNullOrEmpty(options.Command))
        {
            cmd.Add(options.Command);
            cmd.AddRange(options.Args);
        }
        else
        {
            // Default: try common shells
            cmd.Add("/bin/sh");
        }

        // Build environment list
        var env = options.Environment
            .Select(kv => $"{kv.Key}={kv.Value}")
            .ToList();

        // Create exec instance
        var execCreateResponse = await _client.Exec.ExecCreateContainerAsync(
            _config.Container,
            new ContainerExecCreateParameters
            {
                Cmd = cmd,
                Env = env,
                Tty = true,
                AttachStdin = true,
                AttachStdout = true,
                AttachStderr = true
            },
            ct
        );

        _execId = execCreateResponse.ID;

        // Start and attach to the exec instance
        _stream = await _client.Exec.StartAndAttachContainerExecAsync(
            _execId,
            tty: true,
            ct
        );

        // With TTY mode, the multiplexed stream has no framing headers — wrap it
        _adapter = new MultiplexedStreamAdapter(_stream);

        // Resize to requested dimensions
        await ResizeAsync(options.Cols, options.Rows, ct);

        // Monitor exec exit
        _monitorCts = new CancellationTokenSource();
        _ = MonitorExecAsync(_monitorCts.Token);
    }

    public void Resize(int cols, int rows)
    {
        // Fire-and-forget async resize
        _ = ResizeAsync(cols, rows, CancellationToken.None);
    }

    private async Task ResizeAsync(int cols, int rows, CancellationToken ct)
    {
        if (_client == null || string.IsNullOrEmpty(_execId)) return;
        await _resizeLock.WaitAsync(ct);
        try
        {
            await _client.Exec.ResizeContainerExecTtyAsync(
                _execId,
                new ContainerResizeParameters { Width = cols, Height = rows },
                ct
            );
        }
        catch
        {
            // Ignore resize failures (container may have exited)
        }
        finally
        {
            _resizeLock.Release();
        }
    }

    public void Kill()
    {
        // Docker has no "kill exec" API: the exec'd shell only dies when its TTY closes or
        // the container stops. Best effort — stop monitoring and drop the stream (closes the
        // attach + stdin), which terminates an interactive shell. A daemon-side reaper would
        // be needed to guarantee non-interactive exec teardown.
        _monitorCts?.Cancel();
        // Through the adapter, so a read or write blocked in it is released as well.
        if (_adapter is not null) _adapter.Dispose();
        else _stream?.Dispose();
    }

    public bool WaitForExit(int timeoutMs)
    {
        // Best-effort check via exec inspect
        var client = _client;
        var execId = _execId;
        if (client == null || string.IsNullOrEmpty(execId)) return true;
        return WaitForExecExit(
            async ct => (await client.Exec.InspectContainerExecAsync(execId, ct).ConfigureAwait(false)).Running,
            timeoutMs);
    }

    /// <summary>
    /// Polls <paramref name="isRunning"/> until the exec has exited or <paramref name="timeoutMs"/>
    /// has passed, and never blocks longer than that.
    ///
    /// <para>
    /// This was a single <c>InspectContainerExecAsync(...).GetAwaiter().GetResult()</c> with no
    /// token: it ignored the timeout it was given, and against a Docker daemon that accepted the
    /// connection and never answered it blocked its caller — a session close — forever. Each
    /// inspect now runs under the remaining budget and is awaited through <c>WaitAsync</c>, so even
    /// a call that ignores its token cannot outlast it. An inspect that FAILS still reads as
    /// "exited" (the historical best effort: the container or the daemon is gone); one that does
    /// not answer in time is "not proven exited", which is what a timeout means.
    /// </para>
    /// </summary>
    internal static bool WaitForExecExit(Func<CancellationToken, Task<bool>> isRunning, int timeoutMs)
    {
        var budget = TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var remaining = budget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromMilliseconds(1);

            using var cts = new CancellationTokenSource(remaining);
            try
            {
                if (!isRunning(cts.Token).WaitAsync(remaining).GetAwaiter().GetResult()) return true;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                return false;
            }
            catch
            {
                return true;
            }

            if (clock.Elapsed >= budget) return false;
            Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(250, Math.Max(1, (budget - clock.Elapsed).TotalMilliseconds))));
        }
    }

    private async Task MonitorExecAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);

                if (_client == null || string.IsNullOrEmpty(_execId)) break;

                try
                {
                    var inspect = await _client.Exec.InspectContainerExecAsync(_execId, ct);
                    if (!inspect.Running)
                    {
                        ProcessExited?.Invoke(this, (int)inspect.ExitCode);
                        return;
                    }
                }
                catch
                {
                    Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("Lost connection to Docker daemon"));
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _adapter?.Dispose(); // Adapter owns and disposes _stream internally
        _client?.Dispose();
        _resizeLock.Dispose();
    }
}
