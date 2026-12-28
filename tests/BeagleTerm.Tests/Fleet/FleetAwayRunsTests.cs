using BeagleTerm.Formatting;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The runs of a machine that stops answering (FleetAwayRuns). The life of one is the model's (tests/Statewalk/models/away-run.kdl);
/// here are the cases it leaves out: whose runs count, lookups that are not answered, several at once, what is said.
/// </summary>
public sealed class FleetAwayRunsTests : IDisposable
{
    private const string Session = "5e55104e-0000-4000-8000-000000000001";
    // How tman's record says it: after a restart, of a run it had to end itself, of a stop by a signal, and of a normal end.
    private const string Restarted = "\"State\":2,\"KillReason\":\"child exit status unknown\",\"Outcome\":\"unknown\",\"OutcomeCause\":\"exit-unknown\"";
    private const string Reaped = "\"State\":3,\"KillReason\":\"runner died; orphan reaped\",\"Outcome\":\"infra-failed\",\"OutcomeCause\":\"lost\"";
    private const string Stopped = "\"State\":2,\"KillReason\":\"its terminal closed\",\"Outcome\":\"cancelled\",\"OutcomeCause\":\"cancelled\",\"CancelledBy\":\"owner\"";
    private const string Passed = "\"State\":1,\"ExitCode\":0,\"Outcome\":\"passed\"";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly FleetAllocations _alloc;
    private readonly FleetAwayRuns _away;
    private readonly List<OveruseQuestion> _open = [];
    private readonly List<string> _lookedUp = [];
    private bool _answers = true, _refuses, _throws;
    private readonly List<string> _asked = [];
    private List<string> _runs = [];
    private Func<string, TmanResult> _status = id => Says(Record(id, Restarted));

    public FleetAwayRunsTests()
    {
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), time: _time, startPolling: false, localName: "runner-a");
        _alloc.Agents = () => [new FleetAgentFact("p1", "lead", "claude", "idle", null, null, Session)];
        _alloc.AwayRuns = _away = new FleetAwayRuns(_alloc.Poller, q =>
            {
                _asked.Add(q.Id);
                if (_throws) throw new InvalidOperationException("no surface");
                if (_refuses) return false;
                _open.Add(q);
                return true;
            },
            (_, id) => _open.RemoveAll(q => q.Id == id), _time, startTimer: false, formats: () => new ViewerFormats("en-US", "UTC", "h12", 7), look: _alloc.LookAtRuns);
        _alloc.Poller("runner-a")!.Run = (_, args, _, _) => Task.FromResult(Tman(args));
    }

    public void Dispose() => _alloc.Dispose();

    private static TmanResult Says(string text) => new(0, text, "", false, false);
    private static TmanResult Fails(int exit, string error) => new(exit, "", error, false, false);

    /// <summary>What <c>tman status --json</c> prints: the record itself, not the listing's fields.</summary>
    private static string Record(string id, string end) =>
        $$"""{"Schema":2,"Id":"{{id}}","IsFinished":true,"StartedUtc":"2026-12-24T09:00:00Z","HeartbeatUtc":"2026-12-24T10:05:00Z",{{end}}}""";

    /// <summary>A run as tman lists it; <paramref name="more"/> is what else it says of it.</summary>
    private static string Run(string id, string state = "running", string more = "\"agentSession\":\"" + Session + "\"") =>
        $$"""{"id":"{{id}}","state":"{{state}}","name":"{{id}}-suite",{{more}}}""";

    private TmanResult Tman(IReadOnlyList<string> args)
    {
        if (!_answers) return new TmanResult(-1, "", "", TimedOut: true, StartFailed: false);
        switch (args[0])
        {
            case "queue": return Says("""{"schema":2,"queues":[{"name":"default","budget":{"cores":8,"memMb":8192},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":8192}}]}""");
            case "ls": return Says($$"""{"runs":[{{string.Join(',', _runs)}}],"holds":[]}""");
            case "status": _lookedUp.Add(args[1]); return _status(args[1]);
            default: return Says("usage: tman");
        }
    }

    private async Task PollAsync(int times = 1, int seconds = 120, bool watched = true)
    {
        for (var i = 0; i < times; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(seconds));
            await _alloc.Poller("runner-a")!.PollOnceAsync(CancellationToken.None);
            if (watched) _alloc.Snapshot();
            await _away.SettleAsync(CancellationToken.None);
        }
    }

    /// <summary>The machine lists <paramref name="runs"/>, and is silent for ten minutes.</summary>
    private async Task SilentWithAsync(params string[] runs)
    {
        _runs = [.. runs];
        await PollAsync();
        _answers = false;
        await PollAsync(5);
    }

    private async Task BackWithAsync(params string[] runs)
    {
        (_answers, _runs) = (true, [.. runs]);
        await PollAsync();
    }

    private FleetAwayWire? Away => Assert.Single(_alloc.Snapshot().Machines).Away;

    [Fact]
    public async Task OnlyRunsStartedFromHereAreKept()
    {
        await SilentWithAsync(Run("mine"), Run("waits", "queued"), Run("theirs", more: "\"agentSession\":\"another\""),
            Run("named", more: "\"labels\":{\"agent\":\"lead\"}"), Run("nested", more: "\"parentId\":\"mine\",\"agentSession\":\"" + Session + "\""));
        Assert.Equal([("mine", "running"), ("waits", "waiting")], Away!.Runs.Select(r => (r.Id, r.State)));
        Assert.Equal(DateTimeOffset.Parse("2026-12-24T10:02:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(), Away.LastSeenAt);
        Assert.Empty(_alloc.Snapshot().Allocations);

        await BackWithAsync();
        Assert.Equal(["mine", "waits"], _lookedUp.Order());
        Assert.Null(Away);
    }

    [Fact]
    public async Task WhatIsLostIsSaidInOneNotice()
    {
        await SilentWithAsync(Run("a"), Run("b", "queued"), Run("c"));
        _status = id => Says(Record(id, id switch { "a" => Restarted, "b" => Reaped, _ => Passed }));
        await BackWithAsync();

        var q = Assert.Single(_open);
        Assert.Equal("runner-a: 2 runs were lost", q.Title);
        Assert.Contains("- `a-suite`: was running, last seen 10:02 AM", q.Markdown, StringComparison.Ordinal);
        Assert.Contains("- `b-suite`: was waiting to start, last seen 10:02 AM", q.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("c-suite", q.Markdown, StringComparison.Ordinal);
        Assert.False(_away.TryAnswer("another-terminal", q.Id, FleetOveruse.OkChoice));
        Assert.True(_away.TryAnswer(q.OwnerProcessId, q.Id, null));
        Assert.Empty(_open);
    }

    [Fact]
    public async Task AfterOneLostAnswerARestartIsSaid_AndAStopIsNot()
    {
        _runs = [Run("a"), Run("b")];
        await PollAsync();
        _answers = false;
        await PollAsync(seconds: 5);
        Assert.Equal("stale", _alloc.Poller("runner-a")!.Last.State);
        Assert.Null(Away);
        _status = id => Says(Record(id, id == "a" ? Restarted : Stopped));
        await BackWithAsync();
        Assert.Equal(["a", "b"], _lookedUp.Order());
        Assert.Equal("runner-a: a run was lost", Assert.Single(_open).Title);
    }

    [Fact]
    public async Task AfterASilenceARunEndedByASignalIsLost()
    {
        await SilentWithAsync(Run("a"));
        _status = id => Says(Record(id, Stopped));
        await BackWithAsync();
        Assert.Single(_open);
    }

    [Fact]
    public async Task AMachineThatAnswersWithoutTmanIsNotSilent_AndItsRunsAreLookedUpOnceItHasOne()
    {
        await SilentWithAsync(Run("a"));
        Assert.NotNull(Away);
        var run = _alloc.Poller("runner-a")!.Run;
        _alloc.Poller("runner-a")!.Run = (_, args, _, _) =>
        {
            if (args[0] == "status") _lookedUp.Add(args[1]);
            return Task.FromResult(Fails(127, "bash: tman: command not found"));
        };
        await PollAsync(FleetAwayRuns.Tries + 1);
        Assert.Equal("no-tman", _alloc.Poller("runner-a")!.Last.State);
        Assert.Null(Away);
        Assert.Empty(_lookedUp);
        _alloc.Poller("runner-a")!.Run = run;
        await BackWithAsync();
        Assert.Single(_open);
    }

    [Fact]
    public async Task ARunStillListedAtFirst_AndGoneSoonAfter_IsLookedUp_AndLaterItIsNot()
    {
        await SilentWithAsync(Run("a"), Run("b"));
        _status = id => Says(Record(id, Stopped));
        await BackWithAsync(Run("a"), Run("b"));
        Assert.Empty(_lookedUp);
        await BackWithAsync(Run("b"));
        Assert.Equal("runner-a: a run was lost", Assert.Single(_open).Title);
        await PollAsync((int)(FleetAwayRuns.Aftermath / TimeSpan.FromMinutes(2)));
        await BackWithAsync();
        Assert.Equal(["a"], _lookedUp);
    }

    [Fact]
    public async Task ARunThatOneListMissesIsStillOneRun()
    {
        await SilentWithAsync(Run("a"));
        _status = id => Says($$"""{"Schema":2,"Id":"{{id}}","State":0,"IsFinished":false}""");
        await BackWithAsync();
        await BackWithAsync(Run("a"));
        await PollAsync();
        Assert.Equal(["a"], _lookedUp);
        _status = id => Says(Record(id, Restarted));
        await SilentWithAsync(Run("a"));
        await BackWithAsync();
        Assert.Equal("runner-a: a run was lost", Assert.Single(_open).Title);
    }

    [Fact]
    public async Task ALookupWaitsWhileTheMachineHasNoTman()
    {
        await SilentWithAsync(Run("a"));
        _status = _ => Fails(255, "ssh: connection reset");
        await BackWithAsync();
        var poller = _alloc.Poller("runner-a")!;
        var run = poller.Run;
        poller.Run = (_, _, _, _) => Task.FromResult(Fails(127, "bash: tman: command not found"));
        await PollAsync(FleetAwayRuns.Tries + 1);
        (poller.Run, _status) = (run, id => Says(Record(id, Restarted)));
        await BackWithAsync();
        Assert.Single(_open);
    }

    [Fact]
    public async Task WithNoWindowOpenALossIsSaidToo()
    {
        _runs = [Run("a")];
        await PollAsync(watched: false);
        _answers = false;
        await PollAsync(5, watched: false);
        (_answers, _runs) = (true, []);
        await PollAsync(watched: false);
        Assert.Single(_open);
    }

    [Fact]
    public async Task ARunIsCalledByItsOwnName_NotItsAgents()
    {
        await SilentWithAsync(Run("a", more: "\"labels\":{\"agent\":\"lead\"},\"agentSession\":\"" + Session + "\""));
        Assert.Equal("a-suite", Assert.Single(Away!.Runs).Name);
    }

    [Fact]
    public async Task ARunWithoutARecordIsNotCalledLost()
    {
        await SilentWithAsync(Run("a"));
        _status = id => Fails(127, $"tman: no run '{id}'");
        await BackWithAsync();
        await PollAsync(3);
        Assert.Empty(_open);
        Assert.Equal(["a"], _lookedUp);
    }

    [Fact]
    public async Task ALookupThatIsNotAnsweredIsAskedAgain_AndGivenUpInTheEnd()
    {
        await SilentWithAsync(Run("a"));
        var answer = _status;
        _status = _ => Fails(255, "ssh: connection reset");
        await BackWithAsync();
        Assert.Empty(_open);
        _status = answer;
        await PollAsync();
        Assert.Single(_open);

        await SilentWithAsync(Run("b"));
        _status = _ => Fails(1, "tman: the store is locked");
        _lookedUp.Clear();
        await BackWithAsync();
        await PollAsync(FleetAwayRuns.Tries + 3);
        Assert.Equal(FleetAwayRuns.Tries, _lookedUp.Count);
        Assert.Single(_open);
    }

    [Fact]
    public async Task ANoticeTheSurfaceRefusesIsTriedAgain()
    {
        await SilentWithAsync(Run("a"));
        _refuses = true;
        await BackWithAsync();
        (_refuses, _throws) = (false, true);
        await PollAsync();
        Assert.Empty(_open);
        _throws = false;
        await PollAsync(2);
        Assert.Single(_open);
        Assert.Equal(3, _asked.Count);
        Assert.Single(_asked.Distinct());   // the same notice: a try that failed half-way is replaced, not joined
    }

    [Fact]
    public async Task ANameFromTheMachineCannotLeaveItsCodeMarks()
    {
        await SilentWithAsync(Run("a").Replace("a-suite", "x`\\n# y", StringComparison.Ordinal));
        await BackWithAsync();
        Assert.Contains("- `x# y`:", Assert.Single(_open).Markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RunOutcome.InfraFailed, "lost", null, "runner died; orphan reaped", true, true)]
    [InlineData(RunOutcome.Unknown, "exit-unknown", null, "child exit status unknown", true, true)]
    [InlineData(RunOutcome.Cancelled, "caller-gone", RunOutcome.BySystem, "runner died while queued", true, true)]
    [InlineData(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner, "terminated", true, false)]
    [InlineData(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner, "cancelled while queued: its terminal closed", true, false)]
    [InlineData(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner, "interrupted", false, false)]
    [InlineData(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner, "killed via tman kill", false, false)]
    [InlineData(RunOutcome.InfraFailed, "limit-mem", null, null, false, false)]
    [InlineData(RunOutcome.Unknown, "killed", null, null, false, false)]
    [InlineData(RunOutcome.Passed, null, null, null, false, false)]
    public void OnlyARunThatWasTakenAwayIsLost(string outcome, string? cause, string? by, string? killReason, bool afterSilence, bool afterOneLostAnswer)
    {
        Assert.Equal(afterSilence, FleetAwayRuns.IsLost(new RunOutcome(outcome, cause, by), killReason, afterSilence: true));
        Assert.Equal(afterOneLostAnswer, FleetAwayRuns.IsLost(new RunOutcome(outcome, cause, by), killReason, afterSilence: false));
    }
}
