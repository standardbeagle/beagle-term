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
    /// Create a new background process
    /// </summary>
    public BackgroundProcess Create(string executionId, string command, string sessionId)
    {
        var process = new BackgroundProcess(executionId, command, sessionId);
        _processes[process.Id] = process;
        ProcessAdded?.Invoke(process);
        return process;
    }

    /// <summary>
    /// Get a background process by ID
    /// </summary>
    public BackgroundProcess? Get(string id)
    {
        return _processes.TryGetValue(id, out var process) ? process : null;
    }

    /// <summary>
    /// Get a background process by execution ID
    /// </summary>
    public BackgroundProcess? GetByExecutionId(string executionId)
    {
        return _processes.Values.FirstOrDefault(p => p.ExecutionId == executionId);
    }

    /// <summary>
    /// List all background processes
    /// </summary>
    public IReadOnlyList<BackgroundProcess> List()
    {
        return _processes.Values.ToList();
    }

    /// <summary>
    /// List running background processes
    /// </summary>
    public IReadOnlyList<BackgroundProcess> ListRunning()
    {
        return _processes.Values.Where(p => p.IsRunning).ToList();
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
    /// Clear all completed processes
    /// </summary>
    public void ClearCompleted()
    {
        var completed = _processes.Values.Where(p => !p.IsRunning).ToList();
        foreach (var process in completed)
        {
            _processes.TryRemove(process.Id, out _);
        }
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
