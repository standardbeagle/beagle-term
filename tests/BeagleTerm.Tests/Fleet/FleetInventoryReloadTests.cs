using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The aggregating daemon reads the machine inventory again when the file changes, without a restart: new machines
/// are polled, changed entries take effect, a machine taken out goes unless holds still run on it, and a file that
/// does not read keeps the machines read last.
/// </summary>
public sealed class FleetInventoryReloadTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private const string Queue = """
        {"schema":2,"host":{"cores":8,"memMb":16384},
         "queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("bt-fleet-inv-reload-");
    private string Inventory => Path.Combine(_dir.FullName, "machines.kdl");

    public void Dispose()
    {
        try { _dir.Delete(recursive: true); } catch (IOException) { }
    }

    private const string Buildhost3 = "machine \"buildhost3\" { ssh \"buildhost3\"; role \"runner\"; host-cores 16 }\n";
    private const string Buildhost4 = "machine \"buildhost4\" { ssh \"buildhost4\"; role \"runner\"; host-cores 24 }\n";

    private FleetAllocations NewAllocations(string inventory, FleetAllocationRpcTests.FakeLauncher? launcher = null, TimeProvider? time = null)
    {
        File.WriteAllText(Inventory, inventory);
        return new FleetAllocations(aggregates: true, inventoryPath: Inventory, launcher ?? new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), time: time, startPolling: false,
            localName: "testbox", isMe: _ => false);
    }

    private static FleetMachineSpec? Spec(FleetAllocations alloc, string name) =>
        alloc.Machines.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task AMachineAddedToTheFile_IsPolled_WithoutARestart()
    {
        using var alloc = NewAllocations(Buildhost3);
        Assert.Null(alloc.Poller("buildhost4"));

        await File.WriteAllTextAsync(Inventory, Buildhost3 + Buildhost4);
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.NotNull(alloc.Poller("buildhost4"));
        Assert.NotNull(Spec(alloc, "buildhost4"));
        Assert.Contains(alloc.Snapshot().Machines, m => m.Name == "buildhost4");
        Assert.NotNull(alloc.Poller("buildhost3"));
        Assert.NotNull(alloc.Poller(alloc.LocalMachine));
    }

    [Fact]
    public async Task TheTimer_NoticesTheFileChanged_AndReadsItOffItsOwnThread()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T00:00:00Z"));
        using var alloc = NewAllocations(Buildhost3, time: time);
        // The first check only records that the file is unchanged.
        time.Advance(FleetAllocations.InventoryCheckEvery + TimeSpan.FromSeconds(1));
        await alloc.InventoryChecked.WaitAsync(Bound);
        Assert.Null(alloc.Poller("buildhost4"));

        await File.WriteAllTextAsync(Inventory, Buildhost3 + Buildhost4);
        time.Advance(FleetAllocations.InventoryCheckEvery + TimeSpan.FromSeconds(1));
        await alloc.InventoryChecked.WaitAsync(Bound);

        Assert.NotNull(alloc.Poller("buildhost4"));
    }

    [Fact]
    public async Task AChangedEntry_TakesEffect_AndKeepsItsPoller_WhenReachedTheSameWay()
    {
        using var alloc = NewAllocations(Buildhost3);
        var poller = alloc.Poller("buildhost3");
        Assert.Equal(16, Spec(alloc, "buildhost3")!.HostCores);

        await File.WriteAllTextAsync(Inventory, "machine \"buildhost3\" { ssh \"buildhost3\"; role \"e2e\"; host-cores 32 }\n");
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.Equal(32, Spec(alloc, "buildhost3")!.HostCores);
        Assert.Equal("e2e", Spec(alloc, "buildhost3")!.Role);
        Assert.Same(poller, alloc.Poller("buildhost3"));
    }

    [Fact]
    public async Task AnEntryReachedAnotherWay_GetsANewPoller()
    {
        using var alloc = NewAllocations(Buildhost3);
        var poller = alloc.Poller("buildhost3");

        await File.WriteAllTextAsync(Inventory, "machine \"buildhost3\" { ssh \"admin@buildhost3.lan\"; role \"runner\"; host-cores 16 }\n");
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.NotNull(alloc.Poller("buildhost3"));
        Assert.NotSame(poller, alloc.Poller("buildhost3"));
        Assert.Equal("admin@buildhost3.lan", Spec(alloc, "buildhost3")!.Ssh);
    }

    [Fact]
    public async Task AMachineRemovedFromTheFile_WithNoHolds_Goes()
    {
        using var alloc = NewAllocations(Buildhost3 + Buildhost4);
        Assert.NotNull(alloc.Poller("buildhost4"));

        await File.WriteAllTextAsync(Inventory, Buildhost3);
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.Null(alloc.Poller("buildhost4"));
        Assert.Null(Spec(alloc, "buildhost4"));
        Assert.DoesNotContain(alloc.Snapshot().Machines, m => m.Name == "buildhost4");
        Assert.NotNull(alloc.Poller("buildhost3"));
        Assert.NotNull(alloc.Poller(alloc.LocalMachine));
    }

    [Fact]
    public async Task AMachineRemovedFromTheFile_WithALiveHold_IsKept_UntilTheHoldEnds()
    {
        var launcher = new FleetAllocationRpcTests.FakeLauncher();
        using var alloc = NewAllocations(Buildhost3 + Buildhost4, launcher);
        var poller = alloc.Poller("buildhost4")!;
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(0, Queue, "", false, false),
            "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
            _ => new TmanResult(0, "", "", false, false),
        });
        await poller.PollOnceAsync(CancellationToken.None).WaitAsync(Bound);
        var (hold, error) = alloc.Holds.Start(new ReserveSpec("buildhost4", null, "build", Cores: 2, Reason: "test"));
        Assert.True(hold is not null, error);

        await File.WriteAllTextAsync(Inventory, Buildhost3);
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        // The hold is untouched, and its machine is still polled and shown.
        Assert.False(launcher.Last().Stopped);
        Assert.Equal("waiting", alloc.Holds.Get(hold!.Id)!.State);
        Assert.Same(poller, alloc.Poller("buildhost4"));
        Assert.NotNull(Spec(alloc, "buildhost4"));

        alloc.Holds.Release(hold.Id, "released");
        var deadline = DateTime.UtcNow + Bound;
        while (alloc.Holds.List().Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Empty(alloc.Holds.List());

        await alloc.ReloadInventoryAsync().WaitAsync(Bound);
        Assert.Null(alloc.Poller("buildhost4"));
        Assert.Null(Spec(alloc, "buildhost4"));
    }

    [Fact]
    public async Task AMalformedFile_KeepsTheMachinesLastRead_AndSaysSo()
    {
        using var alloc = NewAllocations(Buildhost3 + Buildhost4);

        await File.WriteAllTextAsync(Inventory, "machine \"buildhost3\" { ssh \"buildhost3\"\n");   // unclosed brace
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.NotNull(alloc.Poller("buildhost3"));
        Assert.NotNull(alloc.Poller("buildhost4"));
        Assert.NotNull(Spec(alloc, "buildhost4"));
        Assert.Contains("last read", alloc.Snapshot().InventoryProblem);

        // Fixed: read again, and the problem goes.
        await File.WriteAllTextAsync(Inventory, Buildhost3);
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);
        Assert.Null(alloc.Poller("buildhost4"));
        Assert.Null(alloc.Snapshot().InventoryProblem);
    }

    [Fact]
    public async Task AFileThatIsGone_KeepsTheMachinesLastRead()
    {
        using var alloc = NewAllocations(Buildhost3 + Buildhost4);

        File.Delete(Inventory);
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);

        Assert.NotNull(alloc.Poller("buildhost4"));
        Assert.Contains("gone", alloc.Snapshot().InventoryProblem);
    }

    [Fact]
    public async Task ThisHost_NamedInTheFile_KeepsEveryOldNameAsAnAlias_AcrossReloads()
    {
        using var alloc = NewAllocations(Buildhost3);
        Assert.Equal("testbox", alloc.LocalMachine);

        await File.WriteAllTextAsync(Inventory, Buildhost3 + "machine \"hub\" { local #true }\n");
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);
        Assert.Equal("hub", alloc.LocalMachine);
        Assert.Same(alloc.Poller("hub"), alloc.Poller("testbox"));

        await File.WriteAllTextAsync(Inventory, Buildhost3 + "machine \"hub2\" { local #true }\n");
        await alloc.ReloadInventoryAsync().WaitAsync(Bound);
        Assert.Equal("hub2", alloc.LocalMachine);
        Assert.Same(alloc.Poller("hub2"), alloc.Poller("testbox"));
        Assert.Same(alloc.Poller("hub2"), alloc.Poller("hub"));
        Assert.DoesNotContain(alloc.Machines, m => m.Name == "hub");
        Assert.NotNull(alloc.Poller("buildhost3"));
    }
}
