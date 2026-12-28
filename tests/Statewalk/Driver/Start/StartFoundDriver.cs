using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Start;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/start-found.kdl against <see cref="StartRpcHandler"/> with two sources, on a test clock. A source's read ends when
/// the scenario says so: nothing on this computer is read.
///
/// Bindings:
///   answers* / hasNothing* / fails* / answersTooLate   the source's read ends with one entry, with none, or with an error
///   settles                                            the clock moves 1.5 s
///   limitPasses / bothLimitsPass                       the clock moves 5 s
///   retry                                              start.found {runId, retry}
/// Observed: start.found {runId}, as the page reads it. Rows: the ids there when the list was first seen settled still stand
/// first.
/// </summary>
sealed class StartFoundDriver : IScenarioDriver
{
    public const string Fixture = "start-found";

    /// <summary>A source as the scenario plays it. The handler asks for a read; it lasts until <see cref="End"/>.</summary>
    private sealed class Played(string id) : IStartSource
    {
        private TaskCompletionSource<StartReading>? _reading;
        public string Id => id;
        public StartReading Read() => throw new InvalidOperationException("the driver plays the read");
        public Task<StartReading> Begin() => (_reading = new()).Task;
        public void End(Action<TaskCompletionSource<StartReading>> how) => how(_reading!);
    }

    private readonly FakeTimeProvider _clock = new();
    private readonly Peer _page = new();
    private readonly Dictionary<string, Played> _sources = new() { ["first"] = new("first"), ["second"] = new("second") };
    private readonly StartRpcHandler _handler;
    private string _runId = "";
    private List<string>? _settled;

    public StartFoundDriver() =>
        _handler = new StartRpcHandler(_sources.Values.Select(s => new SharedStartRead(s, _ => s.Begin())), _clock);

    public async Task<Reply?> StartAsync()
    {
        _runId = (await Rpc.CallAsync(_handler, _page, StartCapabilityMethods.Found, new JsonObject())).GetProperty("result").GetProperty("runId").GetString()!;
        return null;
    }

    public void Dispose() { }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "answers" or "answersLast" or "answersLate":
                _sources[r.Instance!].End(t => t.SetResult(Entry(r.Instance!)));
                break;
            case "answersTooLate":
                // Its read may have ended already; one read ends once.
                _sources[r.Instance!].End(t => t.TrySetResult(Entry(r.Instance!)));
                break;
            case "hasNothing" or "hasNothingLast":
                _sources[r.Instance!].End(t => t.SetResult(new StartReading([])));
                break;
            case "fails" or "failsLast":
                _sources[r.Instance!].End(t => t.SetException(new IOException("the scenario made it fail")));
                break;
            case "settles":
                _clock.Advance(StartRun.SettleAfter);
                break;
            case "limitPasses" or "bothLimitsPass":
                _clock.Advance(StartRun.SourceLimit);
                break;
            case "retry":
                if (Rpc.Refusal(await Rpc.CallAsync(_handler, _page, StartCapabilityMethods.Found,
                        new JsonObject { ["runId"] = _runId, ["retry"] = r.Instance })) is { } refused) return refused;
                break;
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await LookAsync();
        return Reply.Done();
    }

    private static StartReading Entry(string source) => new([new StartEntry($"{source}:entry", source, source, Command: source)]);

    private async Task<JsonElement> LookAsync()
    {
        var look = (await Rpc.CallAsync(_handler, _page, StartCapabilityMethods.Found, new JsonObject { ["runId"] = _runId })).GetProperty("result");
        if (_settled is null && look.GetProperty("settled").GetBoolean()) _settled = Rows(look);
        return look;
    }

    private static List<string> Rows(JsonElement look) => [.. look.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var look = await LookAsync();
        switch (machine)
        {
            case "Source":
                var state = look.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == instance).GetProperty("state").GetString();
                var listed = Rows(look).Contains($"{instance}:entry");
                if (listed != (state == StartSourceStates.Found)) return Reply.Fault($"{instance} is {state}, and its entry is {(listed ? "" : "not ")}in the list");
                return state switch
                {
                    StartSourceStates.Pending => Reply.Ok("Pending"),
                    StartSourceStates.Found => Reply.Ok("Found"),
                    StartSourceStates.Nothing => Reply.Ok("Nothing"),
                    StartSourceStates.Failed => Reply.Ok("Failed"),
                    StartSourceStates.TimedOut => Reply.Ok("TimedOut"),
                    _ => Reply.Fault($"{instance} is {state}"),
                };
            case "List":
                return Reply.Ok(look.GetProperty("settled").GetBoolean() ? "Settled" : "Moving");
            case "Rows":
                return Reply.Ok(_settled is null || Rows(look).Take(_settled.Count).SequenceEqual(_settled) ? "Kept" : "Moved");
            default:
                return Reply.Unsupported($"no observation for {machine}");
        }
    }
}
