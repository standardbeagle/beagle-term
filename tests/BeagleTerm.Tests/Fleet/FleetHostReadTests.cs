using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Where another machine's report comes from, and how often it is asked (tests/Statewalk/models/fleet-host-read.kdl and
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
    }

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("bt-fleet-host-read-");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-20T00:00:00Z"));
    private readonly FleetAllocations _alloc;
    private readonly FleetMachinePoller _poller;
    private readonly List<string> _asked = [];
    private int _ssh;
    private bool _sshAnswers = true;
    private Func<string, WindowRequests.Answer?> _window = _ => null;

    public FleetHostReadTests()
    {
        var inventory = Path.Combine(_dir.FullName, "machines.kdl");
        File.WriteAllText(inventory, "machine \"buildhost3\" { ssh \"me@buildhost3\"; role \"runner\"; host-cores 16 }\nmachine \"buildhost3-win\" { ssh \"me@buildhost3-win\"; os \"windows\"; role \"e2e\" }\n");
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: inventory, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => s.Reach == "local" ? new FleetAllocationRpcTests.FakeTransport(s.Name) : new SshTransport(s.Name),
            time: _time, startPolling: false, localName: "testbox", isMe: _ => false);
        _alloc.AskWindow = (uri, what, _) =>
        {
            lock (_asked) _asked.Add(uri + " " + what);
            return Task.FromResult(_window(what));
        };
        _poller = _alloc.Poller("buildhost3")!;
        _poller.Run = (_, args, _, _) =>
        {
            Interlocked.Increment(ref _ssh);
            return Task.FromResult(!_sshAnswers ? new TmanResult(255, "", "ssh: connect to host buildhost3: No route to host", false, false) : Tman(args));
        };
    }

    public void Dispose()
    {
        _alloc.Dispose();
        try { _dir.Delete(recursive: true); } catch (IOException) { }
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
        Assert.Equal(["workspace://me@buildhost3 queue", "workspace://me@buildhost3 hold-help", "workspace://me@buildhost3 runs"], _asked);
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
        Assert.Equal(3, _ssh);   // the queue, one `help hold` for every capability, the runs
        var asked = _asked.Count;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.True(_asked.Count > asked, "a window connected since is found by the next poll");
    }

    [Fact]
    public async Task AnAnswerThatIsNotOne_IsNotTaken()
    {
        _window = _ => new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { ok = true }), null);
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Equal(3, _ssh);
    }

    [Fact]
    public async Task AConnectionThatDoesNotAnswer_CostsOneWait_AndIsTriedAgainLater()
    {
        _window = _ => new WindowRequests.Answer(false, null, "timeout");
        Assert.Equal("ok", (await _poller.PollOnceAsync(CancellationToken.None)).State);
        Assert.Single(_asked);
        Assert.Equal(3, _ssh);

        _time.Advance(FleetHostReader.QuietFor - TimeSpan.FromSeconds(1));
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Single(_asked);

        _window = Answers;
        _time.Advance(TimeSpan.FromSeconds(2));
        var before = _ssh;
        await _poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(before, _ssh);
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
        Assert.Equal(TimeSpan.FromMinutes(5), _poller.WaitNow!());

        _alloc.SnapshotSince(null, null, watching: false);
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow());
        _alloc.SnapshotSince(null, null);   // an older page says nothing: it may have the fleet open
        Assert.Equal(TimeSpan.FromSeconds(15), _poller.WaitNow());

        _time.Advance(TimeSpan.FromSeconds(90));
        _alloc.SnapshotSince(null, null, watching: false);
        _time.Advance(TimeSpan.FromSeconds(31));   // the fleet was closed two minutes ago; the window is still visible
        Assert.Equal(TimeSpan.FromSeconds(60), _poller.WaitNow());
        _time.Advance(FleetAllocations.InterestWindow);
        Assert.Equal(TimeSpan.FromMinutes(5), _poller.WaitNow());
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
        // Nobody looks: one poll in five minutes, so one that fails is no reason to call the machine gone.
        _poller.Start();
        await WaitFor(() => _poller.Last.State == "ok");
        await WaitFor(() => _poller.WaitChosen == TimeSpan.FromMinutes(5));
        _sshAnswers = false;
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("stale", (await _poller.PollOnceAsync(CancellationToken.None)).State);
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
