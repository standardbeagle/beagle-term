using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Where another machine's report comes from, and how often it is asked (tests/Statewalk/models/checked/fleet-host-read.kdl and
/// fleet-poll-cadence.kdl): over the connection a window holds when that answers, else by starting ssh; often only while someone looks.
/// </summary>
public sealed class FleetHostReadTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private const string Queue = """
        {"schema":2,"host":{"cores":8,"memMb":16384},
         "queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}
        """;

    private sealed class SshTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => true;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("ssh", [machine, "tman", .. tmanArgs]);
        public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) => ("ssh", [machine, "sh " + string.Join(' ', shArgs)]);
    }

    private readonly TestTempDir _dir = TestTempDir.Create("fleet-host-read");
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-12-20T00:00:00Z");
    private readonly NapClock _time = new(Epoch);
    private readonly FleetAllocations _alloc;
    private readonly FleetMachinePoller _poller;
    private readonly List<string> _asked = [];
    private int _ssh;
    private bool _sshAnswers = true;
    private volatile string _runs = """{"runs":[],"holds":[]}""";
    private Func<string, WindowRequests.Answer?> _window = _ => null;
    // How a window answers a proc read (the pids it was asked for); none by default.
    private Func<IReadOnlyList<int>, WindowRequests.Answer?> _windowProc = _ => null;
    private readonly List<string> _shells = [];

    public FleetHostReadTests()
    {
        var inventory = _dir.File("machines.kdl");
        File.WriteAllText(inventory, "machine \"buildhost3\" { ssh \"me@buildhost3\"; role \"runner\"; host-cores 16 }\nmachine \"buildhost3-win\" { ssh \"me@buildhost3-win\"; os \"windows\"; role \"e2e\" }\n");
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: inventory, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => s.Reach == "local" ? new FleetAllocationRpcTests.FakeTransport(s.Name) : new SshTransport(s.Name),
            time: _time, startPolling: false, localName: "testbox", isMe: _ => false);
        _alloc.AskWindow = (uri, what, pids, _) =>
        {
            lock (_asked) _asked.Add(uri + " " + what);
            return Task.FromResult(what == FleetHostRead.Proc ? _windowProc(pids!) : _window(what));
        };
        _poller = _alloc.Poller("buildhost3")!;
        _poller.Run = (_, args, _, _) =>
        {
            Interlocked.Increment(ref _ssh);
            return Task.FromResult(!_sshAnswers ? new TmanResult(255, "", "ssh: connect to host buildhost3: No route to host", false, false) : args[0] == "ls" ? new TmanResult(0, _runs, "", false, false) : Tman(args));
        };
        _poller.RunShell = (_, args, _, _) =>
        {
            Interlocked.Increment(ref _ssh);
            lock (_shells) _shells.Add(args[^1]);
            return Task.FromResult(_sshAnswers ? Probe(PidsOf(args[^1])) : null);
        };
    }

    /// <summary>What the probe prints for these pids: each one a process started from terminal p&lt;pid&gt;.</summary>
    private static string Probe(IEnumerable<int> pids) =>
        string.Concat(pids.Select(p => $"B {p}\nP {p} 1 bash\nE BEAGLE_PROCESS_ID=p{p}\n"));

    private static IReadOnlyList<int> PidsOf(string shLine) => shLine.Split(' ').Skip(3).Select(int.Parse).ToList();

    public void Dispose()
    {
        _alloc.Dispose();
        _dir.Dispose();
    }

    private static TmanResult Tman(IReadOnlyList<string> args) => new(0, args[0] switch
    {
        "queue" => Queue,
        "ls" => """{"runs":[],"holds":[]}""",
        _ => "usage: tman hold [--json] [--wait] [--running]",
    }, "", false, false);

    private static WindowRequests.Answer Answers(string what) => new(true, JsonSerializer.SerializeToElement(new
    {
        exit = 0,
        stdout = Tman([what switch { "queue" => "queue", "runs" => "ls", _ => "help" }]).Stdout,
        stderr = "",
        timedOut = false,
    }), null);

    [Fact]
    public async Task AMachineAWindowIsConnectedTo_IsReadOverThatConnection_AndNoSshStarts()
    {
        _window = Answers;
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Equal(0, _ssh);
        Assert.Equal(["workspace://me@buildhost3 queue", "workspace://me@buildhost3 hold-help", "workspace://me@buildhost3 run-help", "workspace://me@buildhost3 runs"], _asked);
    }

    [Theory]
    [InlineData(null)]             // no window took the question
    [InlineData("unreachable")]    // it holds no connection to the machine
    [InlineData("bad-request")]    // it is older than the question
    [InlineData("failed")]
    public async Task WithoutAHeldConnection_TheMachineIsAskedOverSsh(string? reason)
    {
        _window = _ => reason is null ? null : new WindowRequests.Answer(false, null, reason);
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Equal(4, _ssh);   // the queue, one `help hold` and one `help run` for every capability, the runs
        var asked = _asked.Count;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.True(_asked.Count > asked, "a window connected since is found by the next poll");
    }

    [Fact]
    public async Task AnAnswerThatIsNotOne_IsNotTaken()
    {
        _window = _ => new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { ok = true }), null);
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Equal(4, _ssh);
    }

    [Fact]
    public async Task AConnectionThatDoesNotAnswer_CostsOneWait_AndIsTriedAgainLater()
    {
        _window = _ => new WindowRequests.Answer(false, null, "timeout");
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Single(_asked);
        Assert.Equal(4, _ssh);

        _time.Advance(FleetHostReader.QuietFor - TimeSpan.FromSeconds(1));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Single(_asked);

        _window = Answers;
        _time.Advance(TimeSpan.FromSeconds(2));
        var before = _ssh;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(before, _ssh);
    }

    [Theory]
    [InlineData("unreachable")]   // a window that gave up inside the asker's ten seconds, and says only that
    [InlineData("failed")]
    public async Task AConnectionThatFailsSlowly_IsPausedLikeOneThatDoesNotAnswer(string reason)
    {
        _alloc.AskWindow = (uri, what, _, _) =>
        {
            lock (_asked) _asked.Add(uri + " " + what);
            _time.Advance(TimeSpan.FromSeconds(9));
            return Task.FromResult<WindowRequests.Answer?>(new WindowRequests.Answer(false, null, reason));
        };
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Single(_asked);

        _time.Advance(FleetHostReader.QuietFor - TimeSpan.FromSeconds(10));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Single(_asked);   // nine seconds once, not nine seconds a poll
    }

    [Fact]
    public async Task AConnectionThatRefusesAtOnce_IsAskedAgainNextPoll()
    {
        _window = _ => new WindowRequests.Answer(false, null, "unreachable");
        await _poller.PollOnceAsync(CancellationToken.None);
        var asked = _asked.Count;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.True(_asked.Count > asked);
    }

    [Fact]
    public async Task OnlyAMachineNoWayReaches_IsUnreachable()
    {
        _sshAnswers = false;
        _window = Answers;
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        _window = _ => new WindowRequests.Answer(false, null, "unreachable");
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal("unreachable", (await _poller.PollOnceAsync(CancellationToken.None)).State);
    }

    [Fact]
    public void OnlyAMachineThatRunsASessionServer_IsAskedThroughAWindow()
    {
        Assert.Equal("workspace://me@buildhost3", FleetAllocations.HeldUriOf(_alloc.Machines.Single(m => m.Name == "buildhost3")));
        Assert.Null(FleetAllocations.HeldUriOf(_alloc.Machines.Single(m => m.Name == "buildhost3-win")));
        Assert.Null(FleetAllocations.HeldUriOf(_alloc.Machines.Single(m => m.Reach == "local")));
    }

    [Fact]
    public void AMachineIsAskedAsOftenAsSomeoneLooks_AndASubscriptionIsNotALook()
    {
        Assert.True(_alloc.Subscribe("window", _ => Task.CompletedTask, steps: true));
        Assert.Equal(FleetAttention.Nobody, _alloc.Attention);
        Assert.Equal(TimeSpan.FromMinutes(2), _poller.WaitNow!());
        Assert.IsType<FleetSnapshotWire>(_alloc.SnapshotSince(null, null, watching: false, looking: false));   // a window nobody touches
        Assert.Equal(FleetAttention.Nobody, _alloc.Attention);

        _alloc.SnapshotSince(null, null, watching: false);
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow());
        _alloc.SnapshotSince(null, null);   // an older page says nothing: it may have the fleet open
        Assert.Equal(TimeSpan.FromSeconds(15), _poller.WaitNow());

        _time.Advance(TimeSpan.FromSeconds(90));
        _alloc.SnapshotSince(null, null, watching: false);
        _time.Advance(TimeSpan.FromSeconds(31));   // the fleet was closed two minutes ago; the window is still visible
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow());
        _time.Advance(FleetAllocations.InterestWindow);
        Assert.Equal(TimeSpan.FromMinutes(2), _poller.WaitNow());
        Assert.Null(_alloc.Poller(_alloc.LocalMachine)!.WaitNow);
    }

    [Fact]
    public async Task OverAHeldConnection_AMachineIsAskedMoreOften()
    {
        _window = Answers;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow!());
        _alloc.SnapshotSince(null, null, watching: false);
        Assert.Equal(TimeSpan.FromSeconds(15), _poller.WaitNow());
        _window = _ => null;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow());
    }

    [Fact]
    public async Task WhoeverOpensTheFleet_IsNotLeftWithTheWaitOfAWindowThatOnlyShowedItsLines()
    {
        var polls = new SemaphoreSlim(0);
        _poller.Polled = _ => polls.Release();
        _alloc.SnapshotSince(null, null, watching: false);
        _poller.Wake();   // the look above kept a wake: take both with the first polls
        _poller.Start();
        Assert.True(await polls.WaitAsync(Bound));
        Assert.True(await polls.WaitAsync(Bound));
        _alloc.SnapshotSince(null, null, watching: false);   // looking on is no reason to ask now
        Assert.False(await polls.WaitAsync(TimeSpan.FromMilliseconds(200)));

        _alloc.SnapshotSince(null, null, watching: true);
        Assert.True(await polls.WaitAsync(Bound), "the next poll was a minute away");
    }

    [Fact]
    public async Task AReportIsKeptForThreeOfTheWaitsTheMachineIsAskedBy()
    {
        // Nobody looks: one poll in two minutes, so one that fails is no reason to call the machine gone.
        _poller.Start();
        await WaitFor(() => _poller.Last.State == "ok");
        await WaitFor(() => _poller.WaitChosen == FleetMachinePoller.IdleInterval);
        _sshAnswers = false;
        _time.Advance(FleetMachinePoller.IdleInterval);
        Assert.Equal("stale", (await _poller.PollOnceAsync(CancellationToken.None)).State);
    }

    /// <summary>
    /// The machine goes down just after a poll: how long until the fleet says it does not answer, at the pace the loop itself
    /// chooses. The back-off made this 17 minutes, in which a machine that was gone still listed its runs as "stale".
    /// </summary>
    [Theory]
    [InlineData("watching", 90)]
    [InlineData("passing", 180)]
    [InlineData("nobody", 180)]           // and nothing runs there: the longest wait there is
    public async Task AMachineThatGoesDown_IsSaidToBeUnreachable_WithinMinutes(string who, int seconds)
    {
        void Look() { if (who != "nobody") _alloc.SnapshotSince(null, null, who == "watching"); }
        Look();
        var wait = _poller.WaitAfter((await _poller.PollOnceAsync(CancellationToken.None)).State == "ok");
        _sshAnswers = false;
        var down = _time.GetUtcNow();
        var state = "ok";
        for (var i = 0; i < 20 && state != "unreachable"; i++)
        {
            _time.Advance(wait);
            Look();
            state = (await _poller.PollOnceAsync(CancellationToken.None)).State;
            wait = _poller.WaitAfter(state == "ok");
        }
        Assert.Equal("unreachable", state);
        Assert.InRange(_time.GetUtcNow() - down, TimeSpan.Zero, TimeSpan.FromSeconds(seconds));
    }

    /// <summary>A booking wakes the poll seconds after the machine went: the two failures that follow are close together, and count all the same.</summary>
    [Fact]
    public async Task AWakeJustAfterItWent_DoesNotPutOffSayingSo()
    {
        _alloc.SnapshotSince(null, null);
        _poller.WaitAfter((await _poller.PollOnceAsync(CancellationToken.None)).State == "ok");
        _sshAnswers = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("stale", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        _time.Advance(_poller.WaitAfter(false));
        Assert.Equal("unreachable", (await _poller.PollOnceAsync(CancellationToken.None)).State);
    }

    /// <summary>Bookings wake the poll again and again as the machine goes: each failure lengthens the back-off, and none may put off the answer.</summary>
    [Fact]
    public async Task ABurstOfWakes_DoesNotPutOffSayingSo()
    {
        _alloc.SnapshotSince(null, null, watching: false);
        _poller.WaitAfter((await _poller.PollOnceAsync(CancellationToken.None)).State == "ok");
        _sshAnswers = false;
        var wait = TimeSpan.Zero;
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal("stale", (await _poller.PollOnceAsync(CancellationToken.None)).State);
            wait = _poller.WaitAfter(false);
        }
        Assert.Equal(FleetMachinePoller.FailingWait(1), wait);
        _time.Advance(wait);
        Assert.Equal("unreachable", (await _poller.PollOnceAsync(CancellationToken.None)).State);
    }

    /// <summary>A window that answers every read with something that is no answer holds no connection worth asking often over.</summary>
    [Fact]
    public async Task AnAnswerThatIsNotOne_IsNoConnection()
    {
        _window = _ => new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { ok = true }), null);
        await _poller.PollOnceAsync(CancellationToken.None);
        _alloc.SnapshotSince(null, null, watching: false);
        Assert.Equal(FleetAllocations.PassingInterval, _poller.WaitNow!());
    }

    [Fact]
    public async Task WhileTheFleetIsOpen_AMachineThatStaysDown_IsAskedEveryMinute_SoItsReturnIsSeen()
    {
        _sshAnswers = false;
        for (var i = 0; i < 10; i++)
        {
            _alloc.SnapshotSince(null, null);
            await _poller.PollOnceAsync(CancellationToken.None);
            _time.Advance(_poller.WaitAfter(false));
        }
        _alloc.SnapshotSince(null, null);
        Assert.Equal(TimeSpan.FromMinutes(1), _poller.WaitAfter(false));
        _time.Advance(FleetAllocations.InterestWindow);
        Assert.Equal(FleetMachinePoller.FailingMaxWait, _poller.WaitAfter(false));   // nobody looks: the long back-off
    }

    /// <summary>
    /// What the wire says of a machine that is down, poll after poll: since when, and when it last answered. The time of the last
    /// poll moved with every failed one, so an outage of an hour read "unreachable, 5s ago" all through it.
    /// </summary>
    [Fact]
    public async Task AMachineThatIsDown_SaysSinceWhen_AndWhenItLastAnswered_UntilItAnswersAgain()
    {
        string Said(string field) => JsonSerializer.SerializeToElement(((FleetSnapshotWire)_alloc.SnapshotSince(null, null)).Machines.Single(m => m.Name == "buildhost3"),
            JsonRpcProtocol.SerializerOptions).TryGetProperty(field, out var v) ? DateTimeOffset.FromUnixTimeMilliseconds(v.GetInt64()).ToString("HH:mm:ss") : "";

        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(("", ""), (Said("downSince"), Said("answeredAt")));
        _sshAnswers = false;
        for (var i = 1; i <= 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await _poller.PollOnceAsync(CancellationToken.None);
            Assert.Equal(("00:01:00", "00:00:00"), (Said("downSince"), Said("answeredAt")));
        }
        Assert.Equal("unreachable", _poller.Last.State);
        // Nothing else about it changes, so an outage is not a new revision a poll.
        var rev = ((FleetSnapshotWire)_alloc.SnapshotSince(null, null)).Rev;
        _time.Advance(TimeSpan.FromSeconds(20));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(rev, ((FleetSnapshotWire)_alloc.SnapshotSince(null, null)).Rev);

        _sshAnswers = true;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(("", ""), (Said("downSince"), Said("answeredAt")));
    }

    [Fact]
    public async Task AMachineThatNeverAnswered_SaysSinceWhenItWasAsked_AndNoLastAnswer()
    {
        _sshAnswers = false;
        await _poller.PollOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _poller.PollOnceAsync(CancellationToken.None);
        var m = JsonSerializer.SerializeToElement(((FleetSnapshotWire)_alloc.SnapshotSince(null, null)).Machines.Single(x => x.Name == "buildhost3"), JsonRpcProtocol.SerializerOptions);
        Assert.True(m.TryGetProperty("downSince", out var since));
        Assert.Equal(Epoch.ToUnixTimeMilliseconds(), since.GetInt64());
        Assert.False(m.TryGetProperty("answeredAt", out _));
    }

    // ---- a machine that is off because its host is in its other mode -----------------------------------------

    private const string TwoModes = """
        machine "box" { ssh "box"; role "dev"; host "box"; os "linux"; surface "wsl" }
        machine "box-win" { ssh "box-win"; role "e2e"; host "box"; os "windows"; surface "native" }
        machine "box-linux" { ssh "box-linux"; role "runner"; host "box"; os "linux"; surface "wsl"; wakes-in "linux" }
        """;

    /// <summary>
    /// A runner that exists only in its host's Linux mode does not answer in the other, and was "unreachable" in red for weeks: a
    /// mark that is always on is one nobody looks at when a machine really goes down.
    /// </summary>
    [Theory]
    [InlineData(0, "windows\n", "asleep")]
    [InlineData(1, "", "asleep", "cat: .config/fleet/host-mode: No such file or directory")]   // never switched, and that is windows
    [InlineData(0, "linux\n", "unreachable")]   // it should be up, and is not
    [InlineData(255, "", "unreachable")]  // nobody could say
    [InlineData(127, "", "unreachable", "sh: cat: not found")]
    [InlineData(1, "", "unreachable", "cat: .config/fleet/host-mode: Permission denied")]
    public async Task ARunnerWhoseHostIsInItsOtherMode_IsAsleep_NotUnreachable(int exit, string marker, string state, string stderr = "")
    {
        var path = _dir.File("modes.kdl");
        File.WriteAllText(path, TwoModes);
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: path, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => s.Reach == "local" ? new FleetAllocationRpcTests.FakeTransport(s.Name) : new SshTransport(s.Name),
            time: _time, startPolling: false, localName: "testbox", isMe: _ => false);
        var asked = new List<string>();
        alloc.RunProgram = (t, program, args, _, _) => { asked.Add($"{t.Machine}: {program} {string.Join(' ', args)}"); return Task.FromResult(new TmanResult(exit, marker, stderr, false, false)); };
        var poller = alloc.Poller("box-linux")!;
        var tman = 0;
        poller.Run = (_, _, _, _) => { tman++; return Task.FromResult(new TmanResult(255, "", "ssh: Could not resolve hostname box-linux", false, false)); };
        Assert.Equal(state, (await poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Equal("box: cat .config/fleet/host-mode", asked[0]);   // its always-on sibling knows
        var m = ((FleetSnapshotWire)alloc.SnapshotSince(null, null)).Machines.Single(x => x.Name == "box-linux");
        // Off by design, it has no work to miss: the stats would name it as missing every day.
        Assert.Equal(state != "asleep", alloc.Runs!.Collection().Any(c => c.Machine == "box-linux"));
        if (state != "asleep") { Assert.NotNull(m.DownSince); return; }
        Assert.Equal(("box is in windows mode; it runs in linux mode", null), (m.Error, m.DownSince));
        Assert.Equal(0, tman);   // a machine known to be off is not dialled
    }

    // ---- the daemon reads the polls too, with no window open --------------------------------------------

    private const string Run = """{"id":"r1","state":"running","command":"dotnet","queue":"default","admittedCores":2,"admittedMemMb":2048,""";
    private static readonly string Fits = """{"runs":[""" + Run + """ "currentCores":1,"currentMemMb":1024}],"holds":[]}""";
    private static readonly string EatsTheMachine = """{"runs":[""" + Run + """ "currentCores":1,"currentMemMb":14000}],"holds":[]}""";
    private static readonly string EatsCores = """{"runs":[""" + Run + """ "currentCores":7.5,"currentMemMb":1024}],"holds":[]}""";

    [Fact]
    public async Task AMachineWithARun_IsNotLeftOnTheLongWait_AndAnIdleOneIs()
    {
        _runs = Fits;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(FleetAttention.Nobody, _alloc.Attention);
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow!());
        _runs = """{"runs":[{"id":"r1","state":"exited","command":"dotnet"}],"holds":[]}""";
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromMinutes(2), _poller.WaitNow());
    }

    // ---- ssh starts per poll: what a poll costs over ssh, pinned so it cannot grow quietly --------------------------

    [Fact]
    public async Task APollStartsTwoSsh_AndFourWhenTheCapabilitiesAreDue()
    {
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(4, _ssh);   // the queue, one `help hold` and one `help run` for every capability, the runs

        _ssh = 0;
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, _ssh);   // the queue and the runs

        _ssh = 0;
        _time.Advance(FleetMachinePoller.CapsEvery);
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(4, _ssh);
    }

    // ---- the processes of a machine's runs: read with the poll that lists them, all in one read --------------

    private static string RunsWithPids(params (string Id, int Pid, int Runner)[] runs) =>
        """{"runs":[""" + string.Join(',', runs.Select(r =>
            $$"""{"id":"{{r.Id}}","state":"running","command":"dotnet","queue":"default","pid":{{r.Pid}},"runnerPid":{{r.Runner}}}""")) + """],"holds":[]}""";

    [Fact]
    public async Task ThePollThatListsNewRuns_ReadsAllTheirProcessesInOneSsh_AndTracingThemStartsNone()
    {
        _runs = RunsWithPids(("r1", 101, 100), ("r2", 201, 200), ("r3", 301, 300));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(5, _ssh);   // the queue, `help hold`, `help run`, the runs, and ONE read of every run's processes
        Assert.Equal(["sh -s -- 100 101 200 201 300 301"], _shells);

        // Every run's origin (core's provenance) and the over-use check's ancestry ask the same source: no ssh of their own.
        var source = new FleetProvenanceSource(_alloc);
        var chains = await source.ReadChainAsync("buildhost3", [201, 200], CancellationToken.None);
        Assert.Equal(["p201", "p200"], chains!.Select(c => c[0].Get("BEAGLE_PROCESS_ID")));
        foreach (var (pid, runner) in new[] { (101, 100), (301, 300) })
            Assert.NotNull(await source.ReadChainAsync("buildhost3", [pid, runner], CancellationToken.None));
        Assert.Equal(5, _ssh);

        // The same runs again: nothing to read. One new run: only its processes are read.
        _ssh = 0;
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, _ssh);
        _ssh = 0;
        _runs = RunsWithPids(("r1", 101, 100), ("r2", 201, 200), ("r3", 301, 300), ("r4", 401, 400));
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(3, _ssh);
        Assert.Equal("sh -s -- 400 401", _shells[^1]);
    }

    [Fact]
    public async Task APidAnotherRunGotBetweenTwoPolls_IsReadAgain_NotAnsweredWithTheEndedRunsChain()
    {
        _runs = RunsWithPids(("r1", 101, 100), ("r2", 201, 200));
        await _poller.PollOnceAsync(CancellationToken.None);
        // r1 ended and r3 started with its pid, all between two polls; r2 is the same run.
        _runs = RunsWithPids(("r3", 101, 150), ("r2", 201, 200));
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("sh -s -- 101 150", _shells[^1]);

        _ssh = 0;
        Assert.NotNull(await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [101], CancellationToken.None));
        Assert.Equal(0, _ssh);   // the new run's chain is the one kept
    }

    [Fact]
    public async Task APoll_IsPublishedBeforeItsRunsProcessesAreRead()
    {
        var probe = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _poller.RunShell = (_, _, _, _) => { started.TrySetResult(); return probe.Task; };
        _runs = RunsWithPids(("r1", 101, 100));

        var poll = _poller.PollOnceAsync(CancellationToken.None);
        await started.Task.WaitAsync(Bound);
        // The slow ssh is under way, and the poll's report is already what the over-use check, a waiter and the panel read.
        Assert.Equal("ok", _poller.Last.State);
        Assert.Equal("r1", Assert.Single(_poller.Last.Runs!).Id);
        Assert.False(poll.IsCompleted);

        probe.SetResult(Probe([100, 101]));
        await poll.WaitAsync(Bound);
    }

    /// <summary>A slow read begun for a run that has since ended lands after the run that got its pid was read: it says nothing of that one.</summary>
    [Fact]
    public async Task ASlowReadOfAnEndedRun_DoesNotReplaceTheChainOfTheRunThatGotItsPid()
    {
        var slow = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quick = _poller.RunShell;
        _poller.RunShell = (_, _, _, _) => { started.TrySetResult(); return slow.Task; };
        _runs = RunsWithPids(("r1", 101, 100));
        var first = _poller.PollOnceAsync(CancellationToken.None);
        await started.Task.WaitAsync(Bound);

        _poller.RunShell = quick;
        _runs = RunsWithPids(("r2", 101, 150));
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        slow.SetResult("B 101\nP 101 1 bash\nE BEAGLE_PROCESS_ID=ended\nB 100\nP 100 1 bash\n");
        await first.WaitAsync(Bound);

        var chains = await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [101], CancellationToken.None);
        Assert.Equal("p101", chains!.Single()[0].Get("BEAGLE_PROCESS_ID"));
    }

    [Fact]
    public async Task ARunNoLongerListed_IsForgotten_SoItsPidIsReadAgainIfAskedFor()
    {
        _runs = RunsWithPids(("r1", 101, 100));
        await _poller.PollOnceAsync(CancellationToken.None);
        _runs = """{"runs":[],"holds":[]}""";
        _time.Advance(TimeSpan.FromSeconds(15));
        await _poller.PollOnceAsync(CancellationToken.None);
        _ssh = 0;
        // A pid that is no longer a run's may be another process now: it is read, never answered from memory.
        Assert.NotNull(await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [101], CancellationToken.None));
        Assert.Equal(1, _ssh);
        Assert.Equal("sh -s -- 101", _shells[^1]);
    }

    [Fact]
    public async Task OverAHeldConnection_TheRunsProcessesAreReadThere_AndNoSshStarts()
    {
        IReadOnlyList<int>? asked = null;
        _windowProc = pids =>
        {
            asked = pids;
            return new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { pids, output = Probe(pids) }), null);
        };
        _runs = RunsWithPids(("r1", 101, 100), ("r2", 201, 200));
        _window = what => what == "runs"
            ? new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { exit = 0, stdout = _runs, stderr = "", timedOut = false }), null)
            : Answers(what);
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(0, _ssh);
        Assert.Equal([100, 101, 200, 201], asked);
        Assert.Equal("p101", (await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [101], CancellationToken.None))![0][0].Get("BEAGLE_PROCESS_ID"));
        Assert.Equal(0, _ssh);
    }

    [Theory]
    [InlineData("other pids")]    // an older window that dropped the pids, or an answer about something else
    [InlineData("no output")]
    [InlineData("refused")]       // a daemon there older than the question
    public async Task AProcAnswerThatIsNotOne_IsNotTaken_AndTheProcessesAreReadOverSsh(string answer)
    {
        _windowProc = pids => answer switch
        {
            "other pids" => new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { pids = new[] { 1 }, output = "" }), null),
            "no output" => new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { pids }), null),
            _ => new WindowRequests.Answer(false, null, "bad-request"),
        };
        _runs = RunsWithPids(("r1", 101, 100));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(5, _ssh);
        Assert.Equal(["sh -s -- 100 101"], _shells);
        Assert.Equal("p100", (await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [100], CancellationToken.None))![0][0].Get("BEAGLE_PROCESS_ID"));
        Assert.Equal(5, _ssh);
    }

    [Fact]
    public async Task AProcessReadThatFails_DoesNotFailThePoll_AndIsTriedWhenAskedFor()
    {
        _runs = RunsWithPids(("r1", 101, 100));
        var failing = true;
        var inner = _poller.RunShell;
        _poller.RunShell = (f, a, s, ct) => failing ? Task.FromResult<string?>(null) : inner(f, a, s, ct);
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        failing = false;
        Assert.Equal("p101", (await new FleetProvenanceSource(_alloc).ReadChainAsync("buildhost3", [101], CancellationToken.None))![0][0].Get("BEAGLE_PROCESS_ID"));
    }

    [Fact]
    public async Task AWindowsSurfacesProcesses_AreNeverRead()
    {
        var win = _alloc.Poller("buildhost3-win")!;
        Assert.False(win.ReadsChains);
        Assert.Null(await win.ChainsAsync([101], CancellationToken.None));
    }

    [Fact]
    public async Task AMachineThatDoesNotAnswer_StartsOneSshAPoll()
    {
        _sshAnswers = false;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, _ssh);   // the queue read failed: nothing more is asked
    }

    [Fact]
    public async Task AStandingHold_IsNotWork_SoTheMachineGoesOnTheLongWait()
    {
        _runs = """{"runs":[],"holds":[{"id":"h1","state":"running","hold":true,"queue":"default","admittedCores":1,"admittedMemMb":512}]}""";
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.False(_poller.Last.HasWork);
        Assert.Equal(FleetMachinePoller.IdleInterval, _poller.WaitNow!());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(5, 300)]
    [InlineData(40, 300)]
    public void AMachineWhoseReadsKeepFailing_BacksOff_ToFiveMinutes(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), FleetMachinePoller.FailingWait(failures));

    [Fact]
    public async Task AFailingMachine_IsNotAskedAtTheWatchingPace_AndAnsweringAgainEndsTheBackOff()
    {
        // Opening the fleet wakes every poller, so it is opened once the loop is waiting: a wake given before the loop starts
        // makes it poll twice in a row, and the wait it chose in between is gone before anything can see it.
        _sshAnswers = false;
        _poller.Start();
        await WaitFor(() => _poller.WaitChosen == FleetMachinePoller.FailingWait(1));   // nobody looks: asked again soon all the same, to know
        _alloc.SnapshotSince(null, null);   // the fleet opens: asked at once, and failing again it waits 60 s, not the watching 15 s
        await WaitFor(() => _poller.WaitChosen == FleetMachinePoller.FailingWait(2));

        // The machine answers again. The loop says its wait before it makes the timer, so the clock goes on in small steps (the
        // fleet still open) until the next poll has landed: a step taken before the timer existed is made up by a later one.
        _sshAnswers = true;
        var deadline = DateTime.UtcNow + Bound;
        while (_poller.WaitChosen != FleetAllocations.RemoteInterval)
        {
            Assert.True(DateTime.UtcNow < deadline, $"still waiting {_poller.WaitChosen} after the machine answered");
            Assert.True(_time.GetUtcNow() - Epoch < FleetMachinePoller.FailingWait(2) + TimeSpan.FromMinutes(1), "the answering poll never came");
            _alloc.SnapshotSince(null, null);
            _time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(20);
        }
    }

    [Fact]
    public void TheLongWait_IsShorterThanEveryGraceACheckGivesASilentMachine()
    {
        Assert.True(FleetMachinePoller.IdleInterval < FleetOveruse.SnapshotLag);
        Assert.True(FleetMachinePoller.IdleInterval < FleetOveruse.UnreachableGrace);
        Assert.True(FleetMachinePoller.IdleInterval < FleetPairs.StaleAfter);
    }

    [Fact]
    public async Task AHoldTakenHere_AsksTheMachineAtOnce_AndKeepsItOffTheLongWait()
    {
        var polls = new SemaphoreSlim(0);
        _poller.Polled = _ => polls.Release();
        _poller.Start();
        Assert.True(await polls.WaitAsync(Bound));
        await WaitFor(() => _poller.WaitChosen == FleetMachinePoller.IdleInterval);
        var (hold, error) = _alloc.Holds.Start(new ReserveSpec("buildhost3", null, "build", Cores: 2, Reason: "test"));
        Assert.Null(error);
        Assert.True(await polls.WaitAsync(Bound), "the next poll was two minutes away");
        await WaitFor(() => _poller.WaitChosen == FleetAllocations.PassingInterval);   // tman has not listed it yet
        _alloc.Holds.Release(hold!.Id, "test");
        Assert.True(await polls.WaitAsync(Bound));
        await WaitFor(() => _poller.WaitChosen == FleetMachinePoller.IdleInterval);
    }

    /// <summary>
    /// The real poller and the real over-use check, no window. A run started without this daemon just after a poll found the machine
    /// idle is the worst case: nothing knows of it until the long wait is over.
    /// </summary>
    [Fact]
    public async Task AMemorySpikeNobodyLooksAt_IsAnIncidentWithinTheLongWait()
    {
        using var rig = await OveruseRig.StartAsync(this);
        _runs = EatsTheMachine;
        var found = await rig.UntilAsync("started", TimeSpan.FromMinutes(10));
        Assert.Equal(FleetAttention.Nobody, _alloc.Attention);
        Assert.InRange(found, TimeSpan.Zero, FleetMachinePoller.IdleInterval + OveruseRig.Step);
    }

    [Fact]
    public async Task ARunThatGoesOverItsCoresWhileNobodyLooks_IsAnIncidentAfterTheSustainedMinute()
    {
        _runs = Fits;
        using var rig = await OveruseRig.StartAsync(this);
        Assert.Equal(FleetAllocations.PassingInterval, _poller.WaitChosen);
        _runs = EatsCores;
        var found = await rig.UntilAsync("started", TimeSpan.FromMinutes(10));
        Assert.Equal(FleetAttention.Nobody, _alloc.Attention);
        // Seen within the minute, then over for SustainFor, read every 15 seconds.
        Assert.InRange(found, OveruseRule.SustainFor, FleetAllocations.PassingInterval + OveruseRule.SustainFor + FleetOveruse.SuspectPollEvery + OveruseRig.Step);
    }

    /// <summary>Steps the clock as the daemon's 5-second check does, letting the poller finish each poll it owes before the check reads it.</summary>
    private sealed class OveruseRig : IDisposable, IFleetOveruseHost
    {
        public static readonly TimeSpan Step = TimeSpan.FromSeconds(5);
        private readonly FleetHostReadTests _t;
        private readonly FleetOveruse _check;
        private readonly HashSet<string> _states = [];
        private int _wakes;

        private OveruseRig(FleetHostReadTests t) => (_t, _check) = (t, new FleetOveruse(this, t._time, startTimer: false));

        public static async Task<OveruseRig> StartAsync(FleetHostReadTests t)
        {
            t._time.Count = true;
            t._poller.Start();
            await WaitFor(() => t._time.Naps == 1);
            return new OveruseRig(t);
        }

        /// <summary>How long after now the check first announces <paramref name="state"/>.</summary>
        public async Task<TimeSpan> UntilAsync(string state, TimeSpan atMost)
        {
            var from = _t._time.GetUtcNow();
            while (_t._time.GetUtcNow() - from < atMost)
            {
                _t._time.Advance(Step);
                await WaitFor(() => _t._time.NapEnds > _t._time.GetUtcNow());
                var (naps, wakes) = (_t._time.Naps, _wakes);
                await _check.TickAsync(CancellationToken.None);
                if (_states.Contains(state)) return _t._time.GetUtcNow() - from;
                if (_wakes > wakes) await WaitFor(() => _t._time.Naps > naps);
            }
            throw new Xunit.Sdk.XunitException($"no '{state}' in {atMost}");
        }

        public FleetSnapshotWire Snapshot() => _t._alloc.Build(0).Snapshot;
        public void Wake(string machine) { if (machine == _t._poller.Machine) { _wakes++; _t._poller.Wake(); } }
        public void Emit(string type, string? processId, object data) => _states.Add((string)data.GetType().GetProperty("state")!.GetValue(data)!);
        public string Owner => "test-owner";
        public string? ActivityOf(string processId) => null;
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct) => Task.FromResult(false);
        public bool Ask(OveruseQuestion question) => true;
        public void Withdraw(string ownerProcessId, string questionId) { }
        public Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct) => Task.FromResult(false);
        public Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct) => Task.FromResult<OveruseTrace?>(null);
        public Task<bool?> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct) => Task.FromResult<bool?>(false);
        public Task<string?> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> ReleaseBookingAsync(string machine, string holdId, CancellationToken ct) => Task.FromResult(false);
        public Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct) => Task.FromResult<(string, IReadOnlyList<string>)?>(null);
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>?> AncestorsAsync(string machine, IReadOnlyList<int> pids, CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>?>(null);
        public void Dispose() => _check.Dispose();
    }

    /// <summary>A test clock that knows when the poller has gone back to sleep: once the rig has started, its naps are the only timers made here (one wait can be two of them).</summary>
    private sealed class NapClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly object _naps = new();
        private (int Count, DateTimeOffset Ends) _last;
        public volatile bool Count;
        public int Naps { get { lock (_naps) return _last.Count; } }
        public DateTimeOffset NapEnds { get { lock (_naps) return _last.Ends; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (Count)
                lock (_naps) _last = (_last.Count + 1, GetUtcNow() + dueTime);
            return timer;
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("condition not met");
            await Task.Delay(10);
        }
    }
}
