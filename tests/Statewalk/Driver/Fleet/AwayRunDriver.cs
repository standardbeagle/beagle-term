using System.Globalization;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/away-run.kdl over the daemon's own poller, snapshot and FleetAwayRuns (a FleetAllocations with polling switched off, so the
/// driver runs every poll), with a fake tman and a test clock. r1 carries the Claude session of an agent terminal of this daemon.
///
/// Bindings: whether runner-a answers, whether its run list can be read, and what became of r1 are the fake tman's; a silence is six
/// polls two minutes apart, a lost answer one poll that fails. After every poll the missing runs are looked up;
/// userReads = the window's answer (FleetAwayRuns.TryAnswer).
/// Observed: r1 among the allocations, r1 beside the machine, and the questions up.
/// </summary>
sealed class AwayRunDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-goes-away";
    private const string Machine = "runner-a";
    private const string Session = "5e55104e-0000-4000-8000-000000000001";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly FleetAllocations _alloc;
    private readonly FleetMachinePoller _poller;
    private readonly FleetAwayRuns _away;
    private readonly List<OveruseQuestion> _open = [];
    private bool _answers = true, _listRead = true;
    private string _truth = "Runs", _read = "no";

    public AwayRunDriver()
    {
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new NoLauncher(), transportOf: s => new LocalTransport(s.Name),
            time: _time, startPolling: false, localName: Machine);
        _alloc.Agents = () => [new FleetAgentFact("sw-agent", "lead", "claude", "idle", null, null, Session)];
        _alloc.AwayRuns = _away = new FleetAwayRuns(_alloc.Poller, q => { _open.Add(q); return true; }, (_, id) => _open.RemoveAll(q => q.Id == id), _time, startTimer: false);
        _poller = _alloc.Poller(_alloc.LocalMachine)!;
        _poller.Run = (_, args, _, _) => Task.FromResult(Tman(args));
    }

    public void Dispose() => _alloc.Dispose();

    public async Task<Reply?> StartAsync()
    {
        await PollAsync();
        return null;
    }

    private async Task PollAsync(int times = 1, int seconds = 120)
    {
        for (var i = 0; i < times; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(seconds));
            await _poller.PollOnceAsync(CancellationToken.None);
            _alloc.Snapshot();
            await _away.SettleAsync(CancellationToken.None);
        }
    }

    private TmanResult Tman(IReadOnlyList<string> args)
    {
        if (!_answers) return new TmanResult(-1, "", "", TimedOut: true, StartFailed: false);
        TmanResult Says(string text) => new(0, text, "", false, false);
        return args[0] switch
        {
            "queue" => Says("""{"schema":2,"queues":[{"name":"default","budget":{"cores":8,"memMb":8192},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":8192}}]}"""),
            "ls" when !_listRead => new TmanResult(1, "", "tman: the store is locked", false, false),
            "ls" => Says(_truth == "Runs" ? $$"""{"runs":[{"id":"r1","state":"running","name":"suite","agentSession":"{{Session}}"}],"holds":[]}""" : """{"runs":[],"holds":[]}"""),
            // `tman status --json` prints the record itself, not the listing's fields; Lost is what a restart leaves there.
            "status" => Says(_truth switch
            {
                "Lost" => """{"Schema":2,"Id":"r1","State":2,"StartedUtc":"2026-12-24T09:00:00Z","HeartbeatUtc":"2026-12-24T10:05:00Z","ExitCode":null,"KillReason":"child exit status unknown","IsFinished":true,"Outcome":"unknown","OutcomeCause":"exit-unknown"}""",
                "Finished" => """{"Schema":2,"Id":"r1","State":1,"StartedUtc":"2026-12-24T09:00:00Z","HeartbeatUtc":"2026-12-24T10:05:00Z","ExitCode":0,"KillReason":null,"IsFinished":true,"Outcome":"passed"}""",
                _ => """{"Schema":2,"Id":"r1","State":0,"StartedUtc":"2026-12-24T09:00:00Z","HeartbeatUtc":"2026-12-24T10:05:00Z","IsFinished":false}""",
            }),
            _ => Says("usage: tman"),
        };
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "finishes": _truth = "Finished"; return Reply.Done();
            case "dies": _truth = "Lost"; return Reply.Done();
            case "goesSilent": return await SilenceAsync();
            case "silentAgain":
                await SilenceAsync();
                return await AnswerAsync(listRead: true);
            case "losesAnAnswer": return await MissAsync();
            case "blinks": return await MissAsync() is { } missed && _poller.Last.State != "stale" ? missed : await AnswerAsync(listRead: true);
            case "answersUnread": return await AnswerAsync(listRead: false);
            case "answersRunning" or "answersFinished" or "answersLost": return await AnswerAsync(listRead: true);
            case "userReads":
                if (_open.LastOrDefault() is not { } q) return Reply.Fault("no notice is up");
                _read = "yes";
                return _away.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.OkChoice) ? Reply.Done() : Reply.Fault("the answer was not taken");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> SilenceAsync()
    {
        _answers = false;
        await PollAsync(6);
        return Reply.Done();
    }

    private async Task<Reply> MissAsync()
    {
        _answers = false;
        await PollAsync(seconds: 5);
        return _poller.Last.State == "stale" ? Reply.Done() : Reply.Fault($"one lost answer made the machine {_poller.Last.State}");
    }

    private async Task<Reply> AnswerAsync(bool listRead)
    {
        (_answers, _listRead) = (true, listRead);
        await PollAsync(2);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Truth") return Task.FromResult(Reply.Ok(_truth));
        var snap = _alloc.Snapshot();
        var listed = snap.Allocations.Any(a => a.Id == "r1");
        var away = snap.Machines.Any(m => m.Away?.Runs.Any(x => x.Id == "r1") == true);
        var state = (listed, away, _open.Count) switch
        {
            (true, false, 0) => _poller.Last.State == "stale" ? "Quiet" : "Listed",
            (false, true, 0) => "Away",
            (false, false, 1) => "Told",
            (false, false, 0) => _read == "yes" ? "Read" : _listRead ? "Over" : "Back",
            var other => $"listed={other.listed} away={other.away} notices={other.Count}",
        };
        return Task.FromResult(Reply.Ok(state, new() { ["read"] = _read }));
    }

    private sealed class LocalTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    private sealed class NoLauncher : IHoldLauncher
    {
        public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine) => null;
    }
}
