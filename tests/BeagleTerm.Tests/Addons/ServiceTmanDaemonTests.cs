using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Fleet;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// A service started by the daemon itself under a tman that restarts it: the real spawn, and a program in tman's place that
/// writes down how it was called. Serial: <c>BEAGLE_TMAN</c> names that program.
/// </summary>
[Trait("Category", "Integration")]
[Collection("ProcessEnvironment")]
public sealed class ServiceTmanDaemonTests
{
    [Fact]
    public async Task Tman_is_given_the_rule_and_told_to_leave_no_resume_command()
    {
        if (OperatingSystem.IsWindows()) return; // the program in tman's place is a shell script
        using var dir = TestTempDir.Create("service-tman-daemon");
        var tman = Path.Combine(dir.Path, "tman");
        var said = Path.Combine(dir.Path, "said");
        File.WriteAllText(tman, $"#!/bin/sh\nprintf '%s|%s' \"$TMAN_NO_RESUME\" \"$*\" > '{said}.part'\nmv '{said}.part' '{said}'\nexec sleep 600\n");
        File.SetUnixFileMode(tman, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var before = Environment.GetEnvironmentVariable("BEAGLE_TMAN");
        Environment.SetEnvironmentVariable("BEAGLE_TMAN", tman);
        try
        {
            using var alloc = await FleetAllocationRpcTests.NewAllocations(new FleetAllocationRpcTests.FakeLauncher(),
                queueJson: """{"schema":2,"features":["stop-grace","restart","recycle"],"host":{"cores":8,"memMb":16384},"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}""",
                help: "tman run ... --service  a run that never ends\n  --cores N  floor\n  --mem M  floor");
            alloc.Poller(alloc.LocalMachine)!.Run = (_, args, _, _) => Task.FromResult(
                new TmanResult(0, args[0] == "list" ? """{"runs":[]}""" : "", "", false, false));
            await using var server = Daemon.CreateIsolatedForTests();
            server.ProcessHandlerForTests.Allocations = alloc;

            var added = await server.ServicesForTests!.AddAsync(new AddonEntry("lane", "/bin/sh", ["-c", "exec sleep 600"], Restart: RestartRules.Always, Recycle: new RecycleRules(Mem: "1g", Health: "true")), replace: false)
                .WaitAsync(TestTimeouts.Hang);
            Assert.Equal((AddonStates.Running, null), (added.State, added.LastError));

            Assert.True(server.ProcessHandlerForTests.IsTmanRun(added.ProcessId!));

            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (!File.Exists(said))
            {
                Assert.True(DateTime.UtcNow < deadline, "tman was not called");
                await Task.Delay(20);
            }
            var words = File.ReadAllText(said);
            Assert.StartsWith("1|run ", words);
            Assert.Contains("--restart always --stop-grace 10s --recycle-mem 1g --health true -- /bin/sh -c", words);
            server.ProcessHandlerForTests.Allocations = null;
        }
        finally { Environment.SetEnvironmentVariable("BEAGLE_TMAN", before); }
    }
}
