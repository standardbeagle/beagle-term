using BeagleTerm.SessionServer.Containers;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Containers;

/// <summary>Which containers may be stopped, and what counts as use. What can't be told counts as in use.</summary>
public class ContainerRulesTests
{
    private static readonly FakeTimeProvider Time = new(DateTimeOffset.Parse("2026-12-30T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly FakeContainerHost _host = new(Time);

    private static ContainerSettings Settings(params (string Name, string Value)[] lines) =>
        lines.Aggregate(new ContainerSettings(), (s, l) => ContainerSettings.Set(s, l.Name, l.Value));

    private ContainerGroup Group(ContainerSettings settings) =>
        Assert.Single(ContainerRules.Groups([.. _host.All.Select(c => c.Facts)], settings));

    /// <summary>The verdict two minutes after a look that read ten seconds of processor time.</summary>
    private ContainerVerdict Judge(ContainerSettings settings, IReadOnlyList<LiveRun>? runs) =>
        ContainerRules.Judge(Group(settings), new ContainerSurroundings(Time.GetUtcNow(), runs, _host.Commands, _host.Use),
            TimeSpan.FromMinutes(30), (10, Time.GetUtcNow().AddMinutes(-2)), out _);

    private static LiveRun Run(string id, params (string, string)[] labels) => new(id, labels.ToDictionary(l => l.Item1, l => l.Item2));

    private void Expect(ContainerVerdictKind kind, string why, ContainerVerdict got)
    {
        Assert.Equal(kind, got.Kind);
        Assert.Contains(why, got.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingUsesIt()
    {
        _host.Add("db");
        Expect(ContainerVerdictKind.Quiet, "nothing", Judge(Settings(("container", "db")), []));
    }

    [Fact]
    public void AConnection_IsUse_AndOneThatCannotBeRead_Counts()
    {
        var db = _host.Add("db");
        db.Connections = 1;
        Expect(ContainerVerdictKind.Used, "1 open connection", Judge(Settings(("container", "db")), []));
        db.Connections = null;
        Expect(ContainerVerdictKind.Unproven, "connections", Judge(Settings(("container", "db")), []));
    }

    [Fact]
    public void ProcessorTime_IsUse_AboveItsQuietLevel_AndCounts_WhenItCannotBeRead()
    {
        var db = _host.Add("db");
        db.Cpu = 10 + 120 * 0.05;
        Expect(ContainerVerdictKind.Used, "0.05 cores", Judge(Settings(("container", "db")), []));
        Expect(ContainerVerdictKind.Quiet, "nothing", Judge(Settings(("container", "db cpu=0.1")), []));
        db.Cpu = null;
        Expect(ContainerVerdictKind.Unproven, "processor time", Judge(Settings(("container", "db")), []));
        db.Cpu = 3; // less than before: it was started again in between
        Expect(ContainerVerdictKind.TooEarly, "once", Judge(Settings(("container", "db")), []));
    }

    [Fact]
    public void ARecentStart_IsUse_AndAnUnknownOne_Counts()
    {
        var db = _host.Add("db");
        db.StartedAt = Time.GetUtcNow().AddMinutes(-29);
        Expect(ContainerVerdictKind.Used, "short while ago", Judge(Settings(("container", "db")), []));
        db.StartedAt = null;
        Expect(ContainerVerdictKind.Unproven, "started", Judge(Settings(("container", "db")), []));
    }

    /// <summary>A project whose tests use it only now and then: a run of it holds it, connected or not.</summary>
    [Theory]
    [InlineData("shop", "shop", true)]
    [InlineData("shop", "acme/shop", true)]
    [InlineData("acme/shop", "acme/shop", true)]
    [InlineData("acme/shop", "shop", false)] // a bare name is not proof of which owner's it is
    [InlineData("shop", "workshop", false)]
    public void ARunOfItsRepository_IsUse(string setting, string label, bool used)
    {
        _host.Add("db");
        Expect(used ? ContainerVerdictKind.Used : ContainerVerdictKind.Quiet, "", Judge(Settings(("container", $"db repo={setting}")), [Run("r1", ("repo", label))]));
    }

    [Fact]
    public void ItsOwnLabel_SaysWhichRunsUseIt()
    {
        var db = _host.Add("db");
        db.Labels[ContainerSettings.UsedByLabel] = "shop, blog";
        Assert.Null(Group(Settings()).Stays);
        Expect(ContainerVerdictKind.Used, "a run of blog", Judge(Settings(), [Run("r1", ("repo", "blog"))]));
        Expect(ContainerVerdictKind.Quiet, "", Judge(Settings(), [Run("r1", ("repo", "other"))]));
    }

    [Fact]
    public void RunsThatCannotBeRead_Count_OnlyForWhatARunCanHold()
    {
        _host.Add("db");
        Expect(ContainerVerdictKind.Unproven, "live runs", Judge(Settings(("container", "db repo=shop")), null));
        Expect(ContainerVerdictKind.Quiet, "", Judge(Settings(("container", "db")), null));
        _host["db"].Labels["tman.run"] = "abc";
        Expect(ContainerVerdictKind.Unproven, "live runs", Judge(Settings(("container", "db")), null));
        Expect(ContainerVerdictKind.Used, "abc", Judge(Settings(("container", "db")), [Run("abc")]));
    }

    /// <summary>Where every container is booked, the booking lives with the container's own process and is no sign of use.</summary>
    [Fact]
    public void ARunThatNamesIt_IsUse_ButItsOwnBookingIsNot()
    {
        _host.Add("db").Pid = 77;
        var run = Run("h1", ("container", "db"));
        Expect(ContainerVerdictKind.Used, "h1", Judge(Settings(("container", "db")), [run]));
        Expect(ContainerVerdictKind.Quiet, "", Judge(Settings(("container", "db")), [run with { OwnerPid = 77 }]));
    }

    [Theory]
    [InlineData("docker exec -it db sh", "", true)]
    [InlineData("docker logs -f other", "", false)]
    [InlineData("docker compose -p shop run web", "", true)]
    [InlineData("docker compose logs", "/srv/shop", true)]
    [InlineData("docker compose logs", "/srv/blog", false)]
    [InlineData("docker-compose up", "/srv/shop", true)]
    [InlineData("docker build .", "/srv/shop", false)]
    public void ACommandOnIt_IsUse(string command, string directory, bool used)
    {
        _host.Add("db", "shop").Labels["com.docker.compose.project.working_dir"] = "/srv/shop";
        _host.Commands = [new ContainerClient(command.Split(' '), directory)];
        Expect(used ? ContainerVerdictKind.Used : ContainerVerdictKind.Quiet, "", Judge(Settings(("project", "shop")), []));
        _host.Commands = null;
        Expect(ContainerVerdictKind.Unproven, "processes", Judge(Settings(("project", "shop")), []));
    }

    [Fact]
    public void OnTheHostsNetwork_ConnectionsSayNothing_SoOnlyAOneOffIsJudged()
    {
        var c = _host.Add("job");
        (c.HostNetwork, c.Connections) = (true, 9);
        Expect(ContainerVerdictKind.Unproven, "host's network", Judge(Settings(("container", "job")), []));
        Expect(ContainerVerdictKind.Quiet, "", Judge(Settings(("one-off", "on")), []));
    }

    [Fact]
    public void AnAttachedOneOff_IsUsed_WhileADockerRunLives()
    {
        _host.Add("job").Attached = true;
        _host.Commands = [new ContainerClient(["docker", "run", "--rm", "image"], "")];
        Expect(ContainerVerdictKind.Used, "attached", Judge(Settings(("one-off", "on")), []));
        _host.Commands = [];
        Expect(ContainerVerdictKind.Quiet, "", Judge(Settings(("one-off", "on")), []));
    }

    [Fact]
    public void OnlyWhatASettingOrItsLabelNames_MayBeStopped()
    {
        _host.Add("stranger");
        Assert.Equal(ContainerRules.NotNamed, Group(Settings()).Stays);
        Assert.Null(Group(Settings(("container", "stran*"))).Stays);
        Assert.Null(Group(Settings(("one-off", "on"))).Stays);
        Assert.Equal(ContainerRules.NotNamed, Group(Settings(("container", "strange"))).Stays);
        _host["stranger"].Labels["org.example.owner"] = "team";
        Assert.Null(Group(Settings(("owner-label", "org.example.owner"))).Stays);
    }

    [Fact]
    public void AOneOff_HasNoRestartPolicy_NoProject_AndNoDataOfItsOwn()
    {
        var c = _host.Add("job");
        c.Volumes.Add("shop-data");
        var group = Group(Settings(("one-off", "on")));
        Assert.Contains("shop-data", group.Stays);
        Assert.True(group.Unproven);
        c.Volumes.Clear();
        c.Restart = "always";
        Assert.NotNull(Group(Settings(("one-off", "on"))).Stays);
        c.Restart = "no";
        c.Labels["com.docker.compose.project"] = "shop";
        Assert.NotNull(Group(Settings(("one-off", "on"))).Stays);
    }

    [Fact]
    public void Keep_WinsOverEverything()
    {
        var c = _host.Add("db", "shop");
        c.Labels[ContainerSettings.OwnerLabel] = "shop";
        Assert.Contains("why", Group(Settings(("project", "shop"), ("keep", "db why"))).Stays);
        Assert.Contains("why", Group(Settings(("keep", "shop why"), ("container", "db"))).Stays);
        c.Labels[ContainerSettings.KeepLabel] = "a demo";
        Assert.Contains("a demo", Group(Settings(("project", "shop"))).Stays);
    }

    [Fact]
    public void AProject_MayBeStoppedByItsLabels_OnlyWhenEachSaysWhomItIsFor()
    {
        _host.Add("a", "shop").Labels[ContainerSettings.OwnerLabel] = "shop";
        _host.Add("b", "shop");
        var group = Group(Settings());
        Assert.True(group.Unproven);
        _host["b"].Labels[ContainerSettings.OwnerLabel] = "shop";
        Assert.Null(Group(Settings()).Stays);
    }

    [Theory]
    [InlineData("keep", "db")] // no reason
    [InlineData("keep", "db* because")] // no whole name
    [InlineData("keeep", "db because")] // a misspelt keep must not count as none
    [InlineData("project", "")]
    [InlineData("container", "db port=1")]
    [InlineData("container", "db cpu=-1")]
    [InlineData("one-off", "yes")]
    [InlineData("idle-minutes", "4")]
    public void ALineWithAMistake_IsRefused(string name, string value) =>
        Assert.Throws<FormatException>(() => Settings((name, value)));

    [Fact]
    public void AFileWithAMistakeAtTheStart_JudgesNothing()
    {
        using var dir = TestTempDir.Create("container-settings");
        var path = Path.Combine(dir.Path, ContainerSettings.FileName);
        File.WriteAllText(path, "container \"db repo=shop\"\none-off \"on\"\nidle-minutes \"10\"\n");
        var good = ContainerSettings.In(dir.Path, _ => { });
        Assert.Null(good.Problem);
        Assert.Equal((true, 10d), (good.Now.OneOffs, good.Now.IdleFor.TotalMinutes));
        Assert.Equal(["shop"], Assert.Single(good.Now.Entries).Repos);

        File.WriteAllText(path, "container \"db\"\nkeeep \"db it has data\"\n");
        var bad = ContainerSettings.In(dir.Path, _ => { });
        Assert.NotNull(bad.Problem);
        _host.Add("db").Labels[ContainerSettings.OwnerLabel] = "shop";
        Assert.NotNull(Group(bad.Now).Stays);
    }
}
