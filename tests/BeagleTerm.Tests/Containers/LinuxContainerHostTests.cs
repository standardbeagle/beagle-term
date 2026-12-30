using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Containers;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Containers;

/// <summary>What the Linux host reads of a container, from a /proc and a cgroup tree of the test's own, and what it asks the runtime.</summary>
public sealed class LinuxContainerHostTests : IDisposable
{
    private const string Id = "a1b2c3d4e5f6aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Listens = "   0: 00000000:1538 00000000:0000 0A 00000000:00000000\n";
    private readonly TestTempDir _dir = TestTempDir.Create("container-host");
    private readonly List<string> _asked = [];
    private (int, string)? _answer = (0, "");

    public void Dispose() => _dir.Dispose();

    private LinuxContainerHost Host(IReadOnlyList<AgentProcessDetector.ProcInfo>? processes = null) =>
        new(new HostContainerReader { Run = Answer }, Path.Combine(_dir.Path, "proc"), Path.Combine(_dir.Path, "cgroup"), () => processes ?? []) { Run = Answer };

    private Task<(int, string)?> Answer(string program, IReadOnlyList<string> args, CancellationToken ct)
    {
        _asked.Add($"{program} {string.Join(' ', args)}");
        return Task.FromResult(_answer);
    }

    private void Write(string path, string text)
    {
        var full = Path.Combine(_dir.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static ContainerFacts Facts(int pid) => new(Id, "db", pid, null, new Dictionary<string, string>(), "no", false, false, []);

    [Theory]
    [InlineData("   1: 020011AC:1538 010011AC:D2F0 01 0:0", 1)] // from outside
    [InlineData("   1: 0100007F:1538 0100007F:D2F0 01 0:0\n   2: 0100007F:D2F0 0100007F:1538 01 0:0", 0)] // both ends within
    [InlineData("   1: 0100007F:1538 0100007F:D2F0 01 0:0\n   2: 0100007F:D2F0 0100007F:1538 01 0:0\n   3: 020011AC:1538 010011AC:D2F1 01 0:0", 1)]
    [InlineData("   1: 020011AC:D2F0 010011AC:01BB 01 0:0", 0)] // its own way out
    [InlineData("   1: 020011AC:1538 010011AC:D2F0 06 0:0", 0)] // closed
    public void Connections_AreThoseFromOutside_ToAPortItListensOn(string rows, int expected) =>
        Assert.Equal(expected, LinuxContainerHost.OpenFromOutside(Listens + rows));

    [Fact]
    public void Use_IsReadOnlyOfAProcessThatIsTheContainers()
    {
        Write("proc/42/cgroup", $"0::/system.slice/docker-{Id}.scope\n");
        Write("proc/42/net/tcp", "header\n" + Listens + "   1: 020011AC:1538 010011AC:D2F0 01 0:0\n");
        Write($"cgroup/system.slice/docker-{Id}.scope/cpu.stat", "usage_usec 2500000\nuser_usec 1\n");
        Assert.Equal(new ContainerUse(1, 2.5), Host().Use(Facts(42)));

        // The runtime is in another VM: here the pid is a stranger's.
        Write("proc/43/cgroup", "0::/user.slice\n");
        Write("proc/43/net/tcp", Listens);
        Assert.Equal(new ContainerUse(null, null), Host().Use(Facts(43)));
        Assert.Equal(new ContainerUse(null, null), Host().Use(Facts(44)));
    }

    [Fact]
    public void Clients_AreTheRuntimesCommands_AndNoProcessTableIsNotNone()
    {
        Assert.Null(Host().Clients());
        var found = Host([new(1, 0, "/usr/bin/docker", ["exec", "db", "sh"]), new(2, 0, "/usr/bin/dockerd", []), new(3, 0, "bash", ["docker"])]).Clients();
        Assert.Equal(["/usr/bin/docker", "exec", "db", "sh"], Assert.Single(found!).Args);
    }

    [Theory]
    [InlineData(0, "exited\n", "Stopped")]
    [InlineData(0, "running\n", "Running")]
    [InlineData(0, "", "Gone")]
    [InlineData(1, "", "Unreadable")]
    public async Task Presence_TellsGoneFromUnreadable(int exit, string stdout, string expected)
    {
        _answer = (exit, stdout);
        Assert.Equal(expected, (await Host().PresenceAsync(Id, CancellationToken.None)).ToString());
    }

    [Fact]
    public async Task Acts_AreStopStartAndTheRestartPolicy_AndAFailureIsSaid()
    {
        var host = Host();
        Assert.Null(await host.SetRestartAsync(Id, "no", CancellationToken.None));
        Assert.Null(await host.StopAsync(Id, CancellationToken.None));
        Assert.Null(await host.StartAsync(Id, CancellationToken.None));
        Assert.Equal([$"docker update --restart=no {Id}", $"docker stop {Id}", $"docker start {Id}"], _asked);
        _answer = (1, "");
        Assert.Equal("docker stop ended with 1", await host.StopAsync(Id, CancellationToken.None));
        _answer = null;
        Assert.NotNull(await host.StopAsync(Id, CancellationToken.None));
    }

    [Theory]
    [InlineData("running healthy", true)]
    [InlineData("running ", true)]
    [InlineData("running starting", false)]
    [InlineData("exited ", false)]
    public async Task Ready_IsHealthy_OrRunningWithoutACheck(string answer, bool ready)
    {
        _answer = (0, answer + "\n");
        Assert.Equal(ready, await Host().ReadyAsync(Id, CancellationToken.None) == true);
    }

    [Fact]
    public async Task TheRunningContainers_AreReadWhole_OrNotAtAll()
    {
        var line = $$$"""{"id":"{{{Id}}}","name":"/db","pid":42,"started":"2026-12-30T08:00:00.5Z","labels":{"tman.run":"r1"},"restart":"always","network":"host","attached":true,"mounts":[{"Type":"volume","Name":"shop-data"},{"Type":"volume","Name":"{{{Id}}}"},{"Type":"bind","Source":"/srv"}]}""";
        var c = Assert.Single(HostContainerReader.ParseFacts(line + "\nnot json\n"));
        Assert.Equal((Id, "db", 42, "always", true, true), (c.Id, c.Name, c.Pid, c.Restart, c.HostNetwork, c.Attached));
        Assert.Equal("r1", c.Label("tman.run"));
        Assert.Equal(["shop-data"], c.NamedVolumes); // a volume without a name of its own dies with the container
        Assert.Equal(8, c.StartedAt!.Value.UtcDateTime.Hour);

        var reader = new HostContainerReader { Run = (_, args, _) => Task.FromResult<(int, string)?>(args[0] == "ps" ? (0, $"{Id}\nother\n") : (0, line)) };
        Assert.Equal(("docker", null), await reader.RunningAsync(CancellationToken.None)); // one of two did not say
        reader = new HostContainerReader { Run = (_, _, _) => Task.FromResult<(int, string)?>((1, "")) };
        Assert.Equal(("docker", null), await reader.RunningAsync(CancellationToken.None));
        reader = new HostContainerReader { Run = (_, _, _) => Task.FromResult<(int, string)?>(null) };
        Assert.Null((await reader.RunningAsync(CancellationToken.None)).Runtime);
    }
}
