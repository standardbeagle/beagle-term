using System.Globalization;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Leftovers;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/leftover-reaper.kdl over two real <see cref="LeftoverWatch"/>es, the first server's and its successor's, that look at one
/// process table on a test clock.
///
/// Bindings: a sweep = <see cref="LeftoverWatch.SweepAsync"/> every minute for longer than <see cref="LeftoverWatch.IdleFor"/>;
/// readerGoes = the kernel's answer about the follower's pipe turns; userEndsAll = <see cref="LeftoverWatch.ReapNowAsync"/> with every pid of the table, of the server that has the terminals (during the
/// hand-over: of both); begins = the first server lets go of its terminals and what it saw goes over as in the manifest; finishes = the
/// next one reads it; userPresses = the press as the notices get it.
/// Observed: whether each process is in the table and its owner is, and the host notices' store.
/// </summary>
sealed class LeftoverReaperDriver : IScenarioDriver, ILeftoverHost
{
    public const string Fixture = "agent-with-a-server-and-a-job-through-an-upgrade";
    private const int AgentPid = 50, Server = 90, Detached = 91, Job = 92, Follower = 93, Logger = 94, Child = 95;
    private const string First = "first", Second = "second";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-30T16:43:45Z", CultureInfo.InvariantCulture));
    private readonly Dictionary<int, ProcFacts> _table = [];
    private readonly PostStore _posts;
    private readonly HostNotices _notices;
    private readonly HashSet<string> _firstHas = [First, Second], _nextHas = [];
    private readonly LeftoverWatch _first, _next;
    private HandedLeftovers? _handed;
    private string _upgrade = "Before";
    private bool _idle, _closed, _readerGone;
    private long _cpu;

    public LeftoverReaperDriver()
    {
        _posts = new PostStore(null, _time);
        _notices = new HostNotices(_posts, _time, "hub");
        _first = Watch(_firstHas, () => _upgrade == "Before");
        _next = Watch(_nextHas, () => _upgrade == "After");
        Add(new ProcFacts(AgentPid, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        Add(Started(Server, First, agent: true));
        Add(Started(Detached, First, agent: true) with { IgnoresHangup = true });
        Add(Started(Job, Second, agent: false));
        Add(Started(Follower, First, agent: true) with { Name = "tail", Args = ["-f", "one.log"] });
        Add(Started(Logger, First, agent: true) with { Name = "tail", Args = ["-f", "two.log"] });
        Add(Started(Child, First, agent: true) with { Name = "tail", Args = ["-f", "three.log"], ParentPid = AgentPid });
        _posts.Add(new Post("", Post.HostProjectKey, "hub", "action", "warning", "beagleterm.server", HostNotices.LeftoversFoundKey,
            "36 leftover processes on hub", "", null, [new PostAction("reap", "Clean up", "event"), new PostAction("keep", "Keep", "event")],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null, Scope: Post.HostScope, Demand: "decide"));
    }

    private LeftoverWatch Watch(HashSet<string> terminals, Func<bool> settled) =>
        new(this, () => terminals.ToHashSet(), () => new HashSet<int>(), instance: "default", time: _time, settled: settled) { Notices = _notices };

    private void Add(ProcFacts p) => _table[p.Pid] = p;

    private static ProcFacts Started(int pid, string terminal, bool agent)
    {
        var env = new Dictionary<string, string> { ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default" };
        if (agent) env["CLAUDE_PID"] = AgentPid.ToString(CultureInfo.InvariantCulture);
        return new(pid, 1, 1000, 60, "node", [], null, env, Session: 80);
    }

    public void Dispose()
    {
        _first.Dispose();
        _next.Dispose();
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "begins":
                _handed = _first.Export();
                _upgrade = "Passing";
                _firstHas.Clear();
                return Reply.Done();
            case "takesFirst":
                _nextHas.Add(First);
                _upgrade = "PassedOne";
                return Reply.Done();
            case "takesSecond":
                if (!_closed) _nextHas.Add(Second);
                _upgrade = "PassedBoth";
                return Reply.Done();
            case "finishes":
                _next.Import(_handed!);
                _upgrade = "After";
                return Reply.Done();
            case "firstSweeps" or "firstSweepsLate": return await SweepAsync(_first);
            case "nextSweeps" or "nextSweepsEarly": return await SweepAsync(_next);
            case "userEndsAll": return await EndAllAsync(_upgrade == "Before" ? _first : _next);
            case "userEndsAllMeanwhile":
                await EndAllAsync(_first);
                return await EndAllAsync(_next);
            case "agentEnds":
                _table.Remove(AgentPid);
                if (_table.TryGetValue(Child, out var child)) Add(child with { ParentPid = 1 });
                return Reply.Done();
            case "closes":
                _closed = true;
                (_upgrade == "Before" ? _firstHas : _nextHas).Remove(Second);
                (_upgrade == "Before" ? _first : _next).OnTerminalEnded(Second);
                return Reply.Done();
            case "readerGoes":
                _readerGone = true;
                return Reply.Done();
            case "runsDry":
                _idle = true;
                return Reply.Done();
            case "userPresses":
                if (Question() is not { } question || _posts.Press(question.Id, "reap") is not { } pressed) return Reply.Fault("no question is up");
                return _notices.OnPressed(pressed) ? Reply.Done() : Reply.Fault("the press was not taken");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>A minute, not the watch's own interval: a detached job is over only after half an hour of them.</summary>
    private static readonly TimeSpan Look = TimeSpan.FromMinutes(1);

    private async Task<Reply> SweepAsync(LeftoverWatch watch)
    {
        for (var looked = TimeSpan.Zero; looked <= LeftoverWatch.IdleFor + LeftoverWatch.Grace; looked += Look)
        {
            _time.Advance(Look);
            if (!_idle) _cpu++;
            await watch.SweepAsync(CancellationToken.None);
        }
        return Reply.Done();
    }

    private async Task<Reply> EndAllAsync(LeftoverWatch watch)
    {
        await watch.ReapNowAsync([.. _table.Keys], CancellationToken.None);
        return Reply.Done();
    }

    private Post? Question() => _posts.List(Post.HostProjectKey, filter: p => p.Key == HostNotices.LeftoversFoundKey && p.InQueue).FirstOrDefault();

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Upgrade" => Reply.Ok(_upgrade),
        "Agent" => Reply.Ok(AgentRuns ? "Running" : "Ended"),
        "Terminal" => Reply.Ok(_closed ? "Closed" : "Open"),
        "Process" => Reply.Ok(instance switch
        {
            "job" => Of(Job, !_closed),
            "follower" => Of(Follower, AgentRuns && !_readerGone),
            "logger" => Of(Logger, AgentRuns),
            "child" => Of(Child, AgentRuns),
            _ => Of(Server, AgentRuns),
        }),
        "Reader" => Reply.Ok(_readerGone ? "Gone" : "There"),
        "Detached" => Reply.Ok(Of(Detached, AgentRuns) is var state && state == "Left" ? (_idle ? "Idle" : "Working") : state),
        "Question" => Reply.Ok(Question() is null ? "Gone" : "Up"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private bool AgentRuns => _table.ContainsKey(AgentPid);

    private string Of(int pid, bool ownerRuns) => !_table.ContainsKey(pid) ? "Over" : ownerRuns ? "Used" : "Left";

    // ---- the computer ----------------------------------------------------------------------------------------------

    public uint Uid => 1000;
    public string? OwnCgroup => null;
    public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot(bool fresh = false) =>
        [.. _table.Values.Select(p => new AgentProcessDetector.ProcInfo(p.Pid, p.ParentPid, p.Name, p.Args, p.Pid == Detached ? _cpu : 0))];
    public ProcFacts? Read(AgentProcessDetector.ProcInfo info) => _table.GetValueOrDefault(info.Pid);
    public long RssBytes(int pid) => 4096;
    public SignalOutcome Signal(int pid, ulong startTicks, int signal) => _table.Remove(pid) ? SignalOutcome.Sent : SignalOutcome.Gone;
    public bool IsAlive(int pid, ulong startTicks) => _table.ContainsKey(pid);
    public bool MayBeConnected(IReadOnlyCollection<int> pids) => false;
    /// <summary>The logger writes to a file; nobody ever read what the agent's own child writes.</summary>
    public bool OutputIsUnread(int pid) => pid == Child || (pid == Follower && _readerGone);
    public Func<int, IReadOnlyCollection<int>?> InputWriters() => _ => [];
}
