using System.Text.Json;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Exposes <see cref="PerfTrace"/> over the message bus so a harness (or the browser console)
/// can pull backend latency distributions without scraping log files.
///
/// Messages:
/// <list type="bullet">
///   <item><c>perf:snapshot</c> → <c>perf:snapshot:result</c> — aggregated stats per op.</item>
///   <item><c>perf:events</c> <c>{op, limit?}</c> → <c>perf:events:result</c> — raw samples.</item>
///   <item><c>perf:reset</c> → <c>perf:reset:result</c> — drops all samples.</item>
/// </list>
///
/// Every reply carries <c>enabled</c>, so a caller that forgot <c>BEAGLE_TRACE=perf</c> sees
/// "disabled" rather than silently reading an empty result as "everything is fast".
/// </summary>
internal sealed class PerfMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly Func<IReadOnlyDictionary<string, int>>? _collectionCounts;

    /// <param name="collectionCounts">
    /// Sizes of the backend's long-lived tables (registered session managers, session contexts,
    /// wired bridges, …), reported on every snapshot as <c>collections</c> so a leak shows up as
    /// a number that keeps climbing rather than as a slow window nobody can explain. Reported
    /// whether or not tracing is enabled: they cost nothing to read.
    /// </param>
    public PerfMessageHandler(MessageSender sender, Func<IReadOnlyDictionary<string, int>>? collectionCounts = null)
    {
        _sender = sender;
        _collectionCounts = collectionCounts;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("perf:snapshot", payload => { SendSnapshot(RequestIdOf(payload)); return Task.CompletedTask; });
        register("perf:events", payload => { SendEvents(payload); return Task.CompletedTask; });
        register("perf:reset", payload =>
        {
            PerfTrace.Reset();
            _sender.Send("perf:reset:result", new { enabled = PerfTrace.IsEnabled, requestId = RequestIdOf(payload) });
            return Task.CompletedTask;
        });

        // Runtime arm/disarm, so a profiling run can target an already-running session
        // instead of requiring a restart with BEAGLE_TRACE=perf. Payload {enabled: bool},
        // or omit `enabled` to revert to whatever the env var says.
        register("perf:enable", payload =>
        {
            bool? requested = payload.ValueKind == JsonValueKind.Object &&
                              payload.TryGetProperty("enabled", out var el) &&
                              el.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? el.GetBoolean()
                : null;
            PerfTrace.SetEnabled(requested);
            // Arming implies a fresh measurement window; stale samples from a previous run
            // would otherwise silently merge into the new one.
            if (requested == true) PerfTrace.Reset();
            _sender.Send("perf:enable:result", new { enabled = PerfTrace.IsEnabled, requestId = RequestIdOf(payload) });
            return Task.CompletedTask;
        });
    }

    private void SendSnapshot(string? requestId)
    {
        _sender.Send("perf:snapshot:result", new
        {
            enabled = PerfTrace.IsEnabled,
            requestId,
            ops = PerfTrace.Snapshot(),
            buckets = PerfTrace.BucketCount,
            collections = _collectionCounts?.Invoke(),
        });
    }

    private void SendEvents(JsonElement payload)
    {
        var op = payload.ValueKind == JsonValueKind.Object &&
                 payload.TryGetProperty("op", out var opEl) && opEl.ValueKind == JsonValueKind.String
            ? opEl.GetString()
            : null;

        var limit = payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l)
            ? Math.Clamp(l, 1, PerfTrace.RingCapacity)
            : 500;

        _sender.Send("perf:events:result", new
        {
            enabled = PerfTrace.IsEnabled,
            requestId = RequestIdOf(payload),
            op,
            // No op named → return the op list instead of an empty sample array, so an
            // exploring caller can discover what was recorded in one round-trip.
            ops = op is null ? PerfTrace.Ops() : null,
            events = op is null ? null : PerfTrace.Events(op, limit),
        });
    }

    private static string? RequestIdOf(JsonElement payload)
        => payload.ValueKind == JsonValueKind.Object &&
           payload.TryGetProperty("requestId", out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
