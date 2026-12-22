using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Represents a process running in the background.
/// </summary>
/// <remarks>
/// Pure domain state moved into BeagleTerm.Core (OPknmZKPZ61q) so the GUI manager and the
/// future server-side BackgroundExecutionService can share one contract. The GUI's
/// <c>BackgroundProcessManager</c> (event routing) stays in BeagleTerm.App. The rule behind the
/// move is .claude/rules/tmux-architecture.md: session state lives on the session server.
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
    /// The user has seen how it ended. Kept with the record, so it lasts exactly as long: a window that reloads is told
    /// with the list, and never draws an old failure again.
    /// </summary>
    public bool Seen { get; private set; }

    /// <summary>Records that its end was seen; while it runs there is no end to see.</summary>
    public void MarkSeen()
    {
        if (!IsRunning) Seen = true;
    }

    /// <summary>
    /// How it ended (<see cref="BeagleTerm.Utilities.RunOutcome"/>), null while it runs: a cancel is its owner's;
    /// otherwise its exit code decides — a command that ran and failed its tests delivered a verdict, not an error.
    /// </summary>
    public BeagleTerm.Utilities.RunOutcome? Outcome =>
        IsRunning ? null
        : WasCancelled ? new(BeagleTerm.Utilities.RunOutcome.Cancelled, "cancelled", BeagleTerm.Utilities.RunOutcome.ByOwner)
        : BeagleTerm.Utilities.RunOutcome.FromExit(ExitCode, Command);

    /// <summary>
    /// Bound on retained output so a long-running background command (a build, a tail) can't grow
    /// the GUI's heap without limit — completed processes are only evicted by explicit user action,
    /// so this buffer is otherwise unbounded in both size and time. Matches the frontend
    /// MAX_OUTPUTS cap and the session history bound. A Queue gives O(1) oldest-entry eviction.
    /// </summary>
    public const int MaxRetainedOutputs = 10000;

    /// <summary>
    /// Byte bound on the same buffer. The count cap alone let 10 000 large blocks (a command that
    /// writes megabyte chunks) hold gigabytes; whichever cap is hit first evicts the oldest.
    /// Sizes are estimates of the strings an entry holds (<see cref="EstimateBytes"/>).
    /// </summary>
    public const long MaxRetainedOutputBytes = 32L * 1024 * 1024;

    private readonly Queue<(TerminalOutput Output, long Bytes)> _outputBuffer = new();
    private readonly object _lock = new();
    private int _droppedOutputCount;
    private long _retainedBytes;

    internal long RetainedBytesLimit { get; init; } = MaxRetainedOutputBytes;

    /// <summary>Estimated bytes of the retained outputs.</summary>
    public long RetainedOutputBytes
    {
        get { lock (_lock) return _retainedBytes; }
    }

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
            var bytes = EstimateBytes(output);
            _outputBuffer.Enqueue((output, bytes));
            _retainedBytes += bytes;
            // Keep the NEWEST window: someone returning to a background job wants the tail. The
            // newest entry is kept even when it alone is over the byte budget.
            while (_outputBuffer.Count > MaxRetainedOutputs
                   || (_retainedBytes > RetainedBytesLimit && _outputBuffer.Count > 1))
            {
                _retainedBytes -= _outputBuffer.Dequeue().Bytes;
                _droppedOutputCount++;
            }
        }
    }

    public IReadOnlyList<TerminalOutput> GetOutputs()
    {
        lock (_lock)
        {
            return _outputBuffer.Select(e => e.Output).ToList();
        }
    }

    /// <summary>
    /// What an output holds, estimated from its strings (UTF-16, two bytes a char) plus a fixed
    /// overhead. Shallow on purpose: it runs once per output under the lock.
    /// </summary>
    internal static long EstimateBytes(TerminalOutput output)
    {
        const long overhead = 64;
        return output switch
        {
            TextOutput t => overhead + 2L * (t.Block.Content?.Length ?? 0),
            ErrorOutput e => overhead + 2L * (e.Message?.Length ?? 0),
            ObjectOutput o => EstimateObject(o.Data),
            WidgetOutput w => 256 + 64L * (w.Data.Data?.Count ?? 0),
            _ => overhead,
        };

        static long EstimateObject(ObjectData d)
        {
            long n = 256 + 2L * ((d.DisplayName?.Length ?? 0) + (d.TypeName?.Length ?? 0) + (d.Path?.Length ?? 0));
            foreach (var v in d.ColumnValues)
                n += 32 + 2L * (v?.Length ?? 0);
            foreach (var (k, v) in d.Properties)
                n += 32 + 2L * (k.Length + ((v as string)?.Length ?? 0));
            n += 256L * (d.Children?.Count ?? 0);
            return n;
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
    /// Oldest outputs discarded to stay within <see cref="MaxRetainedOutputs"/> and
    /// <see cref="MaxRetainedOutputBytes"/>. Non-zero means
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
