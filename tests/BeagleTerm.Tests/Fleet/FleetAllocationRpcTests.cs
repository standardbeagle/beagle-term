using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Fleet allocation with a fake tman: the agent-slot gate waits, admits and cancels; and the
/// <c>fleet.reserve</c> / <c>unreserve</c> / <c>cancel</c> identity and force rules.
/// </summary>
public sealed class FleetAllocationRpcTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly HashSet<string> _live = [];
    private readonly List<string> _issued = [];

    public void Dispose()
    {
        foreach (var pid in _issued) ProcessTokens.Revoke(pid);
    }

    private const string Queue = """
        {"schema":2,"host":{"cores":8,"memMb":16384},
         "queues":[{"name":"agents","budget":{"cores":4,"memMb":4096,"slots":2},"booked":{"cores":0,"memMb":0,"slots":0},"free":{"cores":4,"memMb":4096,"slots":2}},
                   {"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}
        """;

    internal sealed class FakeTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    internal sealed class FakeHold : IHoldProcess
    {
        public required Action<string> Say { get; init; }
        public required IReadOnlyList<string> Args { get; init; }
        public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopped { get; private set; }
        public Task<int> Exited => Exit.Task;
        public void Stop() { Stopped = true; Exit.TrySetResult(143); }
        public void Dispose() { }
    }

    internal sealed class FakeLauncher : IHoldLauncher
    {
        public List<FakeHold> Started { get; } = [];
        public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine)
        {
            var h = new FakeHold { Say = onLine, Args = args };
            lock (Started) Started.Add(h);
            return h;
        }
        public FakeHold Last() { lock (Started) return Started[^1]; }
    }

    internal static async Task<FleetAllocations> NewAllocations(FakeLauncher launcher, string queueJson = Queue, int queueExit = 0, bool aggregates = true,
        string help = "", TimeProvider? time = null)
    {
        var alloc = new FleetAllocations(aggregates: aggregates, inventoryPath: null, launcher,
            transportOf: s => new FakeTransport(s.Name), time: time, startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(queueExit, queueJson, queueExit == 127 ? "sh: tman: not found" : "", false, false),
            "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
            "help" => new TmanResult(0, help, "", false, false),
            _ => new TmanResult(0, "", "", false, false),
        });
        await poller.PollOnceAsync(CancellationToken.None);
        return alloc;
    }

    private static async Task<FleetHold> Until(Func<FleetHold?> find)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            if (find() is { } h) return h;
            await Task.Delay(10);
        }
        throw new Xunit.Sdk.XunitException("no hold appeared");
    }

    // ---- the gate -----------------------------------------------------------------------------------

    [Fact]
    public async Task AnAgentTerminal_WaitsForItsSlot_AndStartsWhenTmanAdmitsIt()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var gate = alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None);
        await Until(() => alloc.Holds.List().FirstOrDefault());
        Assert.False(gate.IsCompleted);
        var args = launcher.Last().Args;
        Assert.Equal(new[] { "hold", "--queue", "agents", "--slots", "1" }, args.Take(5));
        Assert.Contains("kind=agent", args);
        Assert.Contains("parent=p-parent", args);

        launcher.Last().Say("tman: holding 1 slot in agents");
        var outcome = await gate.WaitAsync(Bound);
        Assert.True(outcome.Start);
        Assert.Equal("held", outcome.Hold!.State);

        alloc.Holds.Bind(outcome.Hold, "p-agent");
        alloc.OnProcessGone("p-agent");
        Assert.True(launcher.Last().Stopped);
        Assert.Empty(alloc.Holds.List());
    }

    [Fact]
    public async Task CancellingAWaitingSlot_StartsNothing()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var gate = alloc.AdmitAgentAsync("codex", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => alloc.Holds.List().FirstOrDefault());
        alloc.Holds.Release(hold.Id, "cancelled-by-user");
        var outcome = await gate.WaitAsync(Bound);
        Assert.False(outcome.Start);
        Assert.Equal("cancelled", outcome.Refusal);
    }

    [Fact]
    public async Task TheRequesterGoing_GivesThePlaceBack()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        using var cts = new CancellationTokenSource();
        var gate = alloc.AdmitAgentAsync("claude", null, null, null, null, cts.Token);
        await Until(() => alloc.Holds.List().FirstOrDefault());
        cts.Cancel();
        var outcome = await gate.WaitAsync(Bound);
        Assert.False(outcome.Start);
        Assert.Empty(alloc.Holds.List());
    }

    [Fact]
    public async Task AUserStartedAgent_StartsAtOnce_WithItsSlotBookedAndNamingWhereItCameFrom()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var outcome = await alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None,
            waits: false, origin: "hub/0123456789abcdef").WaitAsync(Bound);

        // Started without tman's admission: the hold is booked and still in line, and stays bound to the terminal.
        Assert.True(outcome.Start);
        Assert.Equal(FleetAllocations.UserStartsAtOnce, outcome.Note);
        Assert.Equal("waiting", outcome.Hold!.State);
        var args = launcher.Last().Args;
        Assert.Equal(new[] { "hold", "--queue", "agents", "--slots", "1" }, args.Take(5));
        Assert.Contains("origin=hub/0123456789abcdef", args);

        // tman admits it when a slot frees; the gate is long gone and nothing waits on it.
        launcher.Last().Say("tman: holding 1 slot in agents");
        await Until(() => alloc.Holds.List().FirstOrDefault(h => h.State == "held"));
    }

    [Fact]
    public async Task AnAgentLaunchedTerminal_StillWaitsForItsSlot()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var gate = alloc.AdmitAgentAsync("claude", null, "p-parent", null, null, CancellationToken.None, waits: true);
        await Until(() => alloc.Holds.List().FirstOrDefault());
        await Task.Delay(100);
        Assert.False(gate.IsCompleted);
        launcher.Last().Say("tman: holding 1 slot in agents");
        Assert.True((await gate.WaitAsync(Bound)).Start);
    }

    [Fact]
    public async Task NoTman_TheAgentStartsAtOnce_AndSaysSo()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher, queueExit: 127);
        var outcome = await alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None).WaitAsync(Bound);
        Assert.True(outcome.Start);
        Assert.Equal("no-tman", outcome.Note);
        Assert.Empty(launcher.Started);
    }

    [Fact]
    public async Task TmanRefusingTheHold_DoesNotStopTheAgent()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var gate = alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        await Until(() => alloc.Holds.List().FirstOrDefault());
        launcher.Last().Exit.TrySetResult(2); // tman: no such queue
        var outcome = await gate.WaitAsync(Bound);
        Assert.True(outcome.Start);
        Assert.Null(outcome.Hold);
    }

    [Fact]
    public async Task ALauncherStartedCommand_RunsUnderTmanRun_TmanItselfNever()
    {
        using var alloc = await NewAllocations(new FakeLauncher());
        var w = alloc.WrapForQueue("dotnet", ["test", "--filter", "X"], null, "ci", "tok1")!.Value;
        Assert.Equal("test", w.Kind);
        Assert.Equal(new[] { "run", "--label", "kind=test", "--label", "owner=beagleterm" }, w.Args.Take(5));
        Assert.Contains("btop=tok1", w.Args);
        Assert.Equal(new[] { "--", "dotnet", "test", "--filter", "X" }, w.Args.SkipWhile(a => a != "--"));
        Assert.Null(alloc.WrapForQueue("tman", ["gate"], null, null, null));
        Assert.Null(alloc.WrapForQueue("fleet-run", ["--", "tman gate"], null, null, null));
    }

    [Theory]
    // A shell that only starts bookings made elsewhere waits on them: booked here too, it held a core of the hub's
    // 2-core default queue while the fleet-run it started waited for a runner (2026-12-21).
    [InlineData("bash", new[] { "--noprofile", "--norc", "-c", "fleet-run --name g -- 'tman testf \"X\" && (cd tools/bctl && go test ./...)'; echo \"exit $?\" >> /tmp/g.log" }, true)]
    [InlineData("sh", new[] { "-c", "cd /w && rc=0; FOO=1 fleet-run --host b -- 'tman push-win t'; rc=$?; fleet-run done --name t; exit $rc" }, true)]
    [InlineData("/bin/bash", new[] { "-lc", "bt-e2e abc123 --where linux" }, true)]
    [InlineData("bash", new[] { "-c", "exec tman gate" }, true)]
    // env only sets names for the client (2026-12-25: wrapped, it was ended by the folder's max-time while it waited).
    [InlineData("/usr/bin/env", new[] { "BY=agent", "/home/u/bin/fleet-run", "--name", "t", "--", "tman gate" }, true)]
    [InlineData("env", new[] { "A=1", "bash", "-c", "env B=2 fleet-run -- 'tman gate'" }, true)]
    [InlineData("env", new[] { "A=1", "make" }, false)]
    [InlineData("env", new[] { "-S", "make all", "fleet-run" }, false)]
    [InlineData("env", new[] { "A=1" }, false)]
    [InlineData("bash", new[] { "-c", "env A=1 make; fleet-run -- 'tman gate'" }, false)]
    // Anything that does its own work here is still booked: a build beside the client, a command substitution (it runs
    // here before fleet-run sees it), a script file, an interactive shell, a script with no client at all.
    [InlineData("bash", new[] { "-c", "make && fleet-run -- 'tman gate'" }, false)]
    [InlineData("bash", new[] { "-c", "fleet-run -- \"$(go test ./...)\"" }, false)]
    [InlineData("bash", new[] { "-c", "fleet-run -- `make`" }, false)]
    [InlineData("bash", new[] { "-c", "cd /w; echo hi" }, false)]
    [InlineData("bash", new[] { "build.sh" }, false)]
    [InlineData("bash", new string[0], false)]
    [InlineData("python3", new[] { "-c", "fleet-run" }, false)]
    public async Task AShellThatOnlyStartsBookingsMadeElsewhere_IsNotBookedHere(string program, string[] args, bool bookedElsewhere)
    {
        using var alloc = await NewAllocations(new FakeLauncher());
        Assert.Equal(bookedElsewhere, FleetAllocations.BookedElsewhere(program, args));
        Assert.Equal(bookedElsewhere, alloc.WrapForQueue(program, args, null, null, "tok1") is null);
    }

    [Fact]
    public async Task ALaunchedServer_IsBookedAsAServiceAtAFloorOfNearlyNothing()
    {
        using var alloc = await NewAllocations(new FakeLauncher(),
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var w = alloc.WrapForQueue("python3", ["-m", "http.server", "8000"], null, null, "tok1", longLived: true)!.Value;
        var flags = w.Args.TakeWhile(a => a != "--").ToArray();
        Assert.Contains("--service", flags);
        Assert.Equal(FleetAllocations.ServerCores, flags[Array.IndexOf(flags, "--cores") + 1]);
        Assert.Equal(FleetAllocations.ServerMemMb, flags[Array.IndexOf(flags, "--mem") + 1]);
        Assert.Equal(new[] { "--", "python3", "-m", "http.server", "8000" }, w.Args.SkipWhile(a => a != "--"));

        // Anything else keeps the booking tman measures for it.
        var build = alloc.WrapForQueue("dotnet", ["build"], null, null, "tok2")!.Value;
        Assert.DoesNotContain("--service", build.Args);
        Assert.DoesNotContain("--cores", build.Args);
    }

    /// <summary>
    /// The fault this pins: a served folder (`bctl serve run`, serve_run: python3 -m http.server) held a 1-core, 1 GB finite
    /// booking for 35 hours and blocked a build. Whether a launch is long-lived is decided in ONE place
    /// (<see cref="LaunchBooking.IsLongLived"/>) from the spawn's facts, and that decision is what books it as a service.
    /// </summary>
    [Fact]
    public async Task AServeOperation_IsBookedAsAService_ByTheOneDecision()
    {
        using var alloc = await NewAllocations(new FakeLauncher(),
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var host = new BeagleTerm.SessionServer.Capabilities.Serve.ServeHost(false, _ => true, () => 8000);
        string[] serve = ["-m", "http.server", "33773", "--bind", "127.0.0.1"];
        Assert.True(LaunchBooking.IsLongLived(declared: false, cwd: null, "python3", serve, host));

        var w = alloc.WrapForQueue("python3", serve, null, null, "tok1",
            longLived: LaunchBooking.IsLongLived(declared: false, cwd: null, "python3", serve, host))!.Value;
        var flags = w.Args.TakeWhile(a => a != "--").ToArray();
        Assert.Equal(["run", "--label", "kind=other", "--label", "owner=beagleterm", "--label", "btop=tok1",
            "--service", "--cores", FleetAllocations.ServerCores, "--mem", FleetAllocations.ServerMemMb], flags);
    }

    [Theory]
    // Declared long-lived by its starter (op start --service, a serve entry, an add-on): a watcher the detector cannot know.
    [InlineData(true, "node", new[] { "watch.js" }, true)]
    [InlineData(true, "pnpm", new[] { "dev" }, true)]
    // Recognised without a declaration: the static servers on any port.
    [InlineData(false, "python3", new[] { "-m", "http.server", "8000" }, true)]
    [InlineData(false, "npx", new[] { "serve" }, true)]
    // Anything else is finite and keeps the booking tman measures for it.
    [InlineData(false, "dotnet", new[] { "build" }, false)]
    [InlineData(false, "node", new[] { "watch.js" }, false)]
    public void IsLongLived_IsTheStartersDeclarationOrARecognisedServer(bool declared, string program, string[] args, bool longLived) =>
        Assert.Equal(longLived, LaunchBooking.IsLongLived(declared, null, program, args,
            new BeagleTerm.SessionServer.Capabilities.Serve.ServeHost(false, _ => true, () => 8000)));

    [Fact]
    public async Task ADeclaredLongLivedOperation_IsBookedAsAService_AndAFiniteOneIsNot()
    {
        using var alloc = await NewAllocations(new FakeLauncher(),
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var watcher = alloc.WrapForQueue("node", ["watch.js"], null, null, "tok1", longLived: true)!.Value;
        Assert.Contains("--service", watcher.Args.TakeWhile(a => a != "--"));
        var test = alloc.WrapForQueue("dotnet", ["test"], null, null, "tok2", longLived: false)!.Value;
        Assert.DoesNotContain("--service", test.Args);
        Assert.DoesNotContain("--cores", test.Args);
    }

    /// <summary>An add-on (launch "addon") goes through the same decision, with its floor and one stable, replacing run name.</summary>
    [Fact]
    public async Task AnAddon_IsBookedAsAServiceAtItsFloor_UnderOneReplacingName()
    {
        using var alloc = await NewAllocations(new FakeLauncher(),
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var service = LaunchBooking.Service.From(System.Text.Json.JsonSerializer.SerializeToElement(new { name = "addon-ai-usage", cores = 0.1, mem = 256 }));
        var w = alloc.WrapForQueue("/bin/ai-usage", ["--status"], null, null, "tok1", longLived: true, service)!.Value;
        var flags = w.Args.TakeWhile(a => a != "--").ToArray();
        Assert.Equal(["--service", "--cores", "0.1", "--mem", "256", "--name",
            $"beagleterm-{BeagleTerm.Utilities.BeagleTermPaths.InstanceName}-addon-ai-usage", "--replace"], flags.SkipWhile(f => f != "--service"));
        // tman's own limits (30 quiet minutes, or what the folder's .tman.kdl sets for builds) are not a service's.
        Assert.Equal(["--max-time", "3650d", "--stall", "3650d"], flags.SkipWhile(f => f != "--max-time").Take(4));

        // A name that could reach outside its own runs, or a floor out of bounds, is not taken.
        Assert.Null(LaunchBooking.Service.From(System.Text.Json.JsonSerializer.SerializeToElement(new { name = "../x" })));
        var unbounded = LaunchBooking.Service.From(System.Text.Json.JsonSerializer.SerializeToElement(new { name = "a", cores = 64, mem = 1 }))!;
        Assert.Equal((null, null), (unbounded.Cores, unbounded.MemoryMb));
    }

    /// <summary>tman is told the restart rule only when it says that it knows it, and then keeps the run it has.</summary>
    [Theory]
    [InlineData("""["stop-grace","restart"]""", true)]
    [InlineData("""["stop-grace"]""", false)]
    [InlineData("null", false)]
    public async Task AServicesRestartRule_GoesToATmanThatHasThePart(string features, bool told)
    {
        using var alloc = await NewAllocations(new FakeLauncher(), queueJson: Queue.TrimEnd()[..^1] + ",\"features\":" + features + "}",
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var service = LaunchBooking.Service.From(System.Text.Json.JsonSerializer.SerializeToElement(new { name = "service-lane", restart = "on-failure" }));
        var flags = alloc.WrapForQueue("/bin/lane", ["run"], null, null, "tok1", longLived: true, service)!.Value.Args.TakeWhile(a => a != "--").ToArray();
        Assert.Equal(told ? ["--restart", "on-failure", "--stop-grace", "10s"] : ["--replace"], flags.SkipWhile(f => f != "--name").Skip(2));
        Assert.Equal(told, new FleetServiceRuns(alloc).Restarts);
    }

    /// <summary>And the recycle rules only when it says that it knows those too.</summary>
    [Theory]
    [InlineData("""["stop-grace","restart","recycle"]""", true)]
    [InlineData("""["stop-grace","restart"]""", false)]
    public async Task AServicesRecycleRules_GoToATmanThatHasThePart(string features, bool told)
    {
        using var alloc = await NewAllocations(new FakeLauncher(), queueJson: Queue.TrimEnd()[..^1] + ",\"features\":" + features + "}",
            help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
        var service = LaunchBooking.Service.From(System.Text.Json.JsonSerializer.SerializeToElement(
            new { name = "service-lane", restart = "always", recycle = new { after = "24h", health = "curl -fs localhost/up", healthFails = 5 } }));
        var flags = alloc.WrapForQueue("/bin/lane", ["run"], null, null, "tok1", longLived: true, service)!.Value.Args.TakeWhile(a => a != "--").ToArray();
        Assert.Equal(told ? ["--recycle-after", "24h", "--health", "curl -fs localhost/up", "--health-fails", "5"] : [], flags.SkipWhile(f => f != "--stop-grace").Skip(2));
        Assert.Equal(told, new FleetServiceRuns(alloc).Recycles);
    }

    /// <summary>Before the first look at tman's queue says so, a listing already tells that a tman that restarts is here.</summary>
    [Fact]
    public async Task WhatTmanCanDo_IsKeptWhileItIsSilent_AndNotWhenItIsGone()
    {
        var queue = Queue.TrimEnd()[..^1] + ",\"features\":[\"stop-grace\",\"restart\"]}";
        using var alloc = await NewAllocations(new FakeLauncher(), queueJson: "", queueExit: 1, help: "tman run ... --service  a run that never ends");
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var runs = new FleetServiceRuns(alloc, time);
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var (exit, answer) = (0, queue);
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(exit, answer, exit == 127 ? "sh: tman: not found" : "", false, false),
            "list" => new TmanResult(exit, "{\"features\":[\"restart\"],\"runs\":[]}", "", false, false),
            "help" => new TmanResult(0, "tman run ... --service  a run that never ends", "", false, false),
            _ => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
        });
        Assert.Equal((false, false, false), (runs.Restarts, runs.RestartsSoon, runs.Missing));
        Assert.NotNull(await runs.ListAsync(CancellationToken.None));
        Assert.True(runs.RestartsSoon);
        time.Advance(FleetServiceRuns.PollWithin);
        Assert.False(runs.RestartsSoon); // it does not wait for ever
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal((true, false), (runs.Restarts, runs.RestartsSoon));
        (exit, answer) = (1, "");
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal((true, false), (runs.Restarts, runs.Missing));
        (exit, answer) = (127, "");
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal((false, true), (runs.Restarts, runs.Missing));
        Assert.False(runs.Takes("/usr/bin/claude", ["-p", "x"])); // a slot, not a run
        Assert.False(runs.Takes("fleet-run", ["--", "x"]));
        Assert.True(runs.Takes("/bin/lane", ["run"]));
    }

    [Fact]
    public async Task TheRunsOfTheServices_AreReadFromTmansOwnRecord()
    {
        using var alloc = await NewAllocations(new FakeLauncher());
        var runs = new FleetServiceRuns(alloc);
        var asked = new List<string>();
        var answer = new TmanResult(0, """
            {"schema":1,"features":["restart"],"runs":[
              {"id":"r1","name":"beagleterm-x-service-lane","state":"running","startedAt":"2026-12-26T10:00:00Z","supervised":
                {"state":"waiting-to-restart","restartAt":"2026-12-26T10:05:00Z","crashes":2,"lastExit":{"at":"2026-12-26T10:04:55Z","exitCode":3,"output":"boom"}}},
              {"id":"r0","name":"beagleterm-x-service-lane","state":"exited","startedAt":"2026-12-26T09:00:00Z","endedAt":"2026-12-26T09:10:00Z","endReason":"crash-loop","exitCode":1,"supervised":{"state":"crash-looping"}},
              {"id":"r2","name":"old","state":"exited","startedAt":"2026-12-26T09:00:00Z","killReason":"SIGHUP"},
              {"id":"no-name","state":"running"}, 7]}
            """, "", false, false);
        alloc.Poller(alloc.LocalMachine)!.Run = (_, args, _, _) => { asked.Add(string.Join(' ', args)); return Task.FromResult(answer); };

        var list = (await runs.ListAsync(CancellationToken.None))!;
        Assert.Equal(["r1", "r0", "r2"], list.Select(r => r.Id));
        Assert.Equal((true, "waiting-to-restart", 2, 3, "boom"), (list[0].Live, list[0].Supervised!.State, list[0].Supervised!.Crashes, list[0].Supervised!.LastExitCode, list[0].Supervised!.LastOutput));
        Assert.Equal((false, true), (list[1].Live, list[1].CrashLoop));
        Assert.Equal((true, null), (list[2].Cut, list[2].Supervised));
        await runs.StopAsync("r1", CancellationToken.None);
        Assert.Equal(["list --all --json --label owner=beagleterm", "kill r1 --reason stopped in BeagleTerm"], asked);

        // Whatever is not a listing is no answer: read as "nothing runs", it would start a second copy.
        foreach (var bad in new[] { new TmanResult(1, answer.Stdout, "", false, false), new TmanResult(0, "", "", true, false), new TmanResult(0, "{}", "", false, false), new TmanResult(0, "{\"runs\":[", "", false, false),
            // Live, and not to be told apart or dated; and text that is no Unicode.
            new TmanResult(0, """{"runs":[{"id":"r9","name":"beagleterm-x-service-lane","state":"running"}]}""", "", false, false),
            new TmanResult(0, """{"runs":[{"id":"\ud800","name":"beagleterm-x-service-lane","state":"running"}]}""", "", false, false) })
        {
            answer = bad;
            Assert.Null(await runs.ListAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task ATmanWithoutTheFlags_RunsTheServerUnsized()
    {
        using var alloc = await NewAllocations(new FakeLauncher());
        var w = alloc.WrapForQueue("python3", ["-m", "http.server", "8000"], null, null, "tok1", longLived: true)!.Value;
        Assert.DoesNotContain("--service", w.Args);
        Assert.DoesNotContain("--cores", w.Args);
    }

    // ---- RPC identity and force ---------------------------------------------------------------------

    private sealed class LockedStream(MemoryStream inner) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) { lock (inner) inner.Write(buffer, offset, count); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { lock (inner) inner.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public JsonElement[] Frames()
        {
            byte[] bytes;
            lock (Sink) bytes = Sink.ToArray();
            return Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
        }
    }

    private static Peer NewPeer()
    {
        var sink = new MemoryStream();
        return new Peer(new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(new LockedStream(sink), new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static Peer NewWindow()
    {
        var w = NewPeer();
        Assert.True(w.Client.TryDeclareWindow());
        return w;
    }

    private string Terminal()
    {
        var pid = "p-" + Guid.NewGuid().ToString("N")[..10];
        _live.Add(pid);
        _issued.Add(pid);
        return ProcessTokens.Issue(pid);
    }

    private static int s_id;

    private static async Task<JsonElement> Call(FleetRpcHandler h, Peer peer, string method, object args)
    {
        var id = Interlocked.Increment(ref s_id) + 100_000;
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        var handled = h.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = peer.Frames().FirstOrDefault(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
            if (hit.ValueKind != JsonValueKind.Undefined) { await handled.WaitAsync(Bound); return hit; }
            if (handled.IsFaulted) await handled;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no reply to {method}");
            await Task.Delay(10);
        }
    }

    private static string Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString()! : throw new Xunit.Sdk.XunitException("not an error: " + reply);

    private async Task<(FleetRpcHandler Handler, FleetAllocations Alloc)> NewHandler(FakeLauncher launcher)
    {
        var alloc = await NewAllocations(launcher);
        var handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _live.Contains, pid => "name of " + pid, allocations: alloc);
        return (handler, alloc);
    }

    [Fact]
    public async Task AReservation_IsItsTerminals_AnotherCannotEndIt_TheUserCanWithForce()
    {
        var launcher = new FakeLauncher();
        var (h, _) = await NewHandler(launcher);
        using var _h = h;
        var mine = Terminal();
        var theirs = Terminal();
        var reply = await Call(h, NewPeer(), "fleet.reserve", new { kind = "build", cores = 2, memMb = 2048, callerToken = mine });
        var allocation = reply.GetProperty("result").GetProperty("allocation");
        var id = allocation.GetProperty("id").GetString()!;
        Assert.Equal("beagleterm", allocation.GetProperty("source").GetString());
        Assert.Contains("--cores", launcher.Last().Args);

        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.reserve", new { kind = "build" })));
        Assert.Equal("bad-request", Reason(await Call(h, NewPeer(), "fleet.reserve", new { kind = "rocket", callerToken = mine })));
        Assert.Equal("not-yours", Reason(await Call(h, NewPeer(), "fleet.unreserve", new { allocationId = id, callerToken = theirs })));
        Assert.Equal("not-yours", Reason(await Call(h, NewPeer(), "fleet.cancel", new { allocationId = id, callerToken = theirs, force = "user" })));
        var window = NewWindow();
        Assert.Equal("force-required", Reason(await Call(h, window, "fleet.cancel", new { allocationId = id })));
        var cancelled = await Call(h, window, "fleet.cancel", new { allocationId = id, force = "user" });
        Assert.Equal(id, cancelled.GetProperty("result").GetProperty("cancelled").GetProperty("id").GetString());
        Assert.True(launcher.Last().Stopped);
    }

    [Fact]
    public async Task ATerminal_EndsItsOwnReservation_AndAWindowsReservationEndsWithItsConnection()
    {
        var launcher = new FakeLauncher();
        var (h, alloc) = await NewHandler(launcher);
        using var _h = h;
        var mine = Terminal();
        var id = (await Call(h, NewPeer(), "fleet.reserve", new { kind = "test", callerToken = mine }))
            .GetProperty("result").GetProperty("allocation").GetProperty("id").GetString()!;
        var released = await Call(h, NewPeer(), "fleet.unreserve", new { allocationId = id, callerToken = mine });
        Assert.Equal(id, released.GetProperty("result").GetProperty("released")[0].GetProperty("id").GetString());

        var window = NewWindow();
        var wid = (await Call(h, window, "fleet.reserve", new { kind = "build" }))
            .GetProperty("result").GetProperty("allocation").GetProperty("id").GetString()!;
        Assert.NotNull(alloc.Holds.Get(wid));
        h.CleanupClient(window.Client.Id);
        Assert.Null(alloc.Holds.Get(wid));
    }

    /// <summary>Runs <see cref="OnStart"/> while a hold's tman is being started: the hold is listed, and has no process yet.</summary>
    private sealed class LauncherThatIsInterrupted : IHoldLauncher
    {
        public Action? OnStart { get; set; }
        public FakeHold? Started { get; private set; }
        public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine)
        {
            OnStart?.Invoke();
            return Started = new FakeHold { Say = onLine, Args = args };
        }
    }

    /// <summary>
    /// A reservation has no TTL of its own: one made for a terminal whose exit was already handled held the machine's room until
    /// the daemon ended. The exit lands once the caller was proved live, or while tman is being started.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalThatExitsWhileItReserves_LeavesNoReservation(bool beforeTheHold)
    {
        var fake = new FakeLauncher();
        var interrupted = new LauncherThatIsInterrupted();
        using var known = await NewAllocations(fake);
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, interrupted, transportOf: s => new FakeTransport(s.Name),
            startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        poller.Run = known.Poller(known.LocalMachine)!.Run;
        await poller.PollOnceAsync(CancellationToken.None);
        FleetRpcHandler? h = null;
        var token = Terminal();
        var pid = _issued[^1];
        void Exit()
        {
            if (_live.Remove(pid)) h!.OnProcessGone(pid);
        }
        if (!beforeTheHold) interrupted.OnStart = Exit;
        h = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), p =>
        {
            var live = _live.Contains(p);
            if (beforeTheHold) Exit();
            return live;
        }, _ => null, allocations: alloc);
        using var _h = h;

        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.reserve", new { kind = "build", callerToken = token })));
        Assert.Empty(alloc.Holds.List());
        Assert.True(interrupted.Started!.Stopped, "its tman hold was left running");
    }

    [Fact]
    public async Task TheSnapshot_IsTheReply_AndASubscriberGetsItsRev()
    {
        var (h, _) = await NewHandler(new FakeLauncher());
        using var _h = h;
        var window = NewWindow();
        var snap = (await Call(h, window, "fleet.allocation", new { window = true })).GetProperty("result");
        Assert.Equal("testbox", snap.GetProperty("machines")[0].GetProperty("name").GetString());
        Assert.True(snap.GetProperty("rev").GetInt64() >= 1);
        var sub = (await Call(h, window, "fleet.subscribe", new { window = true })).GetProperty("result");
        Assert.Equal(sub.GetProperty("rev").GetInt64(), sub.GetProperty("snapshot").GetProperty("rev").GetInt64());
        // A window that names the revision it holds is sent what it lacks.
        var again = (await Call(h, window, "fleet.allocation", new { window = true, since = sub.GetProperty("rev").GetInt64(), instanceId = snap.GetProperty("instanceId").GetString() })).GetProperty("result");
        Assert.Equal(sub.GetProperty("rev").GetInt64(), again.GetProperty("base").GetInt64());
        Assert.False(again.TryGetProperty("machines", out _));
    }

    // ---- the panel's lease rows while another daemon owns the table ---------------------------------

    private static object HomeStatus(string leaseId) => new
    {
        owner = "basehub-box",
        resources = new[] { new { name = "basebox-win", kind = "win-e2e", capacity = 1 } },
        leases = new[]
        {
            new
            {
                id = leaseId, target = "win-e2e", resource = "basebox-win", kind = "win-e2e", state = "held", reason = "e2e 1234",
                holder = new { host = "local", processId = "p-on-hub", name = "claude" },
                requestedAt = 1_765_000_000_000L, grantedAt = 1_765_000_001_000L, expiresAt = 1_765_000_120_000L, position = (int?)null,
            },
        },
    };

    [Fact]
    public async Task ThePanel_ShowsTheOwnersLeases_TheWindowCarried_UntilThatWindowLeaves()
    {
        // The window's daemon aggregates the panel; the hub owns the table (no table here).
        var alloc = await NewAllocations(new FakeLauncher());
        using var h = new FleetRpcHandler(null, null, new DesktopChangeFeed(), _live.Contains, pid => "name of " + pid, allocations: alloc);
        Assert.DoesNotContain(alloc.Snapshot().Allocations, a => a.Source == "lease");

        // Only a window may hand rows over.
        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.leaseRows", new { hub = "basehub", status = HomeStatus("lease-x"), callerToken = Terminal() })));

        var window = NewWindow();
        var used = await Call(h, window, "fleet.leaseRows", new { hub = "basehub", status = HomeStatus("lease-1") });
        Assert.True(used.GetProperty("result").GetProperty("used").GetBoolean());
        var lease = Assert.Single(alloc.Snapshot().Allocations, a => a.Source == "lease");
        Assert.Equal("lease-1", lease.Id);
        Assert.Equal("basebox-win", lease.Machine);
        // The hub's own terminal is the hub's, not this machine's.
        Assert.Equal("basehub", lease.Owner!.Host);
        Assert.Equal("p-on-hub", lease.Owner.ProcessId);

        // The window that carried them leaves: nobody keeps them current, so they go.
        h.CleanupClient(window.Client.Id);
        Assert.DoesNotContain(alloc.Snapshot().Allocations, a => a.Source == "lease");
    }

    [Fact]
    public async Task TheHub_OwnsTheLeasesNotTheIncidents_SaysSo_AndForwardsAnOveruseReplyAsTheAllocationPlane()
    {
        // basehub: the declared lease home, a remote daemon, so not the aggregator (that is basebox's local daemon).
        var alloc = await NewAllocations(new FakeLauncher(), aggregates: false);
        var feed = new DesktopChangeFeed();
        using var hub = new FleetRpcHandler(new FleetLeaseTable(), null, feed, _live.Contains, pid => "name of " + pid, allocations: alloc);
        var home = (await Call(hub, NewPeer(), "fleet.home", new { })).GetProperty("result");
        Assert.True(home.GetProperty("owner").GetBoolean());
        Assert.False(home.GetProperty("aggregates").GetBoolean());

        var window = NewWindow();
        Assert.True(feed.Subscribe(window.Client.Id, window: true, line => window.Client.WriteLineAsync(line, CancellationToken.None)));
        var replying = Call(hub, NewPeer(), "fleet.overuseReply", new { incident = "ou-1", action = "fix", note = "capping", callerToken = Terminal() });
        var req = await Requested(window, replying);
        Assert.Equal("fleet.overuseReply", req.GetProperty("method").GetString());
        Assert.Equal("allocation", req.GetProperty("plane").GetString());
        Assert.Equal("ou-1", req.GetProperty("params").GetProperty("incident").GetString());

        await AnswerForward(hub, window, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { incident = "ou-1", stage = "answered", open = true } });
        var reply = await replying.WaitAsync(Bound);
        Assert.Equal("answered", reply.GetProperty("result").GetProperty("stage").GetString());
    }

    [Fact]
    public async Task TheWindowsDaemon_SaysItAggregates()
    {
        var (h, _) = await NewHandler(new FakeLauncher());
        using var _h = h;
        Assert.True((await Call(h, NewPeer(), "fleet.home", new { })).GetProperty("result").GetProperty("aggregates").GetBoolean());
    }

    [Theory]
    [InlineData("fleet.overuseReply", "allocation")]
    [InlineData("fleet.allocation", "allocation")]
    [InlineData("fleet.reserve", "allocation")]
    [InlineData("fleet.unreserve", "allocation")]
    [InlineData("fleet.cancel", "allocation")]
    [InlineData("fleet.stats", "allocation")]
    [InlineData("fleet.lease", "lease")]
    [InlineData("fleet.renew", "lease")]
    [InlineData("fleet.release", "lease")]
    [InlineData("fleet.status", "lease")]
    [InlineData("fleet.resources", "lease")]
    public void EachForwardedMethod_NamesThePlaneThatOwnsIt(string method, string plane) =>
        Assert.Equal(plane, FleetRpcHandler.PlaneOf(method));

    private static async Task<JsonElement> Requested(Peer window, Task pending)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = window.Frames().FirstOrDefault(f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested");
            if (hit.ValueKind != JsonValueKind.Undefined) return hit.GetProperty("params");
            if (pending.IsFaulted) await pending;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("no fleet.forwardRequested");
            await Task.Delay(10);
        }
    }

    private static Task AnswerForward(FleetRpcHandler h, Peer window, string forwardId, object answer)
    {
        var node = JsonSerializer.SerializeToNode(answer)!.AsObject();
        node["forwardId"] = forwardId;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(999, "fleet.forwardResult", node))!;
        return h.HandleAsync("fleet.forwardResult", window.Client, request, CancellationToken.None);
    }

    [Fact]
    public async Task TheOwner_KeepsItsOwnRows_AndIgnoresACarriedCopy()
    {
        var alloc = await NewAllocations(new FakeLauncher());
        var table = new FleetLeaseTable(resources: [new FleetResource("basebox-win", "win-e2e")]);
        using var h = new FleetRpcHandler(table, null, new DesktopChangeFeed(), _live.Contains, pid => "name of " + pid, allocations: alloc);
        var used = await Call(h, NewWindow(), "fleet.leaseRows", new { status = HomeStatus("lease-1") });
        Assert.False(used.GetProperty("result").GetProperty("used").GetBoolean());
        Assert.DoesNotContain(alloc.Snapshot().Allocations, a => a.Id == "lease-1");
    }

    // ---- one read of a host, for a window's own daemon (tests/Statewalk/models/checked/fleet-host-read.kdl) ----------

    [Fact]
    public async Task HostRead_RunsOnlyItsOwnReads_AndOnlyForTheDesktopWindow()
    {
        var (h, alloc) = await NewHandler(new FakeLauncher());
        using var _ = alloc;
        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.hostRead", new { what = "queue" })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead", new { what = "kill --all" })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead", new { })));
        // The fake transport names a program that may not be here: either way the answer is the command's own result.
        var read = (await Call(h, NewWindow(), "fleet.hostRead", new { what = "hold-help" })).GetProperty("result");
        Assert.NotNull(FleetHostRead.TmanResultOf(read));
        var disk = (await Call(h, NewWindow(), "fleet.hostRead", new { what = "disk" })).GetProperty("result");
        Assert.True(FleetHostRead.DiskOf(disk) is { TotalMb: > 0 });
    }

    [Fact]
    public async Task HostRead_OfProcesses_NamesNumbersOnly_AtMostItsBound_AndSaysWhichItRead()
    {
        var (h, alloc) = await NewHandler(new FakeLauncher());
        using var _ = alloc;
        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.hostRead", new { what = "proc", pids = new[] { 1 } })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead", new { what = "proc" })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead", new { what = "proc", pids = new object[] { "1;id" } })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead", new { what = "proc", pids = new[] { -4 } })));
        Assert.Equal("bad-request", Reason(await Call(h, NewWindow(), "fleet.hostRead",
            new { what = "proc", pids = Enumerable.Range(1, FleetHostRead.MaxProcPids + 1).ToArray() })));
        var pid = Environment.ProcessId;
        var reply = await Call(h, NewWindow(), "fleet.hostRead", new { what = "proc", pids = new[] { pid } });
        if (OperatingSystem.IsWindows())
        {
            // No /proc and no POSIX shell: a Windows host is never read, and says so.
            Assert.Equal("not-here", Reason(reply));
            return;
        }
        var output = FleetHostRead.ProcOutputOf(reply.GetProperty("result"), [pid]);
        Assert.Equal(pid, BeagleTerm.SessionServer.Provenance.ProcChain.ParseByStart(output)[pid][0].Pid);
        Assert.Null(FleetHostRead.ProcOutputOf(reply.GetProperty("result"), [pid, 1]));   // read for other pids: not an answer
    }

    [Fact]
    public async Task ThePollersQuestion_ReachesAWindow_AndALateAnswerIsNotTaken()
    {
        using var alloc = await NewAllocations(new FakeLauncher());
        var feed = new DesktopChangeFeed();
        var h = new FleetRpcHandler(new FleetLeaseTable(), null, feed, _live.Contains, pid => pid, allocations: alloc);
        Assert.Null(await alloc.AskWindow!("workspace://me@buildhost3", "queue", null, CancellationToken.None).WaitAsync(Bound));

        var window = NewWindow();
        Assert.True(feed.Subscribe(window.Client.Id, window: true, line => window.Client.WriteLineAsync(line, CancellationToken.None)));
        var asking = alloc.AskWindow("workspace://me@buildhost3", "queue", null, CancellationToken.None);
        JsonElement asked = default;
        var deadline = DateTime.UtcNow + Bound;
        while (asked.ValueKind == JsonValueKind.Undefined)
        {
            Assert.True(DateTime.UtcNow < deadline, "the window was not asked");
            asked = window.Frames().Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested")
                .Select(f => f.GetProperty("params")).FirstOrDefault();
            await Task.Delay(10);
        }
        Assert.Equal("host", asked.GetProperty("plane").GetString());
        Assert.Equal("fleet.hostRead", asked.GetProperty("method").GetString());
        Assert.Equal("workspace://me@buildhost3", asked.GetProperty("params").GetProperty("uri").GetString());

        var answer = new { forwardId = asked.GetProperty("forwardId").GetString(), ok = true, result = new { exit = 0, stdout = "{}", stderr = "", timedOut = false } };
        var settled = await Call(h, window, "fleet.forwardResult", answer);
        Assert.True(settled.GetProperty("result").GetProperty("settled").GetBoolean());
        Assert.Equal("{}", FleetHostRead.TmanResultOf((await asking.WaitAsync(Bound))!.Result!.Value)!.Stdout);
        var late = await Call(h, window, "fleet.forwardResult", answer);
        Assert.False(late.GetProperty("result").GetProperty("settled").GetBoolean());
    }

    private static FleetHolds ThrowingHolds(FakeLauncher launcher, TimeProvider time, string on)
    {
        var caps = new TmanCaps("ok", new HashSet<string> { "agents" }, new HashSet<string> { "agents" }, HoldJson: false, Watch: false);
        return new FleetHolds(launcher, m => new FakeTransport(m), _ => caps, time)
        {
            Changed = (_, change) => { if (change == on) throw new InvalidOperationException("listener"); },
        };
    }

    [Fact]
    public void AHoldsOutputLine_WhoseListenerThrows_DoesNotEscapeTheOutputEvent()
    {
        var launcher = new FakeLauncher();
        using var holds = ThrowingHolds(launcher, TimeProvider.System, "admitted");
        var (hold, error) = holds.Start(new ReserveSpec("testbox", "agents", "agent", Slots: 1));
        Assert.Null(error);

        launcher.Last().Say("tman: holding 1 slot in agents");

        Assert.Equal("held", hold!.State);
    }

    [Fact]
    public void AHoldsExpiry_WhoseListenerThrows_DoesNotEscapeTheTimer()
    {
        var launcher = new FakeLauncher();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var holds = ThrowingHolds(launcher, time, "ended");
        var (hold, error) = holds.Start(new ReserveSpec("testbox", "agents", "agent", Slots: 1, Ttl: TimeSpan.FromMinutes(5)));
        Assert.Null(error);

        time.Advance(TimeSpan.FromMinutes(5));

        Assert.Null(holds.Get(hold!.Id));
    }
}
