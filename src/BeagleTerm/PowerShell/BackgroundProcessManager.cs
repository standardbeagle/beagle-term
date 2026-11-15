using System.Collections.Concurrent;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

// BackgroundProcess + TerminalOutput hierarchy + WidgetData moved to BeagleTerm.Core
// (PowerShell/BackgroundProcessModels.cs, OPknmZKPZ61q) so the GUI manager and the future
// server-side BackgroundExecutionService share one contract. This file keeps only the
// GUI-side manager (event routing).

/// <summary>
/// Manages background processes
/// </summary>
public sealed class BackgroundProcessManager
{
    private readonly ConcurrentDictionary<string, BackgroundProcess> _processes = new();

    public event Action<BackgroundProcess>? ProcessAdded;
    public event Action<BackgroundProcess>? ProcessCompleted;
    public event Action<string, TerminalOutput>? OutputReceived;

    /// <summary>
    /// Create a new background process. An eviction needs no announcement of its own: the
    /// <c>background:created</c> sent for this process makes the list re-read the table.
    /// </summary>
    public BackgroundProcess Create(string executionId, string command, string sessionId)
    {
        var process = new BackgroundProcess(executionId, command, sessionId);
        lock (_evictionGate)
        {
            while (_processes.Count >= MaxProcesses && EvictOne()) { }
            _processes[process.Id] = process;
        }
        ProcessAdded?.Invoke(process);
        return process;
    }

    /// <summary>
    /// The most background processes kept. Completed ones were evicted only by an explicit remove,
    /// and each keeps up to <see cref="BackgroundProcess.MaxRetainedOutputs"/> outputs, so the
    /// table grew for the life of the window. Past the cap the oldest COMPLETED process goes first;
    /// only when every one is still running does the oldest running one go (its later output is
    /// then dropped, which is better than the window running out of memory).
    /// </summary>
    internal const int MaxProcesses = 128;

    private readonly object _evictionGate = new();

    /// <summary>How many background processes are held (diagnostics).</summary>
    public int Count => _processes.Count;

    private bool EvictOne()
    {
        BackgroundProcess? victim = null;
        foreach (var candidate in _processes.Values)
        {
            if (victim is null
                || (!candidate.IsRunning && victim.IsRunning)
                || (candidate.IsRunning == victim.IsRunning && candidate.StartTime < victim.StartTime))
                victim = candidate;
        }
        return victim is not null && _processes.TryRemove(victim.Id, out _);
    }

    /// <summary>
    /// Get a background process by ID
    /// </summary>
    public BackgroundProcess? Get(string id)
    {
        return _processes.TryGetValue(id, out var process) ? process : null;
    }

    /// <summary>
    /// List all background processes
    /// </summary>
    public IReadOnlyList<BackgroundProcess> List()
    {
        return _processes.Values.ToList();
    }

    /// <summary>
    /// Add output to a background process
    /// </summary>
    public void AddOutput(string processId, TerminalOutput output)
    {
        if (_processes.TryGetValue(processId, out var process))
        {
            process.AddOutput(output);
            OutputReceived?.Invoke(processId, output);
        }
    }

    /// <summary>
    /// Mark a process as complete
    /// </summary>
    public void Complete(string processId, int exitCode, bool cancelled = false)
    {
        if (_processes.TryGetValue(processId, out var process))
        {
            process.Complete(exitCode, cancelled);
            ProcessCompleted?.Invoke(process);
        }
    }

    /// <summary>
    /// Remove a completed process
    /// </summary>
    public bool Remove(string processId)
    {
        return _processes.TryRemove(processId, out _);
    }

    /// <summary>
    /// Clear all processes (running and completed). Used during test reset to prevent
    /// state accumulation across test runs sharing a single backend instance.
    /// </summary>
    public void ClearAll()
    {
        _processes.Clear();
    }
}
