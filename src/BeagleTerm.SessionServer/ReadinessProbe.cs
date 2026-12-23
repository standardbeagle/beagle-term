using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The readiness half of <c>health</c>: can this daemon still build PowerShell sessions?
///
/// <para>
/// It used to answer by opening and closing a full default runspace whenever its 5s cache had
/// expired — and the GUI's bridge watchdog sends <c>health</c> every 5s while the bridge is idle,
/// so an idle daemon built a throwaway <c>InitialSessionState.CreateDefault()</c> runspace
/// continuously, for nobody. Now positive evidence answers first: a host that finished
/// construction, or a pipeline that completed, within <see cref="OkTtl"/> (<see
/// cref="PowerShellActivity.LastEvidenceTicks"/>) proves the SDK works more directly than the
/// probe would. Only when there is no fresh evidence does a real probe run, and it opens a MINIMAL
/// runspace (<c>InitialSessionState.Create()</c>), which exercises the same factory and open path
/// without loading every built-in command. A wedged PowerShell is still found: it produces no
/// evidence, so its next health call after the TTL probes.
/// </para>
/// <para>
/// A degraded probe is cached for only <see cref="DegradedTtl"/>, so a recovered daemon stops
/// reporting degraded promptly; and a host CONSTRUCTED after the failure overrides it — that is the
/// recovery. A pipeline completing is not: it ran on a runspace built before the failure, so it says
/// nothing about building a new one, and while open sessions kept finishing commands it used to keep
/// a daemon that could not build sessions reporting "ok" — the very failure this probe exists for.
/// </para>
/// <para>
/// No caller ever waits on a probe. While one is in flight the call answers from the last
/// completed probe, or "ok" before any has completed: a host being BUILT in this process is
/// liveness, not degradation (the probe runs under <see cref="PowerShellWarmup.Serialize"/>, which
/// a session build can hold for seconds).
/// </para>
/// </summary>
internal sealed class ReadinessProbe
{
    internal static readonly TimeSpan OkTtl = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan DegradedTtl = TimeSpan.FromSeconds(5);

    private readonly Func<(string Status, string? Reason)> _probe;
    private readonly Func<Func<(string Status, string? Reason)>, Task<(string Status, string? Reason)>> _start;
    private readonly Func<long> _nowTicks;
    private readonly Func<long> _lastEvidenceTicks;
    private readonly Func<long> _lastConstructionTicks;
    private readonly object _lock = new();
    private (string Status, string? Reason)? _lastResult;
    private long _lastProbeTicks;
    private Task<(string Status, string? Reason)>? _inFlight;
    private bool _waitLogged;
    private int _probesStarted;

    /// <param name="probe">Runs one real probe; must not throw (map faults to "degraded").</param>
    /// <param name="nowTicks">Monotonic milliseconds (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="lastEvidenceTicks">The same clock at the last positive evidence, 0 for none.</param>
    /// <param name="lastConstructionTicks">The same clock at the last host constructed, 0 for none.</param>
    /// <param name="start">Starts the probe on a thread of its own; a test can refuse it one.</param>
    internal ReadinessProbe(
        Func<(string Status, string? Reason)> probe, Func<long> nowTicks, Func<long> lastEvidenceTicks,
        Func<long> lastConstructionTicks,
        Func<Func<(string Status, string? Reason)>, Task<(string Status, string? Reason)>>? start = null)
    {
        _start = start ?? (work => DedicatedThread.Run("health-probe", work));
        _probe = probe;
        _nowTicks = nowTicks;
        _lastEvidenceTicks = lastEvidenceTicks;
        _lastConstructionTicks = lastConstructionTicks;
    }

    /// <summary>The daemon's probe: real runspaces, real evidence, the real clock.</summary>
    internal static ReadinessProbe CreateDefault() =>
        new(RunMinimalRunspaceProbe, () => Environment.TickCount64,
            () => PowerShellActivity.LastEvidenceTicks, () => PowerShellActivity.LastConstructionTicks);

    /// <summary>How many real probes have been started. For tests.</summary>
    internal int ProbesStarted { get { lock (_lock) return _probesStarted; } }

    /// <summary>The probe in flight or last run, if any. For tests.</summary>
    internal Task<(string Status, string? Reason)>? InFlightForTest { get { lock (_lock) return _inFlight; } }

    internal (string Status, string? Reason) Check()
    {
        Task<(string Status, string? Reason)> probe;
        (string Status, string? Reason)? lastKnown;
        lock (_lock)
        {
            var now = _nowTicks();
            bool Fresh(long ticks) => ticks != 0 && now - ticks < (long)OkTtl.TotalMilliseconds;

            // With no failure on record, any fresh evidence answers. After a failure only a host
            // constructed SINCE it does: that is the one fact that shows sessions can be built again.
            if (_lastResult is not { Status: not "ok" })
            {
                if (Fresh(_lastEvidenceTicks())) return ("ok", null);
            }
            else
            {
                var built = _lastConstructionTicks();
                if (Fresh(built) && built >= _lastProbeTicks) return ("ok", null);
            }

            if (_lastResult is { } cached)
            {
                var ttl = cached.Status == "ok" ? OkTtl : DegradedTtl;
                if (now - _lastProbeTicks < (long)ttl.TotalMilliseconds)
                    return cached;
            }

            lastKnown = _lastResult;
            if (_inFlight is null || _inFlight.IsCompleted)
            {
                _probesStarted++;
                _waitLogged = false;
                // A thread of its own: the probe waits behind any host being built, for seconds.
                // Only ever one, because a probe in flight is reused above.
                _inFlight = _start(RunAndCache);
                // Refused its thread by the system: no session could be built now either.
                if (_inFlight.IsFaulted) _inFlight = Task.FromResult(Failed(_inFlight.Exception!.InnerException!));
            }
            probe = _inFlight;
        }

        // A completed probe answers directly (RunAndCache never throws). An in-flight one is NOT
        // waited for: health is on the null ordering key so it never parks a dispatch thread.
        if (probe.IsCompleted)
            return probe.Result;

        (string Status, string? Reason) answer = lastKnown ?? ("ok", (string?)null);
        bool log;
        lock (_lock)
        {
            log = !_waitLogged;
            _waitLogged = true;
        }
        if (log)
        {
            ServerLog.Log("health probe still waiting on host construction; answering " +
                $"'{answer.Status}' from {(lastKnown is null ? "liveness" : "the last completed probe")} " +
                "until it completes (logged once per probe)");
        }
        return answer;
    }

    private (string Status, string? Reason) RunAndCache()
    {
        (string Status, string? Reason) result;
        try { result = _probe(); }
        catch (Exception ex) { return Failed(ex); }
        return Cache(result);
    }

    private (string Status, string? Reason) Failed(Exception ex)
    {
        RpcErrorScrub.LogFault("health probe", ex);
        return Cache(("degraded", "Runspace creation failed"));
    }

    private (string Status, string? Reason) Cache((string Status, string? Reason) result)
    {
        lock (_lock)
        {
            _lastResult = result;
            _lastProbeTicks = _nowTicks();
        }
        return result;
    }

    private static (string Status, string? Reason) RunMinimalRunspaceProbe()
    {
        try
        {
            PowerShellWarmup.Serialize("probe", () =>
            {
                // Minimal, not CreateDefault: the question is whether a runspace can be created and
                // opened at all. Loading every built-in command into one only to close it was the
                // bulk of what this probe allocated.
                using var runspace = RunspaceFactory.CreateRunspace(InitialSessionState.Create());
                runspace.Open();
                try { runspace.Close(); } catch { }
                return true;
            });
            return ("ok", null);
        }
        catch (Exception ex)
        {
            // Opaque reason on the wire; the exception text (paths, loader internals) stays in
            // the server log — health is answered to any authenticated client.
            RpcErrorScrub.LogFault("health probe", ex);
            return ("degraded", "Runspace creation failed");
        }
    }
}
