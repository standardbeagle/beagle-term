using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// Which backlog agents count right after another session server took over (docs/design/backlog/DESIGN.md §5.2). Two daemons over one
/// state root and a real hand-over, as in <see cref="LiveUpgradeTests"/>. Every restart in between: statewalk model <c>backlog-slot</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class BacklogRestartSlotTests
{
    [SkippableFact]
    public async Task After_a_restart_only_the_agent_that_works_counts()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        using var temp = TestTempDir.Create("backlog-restart");
        // Named as the agent: that is what a terminal's hooks are taken from.
        var claude = Path.Combine(temp.Path, "claude");
        File.WriteAllText(claude, "#!/bin/bash\nexec sleep 600\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var donor = Daemon.CreateIsolatedForTests();
        Daemon? successor = null;
        // They came to rest twenty minutes ago; the backlog's own clock is the real one.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-20));
        donor.ProcessHandlerForTests.ActivityClock = clock;
        donor.ProcessHandlerForTests.HostCpuOverride = _ => TimeSpan.Zero;
        await donor.StartAsync();
        try
        {
            string waits, asks, works;
            await using (var client = await DaemonWireClient.ConnectAsync(donor))
            {
                var sm = Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString()!;
                async Task<string> AgentAsync(string hook, string state, object? background)
                {
                    var spawned = Result(await client.RequestAsync("process.spawn", new { sessionManagerId = sm, command = claude, args = Array.Empty<string>(), cols = 80, rows = 24, cwd = temp.Path }));
                    var id = spawned.GetProperty("processId").GetString()!;
                    Result(await client.RequestAsync("process.reportActivity", new
                    {
                        processId = id, callerToken = ProcessTokens.TokenOf(id), hook = ClaudeHookScope.Agent, @event = hook, state,
                        lifecycle = "hook:" + hook, at = clock.GetUtcNow().ToUnixTimeMilliseconds(), background,
                    }));
                    Result(await client.RequestAsync("process.detach", new { processId = id }));
                    return id;
                }
                waits = await AgentAsync("Stop", ActivityClassifier.Idle, new
                {
                    tasks = new[] { new { id = "b1", type = "shell", status = "running", description = "suite" } }, wakeups = 0, said = "The suite runs elsewhere.",
                });
                asks = await AgentAsync("Stop", ActivityClassifier.Idle, new { tasks = Array.Empty<object>(), wakeups = 0, said = "Which one should I merge?" });
                works = await AgentAsync("UserPromptSubmit", ActivityClassifier.Working, null);
            }

            var backlog = donor.BacklogForTests;
            string[] agents = [waits, asks, works];
            foreach (var id in agents) donor.ProcessHandlerForTests.BacklogFactsOf(id); // the first look, twenty minutes ago
            var rested = clock.GetUtcNow().UtcDateTime;
            clock.SetUtcNow(DateTimeOffset.UtcNow);
            backlog.Store.Put([.. agents.Select(id => new BacklogItem
            {
                Id = "bl_" + id, Project = "folder:/" + id, ProjectName = id, Title = id, Prompt = "do it", Agent = BacklogAgents.Claude,
                State = BacklogStates.Running, ProcessId = id, DaemonInstanceId = Daemon.InstanceId, StartedAt = rested,
            })]);
            backlog.Store.SetSlots([Rest(waits, asks: false), Rest(asks, asks: true)]);
            RestingAgent Rest(string id, bool asks) => new("bl_" + id, id, Daemon.InstanceId, new BacklogSlot(BacklogSlotKind.Waiting, "it waits", rested, rested, Finished: false, Asks: asks));
            await UntilAsync(() => Counted(donor, agents) == works, () => "before the restart: " + Counted(donor, agents));

            successor = Daemon.CreateSuccessorForTests(donor);
            successor.ProcessHandlerForTests.HostCpuOverride = _ => TimeSpan.Zero;
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);

            Assert.Equal(works, Counted(successor, agents)); // from what the donor kept
            Assert.Equal(1, successor.BacklogForTests.RunningCount);
            await successor.BacklogForTests.TickAsync(CancellationToken.None);
            Assert.Equal(works, Counted(successor, agents)); // and from what it saw itself

            await using var after = await DaemonWireClient.ConnectAsync(successor);
            foreach (var id in agents) await after.RequestAsync("process.kill", new { processId = id });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    private static string Counted(Daemon daemon, IEnumerable<string> agents)
    {
        var backlog = daemon.BacklogForTests;
        return string.Join(",", agents.Where(id => backlog.SlotOf(backlog.Store.Get("bl_" + id)!) is not { Free: true }));
    }

    private static JsonElement Result(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.ToString());
        return result.Clone();
    }

    private static async Task UntilAsync(Func<bool> done, Func<string> what)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, what());
            await Task.Delay(50);
        }
    }
}
