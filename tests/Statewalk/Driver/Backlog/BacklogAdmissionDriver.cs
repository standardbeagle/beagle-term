using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-admission.kdl against a real BacklogService. The processor's reading and the terminals are this driver.
///
/// Bindings:
///   rises, falls        the next reading says so; nobody looks yet
///   fiveMinutesPass     the test clock
///   looks…, …starts     BacklogService.TickAsync
///   byHand              the item as "Start now" in a window leaves it, and a tick
/// Observed: the items in the store, their age by the test clock, and whether the service has stopped starts. The pressure and the level at a
/// start are taken where the service asks for the terminal. An item that waits while starts are stopped must say why.
/// </summary>
sealed class BacklogAdmissionDriver : IScenarioDriver
{
    public const string Fixture = "three-items-on-a-busy-machine";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BacklogService _daemon;
    private readonly Dictionary<string, string> _ids = [];
    private readonly Dictionary<string, (int Under, int Level)> _starts = [];
    private readonly HashSet<string> _live = [];
    private int _pressure = 65;
    /// <summary>The level that held when the tick under way began.</summary>
    private int _level;

    public BacklogAdmissionDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _daemon = new BacklogService(new BacklogStore(null), _time, maxRunning: 16)
        {
            NudgeOnChange = false,
            InstanceId = "daemon-1",
            ProjectRoot = project => Directory.CreateDirectory(Path.Combine(_root, project)).FullName,
            ReadCpu = () => new HostCpuReading(_pressure, FreeCores: 3.2, Cores: 8),
            IsLive = _live.Contains,
            Start = (item, _, _, _) =>
            {
                _starts[item.Id] = (_pressure, _level);
                _live.Add("p-" + item.Id);
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
    }

    public async Task<Reply?> StartAsync()
    {
        foreach (var (name, priority) in new[] { ("low", BacklogPriority.Low), ("next", BacklogPriority.Low), ("normal", BacklogPriority.Normal) })
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            _ids[name] = _daemon.Add(new BacklogService.AddRequest(name, name, BacklogAgents.Claude, "do it", null, null, priority, null, null, null)).Item!.Id;
        }
        await LookAsync();
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "rises": _pressure = _pressure == 10 ? 30 : 65; break;
            case "falls": _pressure = _pressure == 65 ? 30 : 10; break;
            case "fiveMinutesPass": _time.Advance(BacklogCpuRoom.YoungFor); break;
            case "byHand":
                _daemon.Store.Put(Item("next") with { StartAskedAt = _time.GetUtcNow().UtcDateTime, StartAskedByUser = true });
                await LookAsync();
                break;
            case "looksAndStops" or "looksAndWaits" or "looksAndStartsNone" or "looksBesideAYoungOne" or "starts" or "lowStarts" or "nextStarts":
                await LookAsync();
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    private Task LookAsync()
    {
        _level = Level;
        return _daemon.TickAsync(CancellationToken.None).WaitAsync(Bound);
    }

    private int Level => (int)(_daemon.CpuRoom.IsShort ? BacklogCpuLimits.Default.GoOnUnder : BacklogCpuLimits.Default.StopAt);

    private BacklogItem Item(string name) => _daemon.Store.Get(_ids[name])!;

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Cpu" => Reply.Ok(_pressure switch { 10 => "Idle", 30 => "Between", _ => "Short" }, Fields(("pressure", _pressure))),
        "Gate" => Reply.Ok(_daemon.CpuRoom.IsShort ? "Stopped" : "Open", Fields(("level", Level))),
        "Normal" or "Low" or "Next" => ObserveItem(Item(instance), instance),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply ObserveItem(BacklogItem item, string name)
    {
        if (item.IsWaiting)
        {
            var (wait, text) = _daemon.WaitOf(item);
            if (_daemon.CpuRoom.IsShort && (wait, text) != (BacklogWaits.Capacity, BacklogCpuRoom.ShortText))
                return Reply.Fault($"starts are stopped, and {name} says {wait}: {text}");
        }
        var start = item.StartAskedByUser ? default : _starts.GetValueOrDefault(item.Id);
        var fields = Fields(("under", start.Under));
        if (name == "normal") fields["level"] = item.IsWaiting ? LevelBefore : start.Level;
        return Reply.Ok(item switch
        {
            { IsWaiting: true } => "Waiting",
            { State: BacklogStates.Running, StartedAt: { } at } when _time.GetUtcNow().UtcDateTime - at >= BacklogCpuRoom.YoungFor => "Grown",
            { State: BacklogStates.Running } => item.StartAskedByUser ? "ByHand" : "Young",
            _ => $"Other({item.State})",
        }, fields);
    }

    /// <summary>What the model says of an item that has not started.</summary>
    private const int LevelBefore = 40;

    private static Dictionary<string, JsonNode?> Fields(params (string Name, int Value)[] values) => values.ToDictionary(v => v.Name, v => (JsonNode?)JsonValue.Create(v.Value));

    public void Dispose()
    {
        _daemon.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
