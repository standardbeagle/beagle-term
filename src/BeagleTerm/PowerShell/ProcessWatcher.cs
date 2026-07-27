using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Watches processes for changes using CIM subscriptions and pushes updates.
/// </summary>
/// <remarks>
/// Architectural placement (eRObuEL2E5oZ): this stays GUI-side and is NOT a Core type.
/// It polls the <b>local</b> machine's OS processes via <see cref="System.Diagnostics.Process"/>
/// over a dedicated local runspace — OS-coupled service code, not platform-neutral domain
/// logic, so it does not belong in BeagleTerm.Core. Per the tmux architecture, process
/// monitoring for remote sessions should ultimately move to the session server (so it
/// observes the REMOTE host and survives GUI restart); that migration is tracked by the
/// background-process server-ownership tasks, not a Core move. The pure <see cref="ProcessUpdate"/>
/// DTO can move to Core once a server-side consumer exists; today it is GUI-only, so moving
/// it now would add indirection with no second consumer.
/// </remarks>
public sealed class ProcessWatcher : IDisposable
{
    private readonly Runspace _runspace;
    private readonly ConcurrentDictionary<int, WatchedProcess> _watchedProcesses = new();
    private readonly Timer _pollTimer;
    private bool _disposed;
    private bool _isWatching;

    /// <summary>
    /// Fired when a watched process has updated data
    /// </summary>
    public event Action<ProcessUpdate>? ProcessUpdated;

    /// <summary>
    /// Fired when a watched process exits
    /// </summary>
    public event Action<int>? ProcessExited;

    public ProcessWatcher()
    {
        // Create a dedicated runspace for process watching
        var iss = InitialSessionState.CreateDefault();
        _runspace = RunspaceFactory.CreateRunspace(iss);
        _runspace.Open();

        // Poll every 1 second for process updates
        // CIM events are more efficient but polling is more reliable cross-platform
        _pollTimer = new Timer(PollProcesses, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Start watching a set of processes by their PIDs
    /// </summary>
    public void Watch(IEnumerable<int> pids)
    {
        foreach (var pid in pids)
        {
            if (!_watchedProcesses.ContainsKey(pid))
            {
                try
                {
                    var proc = System.Diagnostics.Process.GetProcessById(pid);
                    _watchedProcesses[pid] = new WatchedProcess
                    {
                        Pid = pid,
                        ProcessName = proc.ProcessName,
                        LastCpuTime = GetCpuTime(proc),
                        LastMemory = GetMemory(proc),
                        LastCheck = DateTime.UtcNow
                    };
                }
                catch (ArgumentException)
                {
                    // Process doesn't exist
                }
            }
        }

        StartPollingIfNeeded();
    }

    /// <summary>
    /// Stop watching specific processes
    /// </summary>
    public void Unwatch(IEnumerable<int> pids)
    {
        foreach (var pid in pids)
        {
            _watchedProcesses.TryRemove(pid, out _);
        }

        StopPollingIfEmpty();
    }

    /// <summary>
    /// Stop watching all processes
    /// </summary>
    public void UnwatchAll()
    {
        _watchedProcesses.Clear();
        StopPollingIfEmpty();
    }

    /// <summary>
    /// Get currently watched process count
    /// </summary>
    public int WatchedCount => _watchedProcesses.Count;

    private void StartPollingIfNeeded()
    {
        if (!_isWatching && _watchedProcesses.Count > 0)
        {
            _isWatching = true;
            _pollTimer.Change(1000, 1000); // Poll every second
        }
    }

    private void StopPollingIfEmpty()
    {
        if (_isWatching && _watchedProcesses.Count == 0)
        {
            _isWatching = false;
            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void PollProcesses(object? state)
    {
        if (_disposed) return;

        var updates = new List<ProcessUpdate>();
        var exited = new List<int>();

        foreach (var kvp in _watchedProcesses)
        {
            var pid = kvp.Key;
            var watched = kvp.Value;

            try
            {
                var proc = System.Diagnostics.Process.GetProcessById(pid);
                proc.Refresh();

                var cpuTime = GetCpuTime(proc);
                var memory = GetMemory(proc);
                var now = DateTime.UtcNow;

                // Calculate CPU percentage since last check
                var timeDelta = (now - watched.LastCheck).TotalSeconds;
                var cpuDelta = (cpuTime - watched.LastCpuTime).TotalSeconds;
                var cpuPercent = timeDelta > 0 ? (cpuDelta / timeDelta) * 100 : 0;

                // Only send update if values changed significantly
                var memoryChanged = Math.Abs(memory - watched.LastMemory) > 1024 * 1024; // 1MB threshold
                var cpuChanged = Math.Abs(cpuPercent - watched.LastCpuPercent) > 0.5; // 0.5% threshold

                if (memoryChanged || cpuChanged)
                {
                    watched.LastCpuTime = cpuTime;
                    watched.LastCpuPercent = cpuPercent;
                    watched.LastMemory = memory;
                    watched.LastCheck = now;

                    updates.Add(new ProcessUpdate
                    {
                        Pid = pid,
                        ProcessName = proc.ProcessName,
                        CpuPercent = Math.Round(cpuPercent, 1),
                        WorkingSet = memory,
                        ThreadCount = proc.Threads.Count,
                        HandleCount = proc.HandleCount
                    });
                }
                else
                {
                    // Update tracking even if we don't send
                    watched.LastCpuTime = cpuTime;
                    watched.LastCheck = now;
                }
            }
            catch (ArgumentException)
            {
                // Process has exited
                exited.Add(pid);
            }
            catch (InvalidOperationException)
            {
                // Process has exited
                exited.Add(pid);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error polling process {pid}: {ex.Message}");
            }
        }

        // Remove exited processes and notify
        foreach (var pid in exited)
        {
            _watchedProcesses.TryRemove(pid, out _);
            try
            {
                ProcessExited?.Invoke(pid);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in ProcessExited handler: {ex.Message}");
            }
        }

        // Send updates
        foreach (var update in updates)
        {
            try
            {
                ProcessUpdated?.Invoke(update);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in ProcessUpdated handler: {ex.Message}");
            }
        }

        StopPollingIfEmpty();
    }

    private static TimeSpan GetCpuTime(System.Diagnostics.Process proc)
    {
        try
        {
            return proc.TotalProcessorTime;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    private static long GetMemory(System.Diagnostics.Process proc)
    {
        try
        {
            return proc.WorkingSet64;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _pollTimer.Dispose();
        _watchedProcesses.Clear();
        try { _runspace.Close(); } catch { /* best effort */ }
        _runspace.Dispose();
    }

    private class WatchedProcess
    {
        public int Pid { get; set; }
        public string ProcessName { get; set; } = "";
        public TimeSpan LastCpuTime { get; set; }
        public double LastCpuPercent { get; set; }
        public long LastMemory { get; set; }
        public DateTime LastCheck { get; set; }
    }
}

/// <summary>
/// Represents an update to a watched process
/// </summary>
public record ProcessUpdate
{
    public required int Pid { get; init; }
    public required string ProcessName { get; init; }
    public required double CpuPercent { get; init; }
    public required long WorkingSet { get; init; }
    public required int ThreadCount { get; init; }
    public required int HandleCount { get; init; }
}
