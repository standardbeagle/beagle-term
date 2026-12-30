using BeagleTerm.SessionServer.Containers;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Containers;

/// <summary>
/// What the duty does with what <see cref="ContainerRules"/> found: the mode, the limit, the record, and the way back. The states
/// one stop goes through, in every order: tests/Statewalk/models/container-idle-stop.kdl.
/// </summary>
public sealed class ContainerIdleStopTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-30T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly TestTempDir _dir = TestTempDir.Create("container-stop");
    private readonly FakeContainerHost _host;
    private readonly List<ContainerIdleStop> _duties = [];
    private ContainerSettings _settings = new();
    private IReadOnlyList<LiveRun>? _runs = [];

    public ContainerIdleStopTests() => _host = new FakeContainerHost(_time);

    public void Dispose()
    {
        foreach (var d in _duties) d.Dispose();
        _dir.Dispose();
    }

    private ContainerIdleStop Duty(string? mode = "auto", Func<bool>? handedOver = null)
    {
        var duty = new ContainerIdleStop(_host, () => _settings, Path.Combine(_dir.Path, "container-stop.json"),
            Path.Combine(_dir.Path, "container-stops.json"), _time, mode, handedOver) { LiveRuns = _ => Task.FromResult(_runs) };
        _duties.Add(duty);
        return duty;
    }

    private void Set(params (string Name, string Value)[] lines) =>
        _settings = lines.Aggregate(_settings, (s, l) => ContainerSettings.Set(s, l.Name, l.Value));

    /// <summary>Passes over a while, as the duty makes them.</summary>
    private async Task<List<ContainerStop>> PassesAsync(ContainerIdleStop duty, int minutes)
    {
        var done = new List<ContainerStop>();
        for (var m = 0; m <= minutes; m += 2)
        {
            done.AddRange(await duty.PassAsync(CancellationToken.None));
            _time.Advance(ContainerIdleStop.Interval);
        }
        return done;
    }

    private static async Task<ContainerRow> RowAsync(ContainerIdleStop duty, string group) =>
        (await duty.LookAsync(CancellationToken.None)).Rows.Single(r => r.Group == group);

    [Fact]
    public async Task AnIdleProject_IsStoppedWhole_WithTheWayBackWritten_AndStartedAgainAsItWas()
    {
        Set(("project", "shop"));
        _host.Add("shop-db", "shop").Restart = "always";
        _host.Add("shop-web", "shop");
        var duty = Duty();

        Assert.Empty(await PassesAsync(duty, 28));
        var stop = Assert.Single(await PassesAsync(duty, 4));

        Assert.Equal("project:shop", stop.Group);
        Assert.Equal(["restart=no shop-db", "stop shop-db", "stop shop-web"], _host.Acts);
        Assert.All(_host.All, c => Assert.False(c.Removed));

        _host.Acts.Clear();
        var started = await duty.StartAsync("shop", CancellationToken.None);
        Assert.True(started!.Value.Ready);
        Assert.Equal(["start shop-db", "restart=always shop-db", "start shop-web"], _host.Acts);
        Assert.Equal(ContainerStopState.Started, Assert.Single(duty.Stops).State);
        Assert.Null(await duty.StartAsync("shop", CancellationToken.None)); // nothing of that name is stopped any more
    }

    [Fact]
    public async Task ItShips_InReport_WhichWritesWhatItWouldStop_OncePerTime_AndTouchesNothing()
    {
        Set(("container", "db"));
        _host.Add("db");
        var duty = Duty(mode: null);
        Assert.Equal(HostDutyMode.Report, duty.Mode);

        Assert.Empty(await PassesAsync(duty, 60));
        Assert.Empty(_host.Acts);
        Assert.Equal(ContainerStopState.Reported, Assert.Single(duty.Stops).State);
        Assert.Equal("due", (await RowAsync(duty, "container:db")).State);

        _host["db"].Connections = 1;
        await PassesAsync(duty, 2);
        _host["db"].Connections = 0;
        await PassesAsync(duty, 34);
        Assert.Equal(2, duty.Stops.Count);
        Assert.Empty(_host.Acts);
    }

    [Fact]
    public async Task ALook_ChangesNothing_AndSaysWhyEachStays()
    {
        Set(("container", "db"), ("keep", "mail the inbox of the team"));
        _host.Add("db").Connections = 2;
        _host.Add("mail");
        _host.Add("stranger");
        var duty = Duty();
        Assert.Equal("2 open connections", (await RowAsync(duty, "container:db")).Why);
        Assert.Equal(("stays", "it is to stay up: the inbox of the team"), (await RowAsync(duty, "container:mail")) is var m ? (m.State, m.Why) : default);
        Assert.Equal(("stays", ContainerRules.NotNamed), (await RowAsync(duty, "container:stranger")) is var s ? (s.State, s.Why) : default);
        Assert.Empty(_host.Acts);
        Assert.False(File.Exists(Path.Combine(_dir.Path, "container-stops.json")));
    }

    [Fact]
    public async Task OnePass_StopsNoMoreThanItsLimit_AndTheNextGoesOn()
    {
        Set(("container", "db-*"));
        for (var i = 0; i < 5; i++) _host.Add($"db-{i}");
        var duty = Duty();
        await duty.SetLimitAsync(2);
        await PassesAsync(duty, 28);

        Assert.Equal(2, (await duty.PassAsync(CancellationToken.None)).Count);
        Assert.Equal(3, _host.All.Count(c => c.Running));
        await duty.PassAsync(CancellationToken.None);
        await duty.PassAsync(CancellationToken.None);
        Assert.DoesNotContain(_host.All, c => c.Running);
        Assert.Equal(2, Duty().Limit); // kept over a restart
    }

    /// <summary>The server dies between the two containers of a project.</summary>
    [Fact]
    public async Task ACutOffStop_IsFinishedByTheNextServer()
    {
        Set(("project", "shop"));
        _host.Add("a", "shop");
        _host.Add("b", "shop");
        var first = Duty();
        await PassesAsync(first, 28);
        _host.BeforeAct = what => { if (what == "stop b") throw new IOException("the server is gone"); };
        await Assert.ThrowsAsync<IOException>(() => first.PassAsync(CancellationToken.None));
        Assert.Equal((false, true), (_host["a"].Running, _host["b"].Running));
        _host.BeforeAct = null;

        var second = Duty();
        Assert.Equal(ContainerStopState.Planned, Assert.Single(second.Stops).State); // written before it was done
        await PassesAsync(second, 4);
        Assert.False(_host["b"].Running);
        Assert.Equal(ContainerStopState.Stopped, Assert.Single(second.Stops).State);
    }

    [Fact]
    public async Task ACutOffStop_OfWhatIsUsedAgain_IsTakenBack()
    {
        Set(("project", "shop"));
        _host.Add("a", "shop").Restart = "always";
        _host.Add("b", "shop");
        var first = Duty();
        await PassesAsync(first, 28);
        _host.BeforeAct = what => { if (what == "stop b") throw new IOException("the server is gone"); };
        await Assert.ThrowsAsync<IOException>(() => first.PassAsync(CancellationToken.None));
        _host.BeforeAct = null;
        _host["b"].Connections = 1;

        var second = Duty();
        await PassesAsync(second, 2);
        Assert.True(_host["a"].Running);
        Assert.Equal("always", _host["a"].Restart);
        Assert.Equal(ContainerStopState.TakenBack, Assert.Single(second.Stops).State);
    }

    [Fact]
    public async Task OneThatCannotBeStopped_DoesNotTakeTheOthersTurn_AndIsTriedAgain()
    {
        Set(("container", "db-*"));
        _host.Add("db-0").Refuses = true;
        _host.Add("db-1");
        var duty = Duty();
        await duty.SetLimitAsync(1);
        await PassesAsync(duty, 34);
        Assert.False(_host["db-1"].Running);
        Assert.Equal("docker stop ended with 1", duty.Stops.Single(s => s.Group == "container:db-0").Problem);
        _host["db-0"].Refuses = false;
        await duty.PassAsync(CancellationToken.None);
        Assert.False(_host["db-0"].Running);
        Assert.Equal(2, duty.Stops.Count);
    }

    /// <summary>What was stopped is started when a run says that it uses it, and not for a run that doesn't.</summary>
    [Fact]
    public async Task ARunThatNamesIt_GetsItStarted()
    {
        Set(("container", "db repo=shop"));
        _host.Add("db").Restart = "unless-stopped";
        var duty = Duty();
        await PassesAsync(duty, 32);
        Assert.False(_host["db"].Running);

        _runs = [new LiveRun("run1", new Dictionary<string, string> { ["repo"] = "shop" })];
        await PassesAsync(duty, 2);
        Assert.False(_host["db"].Running);
        _runs = [new LiveRun("run2", new Dictionary<string, string> { ["container"] = "db" })];
        await PassesAsync(duty, 2);
        Assert.True(_host["db"].Running);
        Assert.Equal("unless-stopped", _host["db"].Restart);
    }

    [Fact]
    public async Task OneThatSomebodyStarted_GetsItsRestartPolicyBack()
    {
        Set(("container", "db"));
        var db = _host.Add("db");
        db.Restart = "always";
        var duty = Duty();
        await PassesAsync(duty, 32);
        (db.Running, db.StartedAt) = (true, _time.GetUtcNow());
        await duty.PassAsync(CancellationToken.None);
        Assert.Equal("always", db.Restart);
        Assert.Equal(ContainerStopState.Started, Assert.Single(duty.Stops).State);
    }

    [Fact]
    public async Task AContainerSomebodyRemoved_IsClosed_NotStarted()
    {
        Set(("container", "db"));
        _host.Add("db");
        var duty = Duty();
        await PassesAsync(duty, 32);
        _host["db"].Removed = true;
        await duty.PassAsync(CancellationToken.None);
        Assert.Equal(ContainerStopState.Gone, Assert.Single(duty.Stops).State);
    }

    /// <summary>A runtime that doesn't answer is a problem to show, never "no containers", and says nothing about how long they were idle.</summary>
    [Fact]
    public async Task ARuntimeThatDoesNotAnswer_IsAProblem_AndClosesNothing()
    {
        Set(("container", "db-*"));
        _host.Add("db-0");
        var duty = Duty();
        await PassesAsync(duty, 32);
        _host.Unreadable = true;
        await PassesAsync(duty, 4);
        Assert.Equal(ContainerStopState.Stopped, Assert.Single(duty.Stops).State);
        var look = await duty.LookAsync(CancellationToken.None);
        Assert.NotNull(look.Problem);
        Assert.Empty(look.Rows);
    }

    [Fact]
    public async Task ARecordThatCannotBeRead_StopsNothing_AndIsLeftAlone()
    {
        Set(("container", "db"));
        _host.Add("db");
        var path = Path.Combine(_dir.Path, "container-stops.json");
        await File.WriteAllTextAsync(path, "{ torn");
        var duty = Duty();
        Assert.Empty(await PassesAsync(duty, 40));
        Assert.Empty(_host.Acts);
        Assert.Equal("{ torn", await File.ReadAllTextAsync(path));
        Assert.Contains("container-stops.json", (await duty.LookAsync(CancellationToken.None)).Problem);
    }

    [Fact]
    public async Task AServerThatHandedOver_StopsNothingMore()
    {
        Set(("container", "db-*"));
        for (var i = 0; i < 3; i++) _host.Add($"db-{i}");
        var handedOver = false;
        var duty = Duty(handedOver: () => handedOver);
        await PassesAsync(duty, 28);
        _host.BeforeAct = _ => handedOver = true; // in the middle of the first
        await duty.PassAsync(CancellationToken.None);
        Assert.Equal(["stop db-0"], _host.Acts);
        Assert.Empty(await duty.PassAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TheUsersOwnPass_StopsWhatIsDue_InReportToo_AndNothingElse()
    {
        Set(("container", "db-*"));
        _host.Add("db-0");
        _host.Add("db-1").Connections = 1;
        var duty = Duty(mode: "report");
        await PassesAsync(duty, 32);
        Assert.Equal("container:db-0", Assert.Single(await duty.StopDueNowAsync(CancellationToken.None)).Group);
        Assert.True(_host["db-1"].Running);
    }

    [Fact]
    public async Task TheRecord_KeepsEveryOneThatCanBeUndone_AndForgetsTheOldestOthers()
    {
        var log = new ContainerStopLog(Path.Combine(_dir.Path, "log.json"));
        ContainerStop Stop(int n, ContainerStopState state) =>
            new($"s{n}", "container:x", state, _time.GetUtcNow().AddMinutes(n), _time.GetUtcNow(), [], 30, "");
        await log.WriteAsync(Stop(0, ContainerStopState.Stopped), CancellationToken.None);
        for (var i = 1; i <= ContainerStopLog.MaxClosed + 3; i++) await log.WriteAsync(Stop(i, ContainerStopState.Reported), CancellationToken.None);
        Assert.Equal(ContainerStopLog.MaxClosed + 1, log.All.Count);
        Assert.Equal(["s0", "s4"], log.All.Take(2).Select(s => s.Id));
    }
}
