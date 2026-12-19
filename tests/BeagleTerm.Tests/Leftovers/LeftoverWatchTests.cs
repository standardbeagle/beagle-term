using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Leftovers;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>
/// The lifecycle around the rule (<see cref="LeftoverWatch"/>), on a fake host: the grace, the modes, a terminal's end
/// waiving the grace, SIGTERM then SIGKILL, never a reused pid, Keep, and reading each process's facts once.
/// </summary>
public class LeftoverWatchTests
{
    private sealed class FakeHost : ILeftoverHost
    {
        public readonly Dictionary<int, ProcFacts> Table = [];
        public readonly List<(int Pid, int Signal)> Signals = [];
        public readonly HashSet<int> IgnoresTerm = [];
        public int Reads;

        public uint Uid => 1000;
        public string? OwnCgroup => null;

        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot() =>
            Table.Values.Select(p => new AgentProcessDetector.ProcInfo(p.Pid, p.ParentPid, p.Name, p.Args)).ToList();

        public ProcFacts? Read(AgentProcessDetector.ProcInfo info)
        {
            Reads++;
            return Table.TryGetValue(info.Pid, out var f) ? f : null;
        }

        public long RssBytes(int pid) => 4096;

        public SignalOutcome Signal(int pid, ulong startTicks, int signal)
        {
            if (!Table.TryGetValue(pid, out var f)) return SignalOutcome.Gone;
            if (f.StartTicks != startTicks) return SignalOutcome.NotSame;
            Signals.Add((pid, signal));
            if (signal == 9 || !IgnoresTerm.Contains(pid)) Table.Remove(pid);
            return SignalOutcome.Sent;
        }

        public bool IsAlive(int pid, ulong startTicks) => Table.TryGetValue(pid, out var f) && f.StartTicks == startTicks;

        public void Add(ProcFacts p) => Table[p.Pid] = p;
    }

    private static ProcFacts Tail(int pid, string terminal, int agentPid, ulong start = 60) =>
        new(pid, 1, 1000, start, "tail", ["-F", "x.log"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default", ["CLAUDE_PID"] = agentPid.ToString(),
        });

    private static ProcFacts Server(int pid, string terminal, int agentPid) =>
        new(pid, 1, 1000, 60, "node", ["server.js"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = terminal, ["BEAGLETERM_INSTANCE"] = "default", ["CLAUDE_PID"] = agentPid.ToString(),
        });

    private static (LeftoverWatch Watch, FakeHost Host, FakeTimeProvider Time) Make(string? env = null, HashSet<string>? live = null)
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var watch = new LeftoverWatch(host, () => live ?? [], () => new HashSet<int>(), instance: "default", time: time, envMode: env);
        return (watch, host, time);
    }

    [Fact]
    public async Task ClearLeftover_IsEndedOnlyAfterTheGrace()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Tail(70, "t1", agentPid: 50));

        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        time.Advance(LeftoverWatch.Grace - TimeSpan.FromSeconds(1));
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(1));
        var reaped = await watch.SweepAsync(CancellationToken.None);

        var r = Assert.Single(reaped);
        Assert.Equal(70, r.Pid);
        Assert.Equal("SIGTERM", r.Signal);
        Assert.Equal("t1", r.Terminal);
        Assert.Equal([(70, 15)], host.Signals);
    }

    [Fact]
    public async Task UncertainLeftover_IsNeverEndedBySweep_ButIsListed()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 10);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(host.Signals);
        Assert.Equal("uncertain", Assert.Single(watch.List()).Kind);
    }

    [Fact]
    public async Task LiveWork_IsNeverEnded()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(new ProcFacts(50, 10, 1000, 40, "claude", [], null, new Dictionary<string, string>()));
        host.Add(Tail(70, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace * 10);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Empty(host.Signals);
        Assert.Empty(watch.List());
    }

    [Fact]
    public async Task ReportMode_EndsNothing_OffMode_Too()
    {
        foreach (var env in new[] { "report", "off" })
        {
            var (watch, host, time) = Make(env: env, live: ["t1"]);
            host.Add(Tail(70, "t1", agentPid: 50));
            await watch.SweepAsync(CancellationToken.None);
            time.Advance(LeftoverWatch.Grace * 2);
            await watch.SweepAsync(CancellationToken.None);
            Assert.Empty(host.Signals);
            Assert.True(watch.PinnedByEnvironment);
            Assert.False(await watch.SetModeAsync(LeftoverMode.Auto));
        }
    }

    [Fact]
    public async Task ATerminalThatJustEnded_HasItsLeftoversEndedWithoutTheGrace()
    {
        var (watch, host, _) = Make();
        host.Add(new ProcFacts(70, 1, 1000, 60, "tail", ["-f", "log"], null, new Dictionary<string, string>
        {
            ["BEAGLE_PROCESS_ID"] = "t1", ["BEAGLETERM_INSTANCE"] = "default",
        }));
        watch.OnTerminalEnded("t1");
        var r = Assert.Single(await watch.SweepAsync(CancellationToken.None));
        Assert.Equal(70, r.Pid);
        Assert.Contains("terminal has ended", r.Reason);
    }

    [Fact]
    public async Task AFollowerThatIgnoresSigterm_GetsSigkill()
    {
        var (watch, host, time) = Make(live: ["t1"]);
        host.Add(Tail(70, "t1", agentPid: 50));
        host.IgnoresTerm.Add(70);
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        var sweep = watch.SweepAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !sweep.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
            await Task.Delay(1);
        }
        var r = Assert.Single(await sweep.WaitAsync(TestTimeouts.Hang));
        Assert.Equal("SIGKILL", r.Signal);
        Assert.Equal([(70, 15), (70, 9)], host.Signals);
    }

    [Fact]
    public async Task AReusedPid_IsNeverSignalled()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        host.Add(Tail(70, "t1", agentPid: 50, start: 60));
        // Between the judgement and the signal, pid 70 became another process: the host's start-time check refuses.
        var watch = new LeftoverWatch(new ReusingHost(host), () => new HashSet<string> { "t1" }, () => new HashSet<int>(),
            instance: "default", time: time);
        await watch.SweepAsync(CancellationToken.None);
        time.Advance(LeftoverWatch.Grace);
        Assert.Empty(await watch.SweepAsync(CancellationToken.None));
        Assert.Empty(host.Signals);
    }

    /// <summary>Judges from the table, then answers every signal as though the pid had been reused.</summary>
    private sealed class ReusingHost(FakeHost inner) : ILeftoverHost
    {
        public uint Uid => inner.Uid;
        public string? OwnCgroup => null;
        public IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot() => inner.Snapshot();
        public ProcFacts? Read(AgentProcessDetector.ProcInfo info) => inner.Read(info);
        public long RssBytes(int pid) => 0;
        public SignalOutcome Signal(int pid, ulong startTicks, int signal) => SignalOutcome.NotSame;
        public bool IsAlive(int pid, ulong startTicks) => false;
    }

    [Fact]
    public async Task Keep_StopsReportingTheCurrentUncertainOnes()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Single(watch.List());
        watch.KeepCurrent();
        Assert.Empty(watch.List());
    }

    [Fact]
    public async Task ExplicitReap_OfANamedUncertainPid_EndsIt_AndSkipsWhatIsNotALeftover()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        host.Add(Server(90, "t1", agentPid: 50));
        var (reaped, skipped) = await watch.ReapNowAsync([90, 4242], CancellationToken.None);
        Assert.Equal(90, Assert.Single(reaped).Pid);
        Assert.Equal([4242], skipped);
    }

    [Fact]
    public async Task FactsAreReadOncePerProcess()
    {
        var (watch, host, _) = Make(live: ["t1"]);
        for (var pid = 100; pid < 150; pid++) host.Add(Tail(pid, "t1", agentPid: 5000));
        host.Add(new ProcFacts(5000, 1, 1000, 1, "claude", [], null, new Dictionary<string, string>()));
        await watch.SweepAsync(CancellationToken.None);
        var first = host.Reads;
        await watch.SweepAsync(CancellationToken.None);
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(51, first);
        Assert.Equal(first, host.Reads);
        host.Add(Tail(200, "t1", agentPid: 5000));
        await watch.SweepAsync(CancellationToken.None);
        Assert.Equal(first + 1, host.Reads);
    }

    [Fact]
    public async Task TheModeIsSavedAndReadBack()
    {
        var dir = Directory.CreateTempSubdirectory("leftover-mode-");
        try
        {
            var path = Path.Combine(dir.FullName, "leftovers.json");
            var host = new FakeHost();
            var first = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", settingsPath: path);
            Assert.Equal(LeftoverMode.Auto, first.Mode);
            Assert.True(await first.SetModeAsync(LeftoverMode.Report));
            var second = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: "default", settingsPath: path);
            Assert.Equal(LeftoverMode.Report, second.Mode);
        }
        finally { dir.Delete(recursive: true); }
    }
}
