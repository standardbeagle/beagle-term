using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.Start;

/// <summary>
/// <c>start.found {runId?, after?, retry?}</c> → <see cref="StartFoundResponse"/> (docs/features/start-page.md). The one
/// place that decides what was found and in what order; the page draws the answer. A look is a <see cref="StartRun"/>;
/// the <see cref="MaxRuns"/> last used are kept, and one that is no longer kept is refused <c>unknown-run</c>. A look a page
/// waits on is not let go for another's (docs/states/start-looks.md).
/// </summary>
internal sealed class StartRpcHandler : CapabilityHandler
{
    internal const int MaxRuns = 8;
    /// <summary>The most kept while pages wait on them; past this the longest unused goes, waited on or not.</summary>
    internal const int MostRuns = 64;
    internal const string UnknownRun = "unknown-run";
    internal const string UnknownSource = "unknown-source";

    /// <summary>A waiting request is answered at least this often, so none is held for good.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly SharedStartRead[] _sources;
    private readonly TimeProvider _time;
    private readonly List<Kept> _runs = [];

    /// <summary>A look, and how many requests it is answering. The list has the longest unused first.</summary>
    private sealed class Kept(StartRun run)
    {
        public StartRun Run { get; } = run;
        public int Answering;
    }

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
        Kept? look;
        if (request.GetStringParam("runId") is { Length: > 0 } runId)
        {
            lock (_gate) look = UseLocked(_runs.Find(r => r.Run.Id == runId));
            if (look is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This look is no longer kept. Start a new one.",
                    new { reason = UnknownRun }, ct);
                return;
            }
        }
        else look = Begin();

        try { await AnswerAsync(client, request, look.Run, ct); }
        finally
        {
            lock (_gate)
            {
                look.Answering--;
                TouchLocked(look); // the page asks for its next change now
                TrimLocked();
            }
        }
    }

    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, StartRun run, CancellationToken ct)
    {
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

    private Kept Begin()
    {
        var run = new StartRun(_sources, _time,
            (id, ex) => ServerLog.Log($"start.found: {id} could not be read: {ex.GetType().Name}"));
        lock (_gate)
        {
            var look = UseLocked(new Kept(run))!;
            TrimLocked();
            return look;
        }
    }

    private Kept? UseLocked(Kept? look)
    {
        if (look is null) return null;
        TouchLocked(look);
        look.Answering++;
        return look;
    }

    private void TouchLocked(Kept look)
    {
        _runs.Remove(look);
        _runs.Add(look);
    }

    /// <summary>One that is let go ends by itself: its reads end or pass their limit.</summary>
    private void TrimLocked()
    {
        for (var i = _runs.Count - MaxRuns - 1; i >= 0; i--)
            if (_runs[i].Answering == 0) _runs.RemoveAt(i);
        while (_runs.Count > MostRuns) _runs.RemoveAt(0);
    }
}
