using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Reports a named stage during workspace/WSL connection setup.
/// Sent to the frontend as <c>workspace:progress</c> messages so the user
/// can see exactly where the connection is (SSH handshake, deploy, daemon start, etc.).
/// </summary>
public record ConnectionProgress(string Stage, string Message);

/// <summary>
/// Like <see cref="Progress{T}"/> but invokes the callback synchronously on the
/// calling thread instead of posting to <see cref="System.Threading.SynchronizationContext"/>.
/// This ensures progress messages are sent immediately, not deferred.
/// </summary>
internal sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public SyncProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}

/// <summary>
/// Decorates an <see cref="IProgress{ConnectionProgress}"/> and times each connection stage.
///
/// Every transport already funnels its startup through named stage reports
/// (<c>ssh:auth</c>, <c>wsl:probe</c>, <c>bootstrap:deploy</c>, …), so wrapping the reporter
/// times all of them without touching the transports themselves. Each stage's duration is the
/// interval until the *next* report; the final stage and the connect total are recorded on
/// dispose, so callers must wrap with <c>using</c>.
///
/// Pass-through and allocation-free in effect when perf tracing is off — <see cref="Wrap"/>
/// returns the original reporter unchanged.
/// </summary>
internal sealed class PerfStageTimer : IProgress<ConnectionProgress>, IDisposable
{
    private readonly IProgress<ConnectionProgress>? _inner;
    private readonly string _connectionKey;
    private readonly long _connectStartTicks;
    private string? _currentStage;
    private long _stageStartTicks;
    private bool _disposed;

    private PerfStageTimer(IProgress<ConnectionProgress>? inner, string connectionKey)
    {
        _inner = inner;
        _connectionKey = connectionKey;
        _connectStartTicks = PerfTrace.Now();
        _stageStartTicks = _connectStartTicks;
    }

    /// <summary>
    /// Returns a timing wrapper around <paramref name="inner"/>, or <paramref name="inner"/>
    /// itself when perf tracing is disabled. The result is disposable only in the timing case,
    /// so callers should assign to <c>IProgress&lt;ConnectionProgress&gt;?</c> and dispose via
    /// <see cref="DisposeIfTimer"/>.
    /// </summary>
    public static IProgress<ConnectionProgress>? Wrap(
        IProgress<ConnectionProgress>? inner, string connectionKey)
        => PerfTrace.IsEnabled ? new PerfStageTimer(inner, connectionKey) : inner;

    /// <summary>Disposes <paramref name="progress"/> if it is a timer; no-op otherwise.</summary>
    public static void DisposeIfTimer(IProgress<ConnectionProgress>? progress)
        => (progress as PerfStageTimer)?.Dispose();

    public void Report(ConnectionProgress value)
    {
        // Only a CHANGE of stage name is a boundary. Some stages report progress repeatedly
        // — `bootstrap:upload` fires once per chunk — and treating each tick as its own stage
        // turned a single 16s upload into 216 samples of ~10ms, which reads as "upload is
        // fast" in a p95 while hiding the real cost entirely.
        if (!string.Equals(_currentStage, value.Stage, StringComparison.Ordinal))
        {
            // The very first report closes the pre-stage window (manager bookkeeping before
            // any transport work), which is itself worth seeing.
            PerfTrace.RecordSince("connect.stage", _stageStartTicks, _currentStage ?? "pre");
            _currentStage = value.Stage;
            _stageStartTicks = PerfTrace.Now();
        }
        _inner?.Report(value);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PerfTrace.RecordSince("connect.stage", _stageStartTicks, _currentStage ?? "pre");
        PerfTrace.RecordSince("connect.total", _connectStartTicks, _connectionKey);
    }
}
