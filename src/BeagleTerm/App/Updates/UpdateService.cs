using BeagleTerm.Networking;

namespace BeagleTerm.App.Updates;

public enum UpdatePhase { Disabled, Idle, Checking, Available, Downloading, Ready, Error }

public sealed record UpdateState(
    UpdatePhase Phase,
    string CurrentVersion,
    string? AvailableVersion = null,
    string? Notes = null,
    long SizeBytes = 0,
    int Progress = 0,
    string? Error = null,
    DateTimeOffset? LastCheckedAt = null,
    string? ManualUpgradeCommand = null,
    bool EndsSessions = false,
    string? NotInstalled = null);

/// <summary>
/// Owns the update lifecycle: check on a schedule, download on request, apply on request. The
/// server (not the page) decides what state we are in; the page renders <see cref="State"/>.
/// <para>
/// Nothing here applies an update by itself; <see cref="Apply"/> is only reached from an explicit request.
/// Applying replaces the install directory. The local session server runs from its own copy of the build
/// (<see cref="BeagleTerm.Utilities.ServerImage"/>), so it keeps running, and the new app upgrades it live. One that does run
/// from the install directory holds it open and has to be stopped, which ends every local session:
/// <see cref="UpdateState.EndsSessions"/> says so before the user decides.
/// </para>
/// </summary>
internal sealed class UpdateService : IDisposable
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(45);

    private readonly IUpdateEngine _engine;
    private readonly Func<bool> _serverHoldsInstall;
    private readonly Action<string, bool> _beforeSwap;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateOffer? _offer;
    private UpdateState _state;
    private ITimer? _timer;
    private int _applying;

    public event Action<UpdateState>? StateChanged;

    /// <param name="serverHoldsInstall">Whether the local session server has to be stopped before the install directory can be replaced.</param>
    /// <param name="beforeSwap">Runs before the swap, with the new version; true: stop the local session server too.</param>
    /// <param name="notInstalled">The version the last run of the app was to be replaced with and was not (<see cref="UpdateAttempt"/>).</param>
    public UpdateService(IUpdateEngine engine, Func<bool> serverHoldsInstall, Action<string, bool> beforeSwap, TimeProvider? time = null, bool enabled = true,
        string? notInstalled = null)
    {
        _engine = engine;
        _serverHoldsInstall = serverHoldsInstall;
        _beforeSwap = beforeSwap;
        _time = time ?? TimeProvider.System;
        _state = new UpdateState(enabled && engine.IsInstalled ? UpdatePhase.Idle : UpdatePhase.Disabled, engine.CurrentVersion,
            ManualUpgradeCommand: engine.ManualUpgradeCommand, NotInstalled: notInstalled);
    }

    public UpdateState State => _state;

    /// <summary>Starts the schedule: one check shortly after launch, then every <see cref="CheckInterval"/>.</summary>
    public void Start()
    {
        if (_state.Phase == UpdatePhase.Disabled || _timer is not null) return;
        _timer = _time.CreateTimer(_ => _ = CheckAsync(), null, StartupDelay, CheckInterval);
    }

    public async Task CheckAsync()
    {
        if (_state.Phase is UpdatePhase.Disabled or UpdatePhase.Downloading or UpdatePhase.Ready) return;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            Set(_state with { Phase = UpdatePhase.Checking, Error = null });
            var offer = await _engine.CheckAsync(_cts.Token).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            if (offer is null)
            {
                _offer = null;
                Set(_state with { Phase = UpdatePhase.Idle, AvailableVersion = null, Notes = null, LastCheckedAt = now });
            }
            else
            {
                _offer = offer;
                Set(_state with
                {
                    Phase = UpdatePhase.Available, AvailableVersion = offer.Version, Notes = offer.Notes,
                    SizeBytes = offer.SizeBytes, LastCheckedAt = now,
                });
            }
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            // A failed check is routine (offline, rate limit, bad signature): record it quietly and
            // let the next tick retry. The reason is kept short and free of internals. A request that ran out of time
            // arrives as a cancellation that is not ours; it used to leave "Checking for updates…" up.
            DiagnosticLog.Log($"[Update] check failed: {ex.Message}");
            Set(_state with { Phase = UpdatePhase.Error, Error = $"Couldn't check for updates. {Reason(ex) ?? OutboundFailure.TriesAgain}", LastCheckedAt = _time.GetUtcNow() });
        }
        finally { _gate.Release(); }
    }

    public async Task DownloadAsync()
    {
        var offer = _offer;
        if (offer is null || _state.Phase != UpdatePhase.Available || _engine.ManualUpgradeCommand is not null) return;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            Set(_state with { Phase = UpdatePhase.Downloading, Progress = 0, Error = null });
            await _engine.DownloadAsync(offer, p => Set(_state with { Progress = p }), _cts.Token).ConfigureAwait(false);
            Set(_state with { Phase = UpdatePhase.Ready, Progress = 100, EndsSessions = _serverHoldsInstall() });
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[Update] download failed: {ex.Message}");
            Set(_state with { Phase = UpdatePhase.Available, Error = $"The download failed. {Reason(ex) ?? "Try again."}" });
        }
        finally { _gate.Release(); }
    }

    /// <summary>The words for the user, from the request that failed. Null for any other failure: its text is not for them.</summary>
    private static string? Reason(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is OutboundRequestException known) return known.Reason;
        return null;
    }

    /// <summary>
    /// Swaps the new version in and relaunches. Only valid once the package is downloaded and verified. A server that holds
    /// the install directory is stopped first, and only when <paramref name="sessionsMayEnd"/>: the user pressed the button
    /// knowing it. Otherwise nothing happens but that <see cref="UpdateState.EndsSessions"/> says so (false). What was said
    /// before is no answer: a second press may have been on its way already.
    /// </summary>
    public bool Apply(bool sessionsMayEnd)
    {
        var offer = _offer;
        if (offer is null || _state.Phase != UpdatePhase.Ready) return false;
        if (Interlocked.Exchange(ref _applying, 1) == 1) return false;
        try
        {
            var ends = _serverHoldsInstall();
            if (ends && !sessionsMayEnd)
            {
                Set(_state with { EndsSessions = true });
                return false;
            }
            DiagnosticLog.Log($"[Update] applying {offer.Version}; the local session server {(ends ? "runs from the install and is stopped" : "keeps running")}");
            _beforeSwap(offer.Version, ends);
            _engine.ApplyAndRestart(offer);
            return true;
        }
        finally { Volatile.Write(ref _applying, 0); }
    }

    private void Set(UpdateState next)
    {
        _state = next;
        try { StateChanged?.Invoke(next); }
        catch (Exception ex) { DiagnosticLog.Log($"[Update] state listener failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Dispose();
        _cts.Dispose();
        _gate.Dispose();
    }
}
