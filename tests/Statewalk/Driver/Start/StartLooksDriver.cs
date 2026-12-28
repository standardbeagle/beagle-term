using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Start;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/start-looks.kdl against <see cref="StartRpcHandler"/> with one source, whose read ends when the scenario says so.
///
/// Bindings:
///   sourceFails                             the read ends with an error; the page's held request is answered
///   retry                                   start.found {runId, retry}, then start.found {runId, after}, which is held
///   othersOpen / othersOpenWhileItWaits     start.found {} eight times
///   startsAnew                              start.found {runId} is refused unknown-run; start.found {}, then one that is held
/// Observed: whether the page's request is held, and start.found {runId}.
/// </summary>
sealed class StartLooksDriver : IScenarioDriver
{
    public const string Fixture = "start-looks";

    private sealed class Source : IStartSource
    {
        public string Id => "source";
        public StartReading Read() => throw new InvalidOperationException("the driver plays the read");
    }

    private readonly Peer _page = new();
    private readonly Peer _others = new();
    private readonly StartRpcHandler _handler;
    private TaskCompletionSource<StartReading> _reading = new();
    private Task<JsonElement>? _held;
    private string _runId = "";
    private bool _cutOff;

    public StartLooksDriver() =>
        _handler = new StartRpcHandler([new SharedStartRead(new Source(), _ => (_reading = new()).Task)], new FakeTimeProvider());

    public async Task<Reply?> StartAsync()
    {
        await BeginAsync();
        return null;
    }

    public void Dispose() { }

    private Task<JsonElement> AskAsync(Peer peer, JsonObject args) => Rpc.CallAsync(_handler, peer, StartCapabilityMethods.Found, args);

    private async Task BeginAsync()
    {
        var look = (await AskAsync(_page, [])).GetProperty("result");
        _runId = look.GetProperty("runId").GetString()!;
        Hold(look);
    }

    /// <summary>The page's request for the next change: in the handler, and held there, before this returns.</summary>
    private void Hold(JsonElement look) =>
        _held = AskAsync(_page, new JsonObject { ["runId"] = _runId, ["after"] = look.GetProperty("revision").GetInt64() });

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "sourceFails":
                _reading.SetException(new IOException("the scenario made it fail"));
                if (Rpc.Refusal(await _held!) is { } lost) return lost;
                _held = null;
                break;
            case "retry":
                var again = await AskAsync(_page, new JsonObject { ["runId"] = _runId, ["retry"] = "source" });
                if (Rpc.Refusal(again) is { } refused) return refused;
                Hold(again.GetProperty("result"));
                break;
            case "othersOpen" or "othersOpenWhileItWaits":
                for (var i = 0; i < StartRpcHandler.MaxRuns; i++) await AskAsync(_others, []);
                break;
            case "startsAnew":
                if (Rpc.Refusal(await AskAsync(_page, new JsonObject { ["runId"] = _runId })) is null) return Reply.Fault("the look is still kept");
                await BeginAsync();
                break;
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var held = _held is { IsCompleted: false };
        var asked = await AskAsync(_page, new JsonObject { ["runId"] = _runId });
        var gone = asked.TryGetProperty("error", out _);
        _cutOff |= held && gone;
        return machine switch
        {
            "Look" => Reply.Ok(gone ? "Gone" : held ? "Waited" : "Answered"),
            "Page" => Reply.Ok(_cutOff ? "CutOff" : "Following"),
            _ => Reply.Fault($"no machine {machine}"),
        };
    }
}
