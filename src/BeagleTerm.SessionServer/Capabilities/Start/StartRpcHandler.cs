using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.Start;

/// <summary>
/// <c>start.found {runId?, after?, retry?}</c> → <see cref="StartFoundResponse"/> (docs/features/start-page.md). The one
/// place that decides what was found and in what order; the page draws the answer. A look is a <see cref="StartRun"/>;
/// the last <see cref="MaxRuns"/> are kept, and an older one is refused <c>unknown-run</c>.
/// </summary>
internal sealed class StartRpcHandler : CapabilityHandler
{
    internal const int MaxRuns = 8;
    internal const string UnknownRun = "unknown-run";
    internal const string UnknownSource = "unknown-source";

    /// <summary>A waiting request is answered at least this often, so none is held for good.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly SharedStartRead[] _sources;
    private readonly TimeProvider _time;
    private readonly List<StartRun> _runs = [];

    public override string CapabilityId => CapabilityIds.Start;

    public StartRpcHandler(IEnumerable<SharedStartRead>? sources = null, TimeProvider? time = null)
    {
        _sources = [.. sources ?? StartPlaces.OfThisComputer().Select(s => new SharedStartRead(s))];
        _time = time ?? TimeProvider.System;
        Register(StartCapabilityMethods.Found, RpcWork.Plumbing, HandleFoundAsync);
    }

    private async Task HandleFoundAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        StartRun? run;
        if (request.GetStringParam("runId") is { Length: > 0 } runId)
        {
            lock (_gate) run = _runs.Find(r => r.Id == runId);
            if (run is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This look is no longer kept. Start a new one.",
                    new { reason = UnknownRun }, ct);
                return;
            }
        }
        else run = Begin();

        if (request.GetStringParam("retry") is { Length: > 0 } retry)
        {
            if (!_sources.Any(s => s.Id == retry))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "There is no such source",
                    new { reason = UnknownSource }, ct);
                return;
            }
            run.Retry(retry);
        }

        var after = request.GetParam("after") is { ValueKind: System.Text.Json.JsonValueKind.Number } a && a.TryGetInt64(out var n) ? n : (long?)null;
        await client.ReplyAsync(request, await run.WaitAsync(after, MaxWait, ct), ct);
    }

    private StartRun Begin()
    {
        var run = new StartRun(_sources, _time,
            (id, ex) => ServerLog.Log($"start.found: {id} could not be read: {ex.GetType().Name}"));
        lock (_gate)
        {
            _runs.Add(run);
            if (_runs.Count > MaxRuns) _runs.RemoveAt(0);
        }
        return run;
    }
}
