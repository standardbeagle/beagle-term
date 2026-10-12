using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Live metrics for the process rows of a listing (<c>process:watch</c> / <c>process:unwatch</c>).
///
/// <para>
/// A watch belongs to ONE table and reads ONE host. Each is identified by the <c>watchId</c> its
/// table minted, and samples through the bridge of the session manager that produced the rows
/// (<c>procinfo.sample</c>), so a WSL/SSH listing is measured on that host. Both halves replace a
/// single process-wide watch set that resolved every pid with the GUI machine's own
/// <c>Process.GetProcessById</c>: a remote listing showed an unrelated local process's numbers,
/// and one table closing (<c>process:unwatchAll</c>) stopped every other table's updates.
/// </para>
///
/// <para>
/// Every update names its watch, so a table applies only its own. A watch that can no longer be
/// sampled ends with <c>process:watchError</c> rather than going quiet. The handler dies with its
/// router, which is what ends the watches of a page that reloaded without saying goodbye.
/// </para>
/// </summary>
internal sealed class ProcessWatchHandler : IMessageHandler, IDisposable
{
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>The most watches held at once; a table that never unwatched cannot grow this forever.</summary>
    internal const int MaxWatches = 64;

    /// <summary>The most processes one watch may name (the host's own per-request bound).</summary>
    internal const int MaxPidsPerWatch = 512;

    /// <summary>Consecutive failed samples before a watch is ended: a reconnect is ridden out, a dead host is not.</summary>
    internal const int MaxConsecutiveFailures = 3;

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;
    private readonly TimeSpan _pollInterval;
    private readonly ConcurrentDictionary<string, Watch> _watches = new();
    private int _disposed;

    public ProcessWatchHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, async sessionManagerId =>
        {
            var context = sessionManagerId is null
                ? sessionContextManager.GetLocalContext()
                : sessionContextManager.TryGetContext(sessionManagerId);
            return context is BridgeSessionContext bridgeContext
                ? await bridgeContext.GetSessionBridgeAsync().ConfigureAwait(false)
                : null;
        }, DefaultPollInterval) { }

    internal ProcessWatchHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveBridge,
        TimeSpan pollInterval)
    {
        _sender = sender;
        _resolveBridge = resolveBridge;
        _pollInterval = pollInterval;
    }

    internal int WatchCount => _watches.Count;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("process:watch", p => { HandleWatch(p); return Task.CompletedTask; });
        register("process:unwatch", p => { HandleUnwatch(p); return Task.CompletedTask; });
    }

    private void HandleWatch(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var watchId = GetString(payload, "watchId");
        if (string.IsNullOrEmpty(watchId)) return; // nothing to address a reply to

        var pids = payload.TryGetProperty("pids", out var pidsElement) && pidsElement.ValueKind == JsonValueKind.Array
            ? pidsElement.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pid) && pid >= 0)
                .Select(p => p.GetInt32())
                .Distinct()
                .ToArray()
            : [];
        if (pids.Length == 0)
        {
            SendError(watchId, "No processes to watch");
            return;
        }
        if (pids.Length > MaxPidsPerWatch)
        {
            SendError(watchId, $"At most {MaxPidsPerWatch} processes can be watched at once");
            return;
        }

        // The same table asking again replaces its own watch.
        Stop(watchId);
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_watches.Count >= MaxWatches)
        {
            SendError(watchId, "Too many live process views are open");
            return;
        }

        var watch = new Watch(watchId, ids.SessionManagerId, pids);
        if (!_watches.TryAdd(watchId, watch))
        {
            watch.Dispose();
            return;
        }
        _sender.Send("process:watching", new { watchId, sessionManagerId = watch.SessionManagerId, pids });
        _ = Task.Run(() => RunAsync(watch));
    }

    private void HandleUnwatch(JsonElement payload)
    {
        if (GetString(payload, "watchId") is { Length: > 0 } watchId) Stop(watchId);
    }

    private void Stop(string watchId)
    {
        if (_watches.TryRemove(watchId, out var watch)) watch.Dispose();
    }

    private async Task RunAsync(Watch watch)
    {
        var ct = watch.Token;
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var error = await SampleOnceAsync(watch, ct).ConfigureAwait(false);
                if (error is null)
                {
                    failures = 0;
                    if (watch.State.IsEmpty) break; // every watched process has exited
                }
                else if (++failures >= MaxConsecutiveFailures)
                {
                    SendError(watch.Id, error);
                    break;
                }
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // Only this watch's own entry: a re-watch under the same id has already replaced it.
            if (_watches.TryRemove(new KeyValuePair<string, Watch>(watch.Id, watch))) watch.Dispose();
        }
    }

    /// <summary>One reading, sent on as updates. Returns why there was none, or null.</summary>
    private async Task<string?> SampleOnceAsync(Watch watch, CancellationToken ct)
    {
        ProcessSampleOutcome outcome;
        try
        {
            // Resolved every time: a reconnect hands the session a new bridge.
            var bridge = await _resolveBridge(watch.SessionManagerId).ConfigureAwait(false);
            if (bridge is null) return "The session that listed these processes is not connected";
            outcome = await new ProcessInfoProxy(bridge).SampleAsync(watch.State.Pids, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ProcessWatchHandler] sample for watch {watch.Id} failed: {ex}");
            return ErrorSanitizer.ForClient(ex);
        }
        if (outcome.Result is not { } sample) return outcome.Error ?? "The session's host could not sample its processes";

        var (updates, exited) = watch.State.Apply(sample);
        foreach (var update in updates)
        {
            _sender.Send("process:updated", new
            {
                watchId = watch.Id,
                pid = update.Pid,
                processName = update.Name,
                cpuPercent = update.CpuPercent,
                workingSet = update.WorkingSet,
                threadCount = update.ThreadCount,
                handleCount = update.HandleCount,
            });
        }
        foreach (var pid in exited)
            _sender.Send("process:exited", new { watchId = watch.Id, pid });
        return null;
    }

    private void SendError(string watchId, string error)
        => _sender.Send("process:watchError", new { watchId, error });

    private static string? GetString(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var id in _watches.Keys) Stop(id);
    }

    private sealed class Watch : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public Watch(string id, string? sessionManagerId, IEnumerable<int> pids)
        {
            Id = id;
            SessionManagerId = sessionManagerId;
            State = new ProcessWatchState(pids);
            // Captured once: reading it off a disposed source throws.
            Token = _cts.Token;
        }

        public string Id { get; }
        public string? SessionManagerId { get; }
        public ProcessWatchState State { get; }
        public CancellationToken Token { get; }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _cts.Dispose();
        }
    }
}

/// <summary>One process's reading, as a rate. <see cref="CpuPercent"/> is null when the host withholds CPU time.</summary>
internal sealed record ProcessWatchUpdate(
    int Pid, string Name, double? CpuPercent, long WorkingSet, int ThreadCount, int HandleCount);

/// <summary>
/// Turns a watch's successive host readings into updates: CPU as a percentage of one core over the
/// HOST's own interval between two readings, and only when something moved enough to be worth a
/// message. Not thread-safe; one watch loop owns it.
/// </summary>
internal sealed class ProcessWatchState
{
    private const long MemoryThresholdBytes = 1024 * 1024;
    private const double CpuThresholdPercent = 0.5;

    private readonly HashSet<int> _pids;
    private readonly Dictionary<int, (double? CpuTimeMs, long TimestampMs)> _last = new();
    private readonly Dictionary<int, (double? CpuPercent, long WorkingSet)> _reported = new();

    public ProcessWatchState(IEnumerable<int> pids) => _pids = [.. pids];

    public IReadOnlyList<int> Pids => [.. _pids];
    public bool IsEmpty => _pids.Count == 0;

    public (IReadOnlyList<ProcessWatchUpdate> Updates, IReadOnlyList<int> Exited) Apply(ProcessSampleResponse sample)
    {
        var updates = new List<ProcessWatchUpdate>();
        foreach (var process in sample.Processes)
        {
            if (!_pids.Contains(process.Pid)) continue;

            var hadPrevious = _last.TryGetValue(process.Pid, out var previous);
            _last[process.Pid] = (process.CpuTimeMs, sample.TimestampMs);

            double? cpuPercent = null;
            if (process.CpuTimeMs is { } cpuNow)
            {
                // A rate needs two readings; the first one only sets the baseline.
                if (!hadPrevious) continue;
                var elapsedMs = sample.TimestampMs - previous.TimestampMs;
                if (previous.CpuTimeMs is not { } cpuBefore || elapsedMs <= 0) continue;
                cpuPercent = Math.Round(Math.Max(0, cpuNow - cpuBefore) / elapsedMs * 100, 2);
            }

            if (_reported.TryGetValue(process.Pid, out var reported)
                && Math.Abs(process.WorkingSet - reported.WorkingSet) <= MemoryThresholdBytes
                && Math.Abs((cpuPercent ?? 0) - (reported.CpuPercent ?? 0)) <= CpuThresholdPercent)
            {
                continue;
            }

            _reported[process.Pid] = (cpuPercent, process.WorkingSet);
            updates.Add(new ProcessWatchUpdate(process.Pid, process.Name, cpuPercent, process.WorkingSet,
                process.ThreadCount, process.HandleCount));
        }

        var exited = new List<int>();
        foreach (var pid in sample.Exited)
        {
            if (!_pids.Remove(pid)) continue;
            _last.Remove(pid);
            _reported.Remove(pid);
            exited.Add(pid);
        }
        return (updates, exited);
    }
}
