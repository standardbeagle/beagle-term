using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Represents a process running in the background.
/// </summary>
/// <remarks>
/// Pure domain state moved into BeagleTerm.Core (OPknmZKPZ61q) so the GUI manager and the
/// future server-side BackgroundExecutionService can share one contract. The GUI's
/// <c>BackgroundProcessManager</c> (event routing) stays in BeagleTerm.App. See
/// docs/superpowers/specs/2026-06-02-background-process-migration.md.
/// </remarks>
public sealed class BackgroundProcess
{
    public string Id { get; }
    public string ExecutionId { get; }
    public string Command { get; }
    public string SessionId { get; }
    public DateTime StartTime { get; }
    public DateTime? EndTime { get; private set; }
    public int? ExitCode { get; private set; }
    public bool IsRunning => EndTime == null;
    public bool WasCancelled { get; private set; }

    /// <summary>
    /// Bound on retained output so a long-running background command (a build, a tail) can't grow
    /// the GUI's heap without limit — completed processes are only evicted by explicit user action,
    /// so this buffer is otherwise unbounded in both size and time. Matches the frontend
    /// MAX_OUTPUTS cap and the session history bound. A Queue gives O(1) oldest-entry eviction.
    /// </summary>
    public const int MaxRetainedOutputs = 10000;

    private readonly Queue<TerminalOutput> _outputBuffer = new();
    private readonly object _lock = new();
    private int _droppedOutputCount;

    public BackgroundProcess(string executionId, string command, string sessionId)
    {
        Id = Guid.NewGuid().ToString();
        ExecutionId = executionId;
        Command = command;
        SessionId = sessionId;
        StartTime = DateTime.UtcNow;
    }

    public void AddOutput(TerminalOutput output)
    {
        lock (_lock)
        {
            _outputBuffer.Enqueue(output);
            // Keep the NEWEST window: someone returning to a background job wants the tail.
            while (_outputBuffer.Count > MaxRetainedOutputs)
            {
                _outputBuffer.Dequeue();
                _droppedOutputCount++;
            }
        }
    }

    public IReadOnlyList<TerminalOutput> GetOutputs()
    {
        lock (_lock)
        {
            return _outputBuffer.ToList();
        }
    }

    public int OutputCount
    {
        get
        {
            lock (_lock)
            {
                return _outputBuffer.Count;
            }
        }
    }

    /// <summary>
    /// Oldest outputs discarded to stay within <see cref="MaxRetainedOutputs"/>. Non-zero means
    /// <see cref="GetOutputs"/> is a tail, not the whole run — surface it rather than implying
    /// the output is complete.
    /// </summary>
    public int DroppedOutputCount
    {
        get
        {
            lock (_lock)
            {
                return _droppedOutputCount;
            }
        }
    }

    public void Complete(int exitCode, bool cancelled = false)
    {
        EndTime = DateTime.UtcNow;
        ExitCode = exitCode;
        WasCancelled = cancelled;
    }
}

/// <summary>
/// Output types for the background process buffer.
/// </summary>
public abstract record TerminalOutput;
public sealed record TextOutput(OutputBlock Block) : TerminalOutput;
public sealed record ObjectOutput(ObjectData Data) : TerminalOutput;
public sealed record ErrorOutput(string Message) : TerminalOutput;
public sealed record WidgetOutput(WidgetData Data) : TerminalOutput;

/// <summary>
/// Structured data for rich widget rendering in the frontend.
/// </summary>
public sealed record WidgetData
{
    public required string Kind { get; init; }
    public required Dictionary<string, object?> Data { get; init; }
}
