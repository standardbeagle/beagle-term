using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>procinfo.host</c>: the host's figures read from /proc, its containers from docker or podman with each one's
/// limit (an uncapped container named as such), and the GUI's grouping of hosts by the machine they share.
/// </summary>
public sealed class HostResourcesTests
{
    private const string DockerStats = """
        {"BlockIO":"0B / 0B","CPUPerc":"150.40%","Container":"a1b2c3d4e5f6","ID":"a1b2c3d4e5f6","MemPerc":"3.1%","MemUsage":"512MiB / 15.5GiB","Name":"wp-db","NetIO":"1kB / 2kB","PIDs":"30"}
        {"CPUPerc":"0.50%","ID":"0f9e8d7c6b5a","MemUsage":"1.5GiB / 2GiB","Name":"runfast-images"}
        not json
        {"CPUPerc":"1%","ID":"bad id; rm -rf","MemUsage":"1MiB / 1GiB","Name":"evil"}
        """;

    private const string DockerInspect = """
        a1b2c3d4e5f6aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|0|0|0|0
        0f9e8d7c6b5abbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb|2000000000|0|0|2147483648
        """;

    [Fact]
    public void Stats_ReadsUseInCoresAndMegabytes_AndRefusesAnIdThatIsNotAnId()
    {
        var rows = HostContainerReader.ParseStats(DockerStats);
        Assert.Equal(2, rows.Count);
        Assert.Equal(("wp-db", (double?)1.504, (long?)512), (rows[0].Name, rows[0].CpuCores, rows[0].MemMb));
        Assert.Equal((long?)1536, rows[1].MemMb);
        Assert.DoesNotContain(rows, r => r.Name == "evil");
    }

    [Fact]
    public void Inspect_ReadsTheCpuLimit_FromNanoCpusOrQuota_AndNoneIsNull()
    {
        var limits = HostContainerReader.ParseInspect(DockerInspect + "\ncccc|0|50000|100000|0\n");
        Assert.Equal(((double?)null, (long?)null), limits.Single(kv => kv.Key.StartsWith("a1b2", StringComparison.Ordinal)).Value);
        Assert.Equal(((double?)2, (long?)2048), limits.Single(kv => kv.Key.StartsWith("0f9e", StringComparison.Ordinal)).Value);
        Assert.Equal((double?)0.5, limits["cccc"].Cpu);
    }

    [Fact]
    public async Task Containers_JoinUseAndLimits_AnUncappedOneIsMarked_AndPodmanAnswersWhenDockerIsAbsent()
    {
        var calls = new List<string>();
        var reader = new HostContainerReader(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T22:00:00Z")))
        {
            Run = (program, args, _) =>
            {
                calls.Add(program + " " + args[0]);
                // No docker on this host; podman answers.
                (int, string)? result = program == "docker" ? null : args[0] == "stats" ? (0, DockerStats) : (0, DockerInspect);
                return Task.FromResult(result);
            },
        };
        var got = (await reader.ReadAsync(CancellationToken.None))!;
        Assert.Equal("podman", got.Runtime);
        var db = got.Items.Single(i => i.Name == "wp-db");
        Assert.True(db.Uncapped);
        Assert.Equal("a1b2c3d4e5f6", db.Id);
        var capped = got.Items.Single(i => i.Name == "runfast-images");
        Assert.False(capped.Uncapped);
        Assert.Equal(((double?)2, (long?)2048), (capped.CpuLimitCores, capped.MemLimitMb));

        // A second ask inside the cache window runs nothing.
        var before = calls.Count;
        await reader.ReadAsync(CancellationToken.None);
        Assert.Equal(before, calls.Count);
    }

    [Fact]
    public async Task NoRuntime_OrNoAccess_IsNoContainers_NeverAnError()
    {
        var reader = new HostContainerReader
        {
            // docker refuses (permission denied on its socket: exit 1); podman is not installed.
            Run = (program, _, _) => Task.FromResult<(int, string)?>(program == "docker" ? (1, "") : null),
        };
        Assert.Null(await reader.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public void ProcFiles_GiveBusyAndUsed()
    {
        var a = HostResourceMeter.ParseProcStat("cpu  100 0 100 800 0 0 0 0 0 0\ncpu0 1 2 3 4\n")!.Value;
        var b = HostResourceMeter.ParseProcStat("cpu  200 0 200 900 100 0 0 0 0 0\n")!.Value;
        // 400 ticks passed, 200 of them idle or iowait: half busy.
        Assert.Equal(0.5, (double)((b.Total - a.Total) - (b.Idle - a.Idle)) / (b.Total - a.Total));
        Assert.Equal(((long?)16000, (long?)6000), HostResourceMeter.ParseMeminfo("MemTotal:       16384000 kB\nMemFree: 1 kB\nMemAvailable:   10240000 kB\n"));
        Assert.Equal(((long?)16000, (long?)null), HostResourceMeter.ParseMeminfo("MemTotal: 16384000 kB\n"));
    }

    private static HostResourcesResponse Reading(string host, string os, string? wsl, int cores, long mem, double cpu, long used) =>
        new(host, os, wsl, cores, mem, cpu, used, 0, [], null);

    [Fact]
    public void Grouping_PutsThisComputerAndItsDistrosTogether_AndSaysWhatWindowsUsesOutsideThem()
    {
        var rows = new List<HostRow>
        {
            new("Ubuntu", "Ubuntu", "wsl", true, Reading("tablet", "linux", "Ubuntu", 8, 7900, 2, 3000), null),
            new("local", "this computer", "local", true, Reading("tablet", "windows", null, 8, 16000, 5, 11000), null),
            new("beagle@buildhost3:22", "buildhost3", "workspace", false, Reading("buildhost3", "linux", null, 32, 29000, 4, 9000), null),
            new("beagle@down:22", "down", "workspace", false, null, "The host did not answer in time"),
        };
        var machines = HostResourcesMessageHandler.Group(rows);
        Assert.Equal(3, machines.Count);
        var here = machines[0];
        Assert.Equal(("tablet", (int?)8, (long?)16000), (here.Name, here.CapCores, here.CapMemMb));
        Assert.Equal(new[] { "local", "Ubuntu" }, here.Rows.Select(r => r.Key).ToArray());
        // Windows' figures include the VM: what is left after the distro is the machine's own use.
        Assert.Equal(((double?)3, (long?)8000), (here.Rows[0].OwnCpuCores, here.Rows[0].OwnMemUsedMb));
        Assert.Equal("buildhost3", machines[1].Name);
        Assert.Equal("The host did not answer in time", machines[2].Rows.Single().Error);
    }

    [Fact]
    public void Grouping_LeavesOwnUseUnknown_WhenADistroCouldNotBeMeasured()
    {
        var rows = new List<HostRow>
        {
            new("local", "this computer", "local", true, Reading("tablet", "windows", null, 8, 16000, 5, 11000), null),
            new("Ubuntu", "Ubuntu", "wsl", true, null, "The host could not measure its resources"),
        };
        var here = Assert.Single(HostResourcesMessageHandler.Group(rows));
        Assert.Null(here.Rows[0].OwnCpuCores);
        Assert.Equal(2, here.Rows.Count);
    }
}
