using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Since when the oldest program on a host runs: attached files stay as long as one may have been given them
/// (docs/design/file-transfer.md, section 3). A program that is missed here loses its files.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class OldestProgramTests
{
    private static ManagedProcess Terminal(DateTime startedAt) => new(new ProcessModel
    {
        Id = "p-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
        StartedAt = startedAt, Cols = 80, Rows = 24,
    }, new HandoverTurnTests.SilentPty(), onExited: null) { ProcessTable = () => [] };

    [Fact]
    public async Task ItIsTheOldestOfTheTerminalsAndChatsThatRun_AndNoneWhenNoneRuns()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Null(server.OldestProgram());

        var before = DateTime.UtcNow;
        server.SeedChatForTests("chat-" + Guid.NewGuid().ToString("N"));
        Assert.InRange(server.OldestProgram()!.Value, before, DateTime.UtcNow);

        var old = DateTime.UtcNow.AddDays(-40);
        using var terminal = Terminal(old);
        using var newer = Terminal(old.AddDays(1));
        server.ProcessHandlerForTests.SeedProcessForTest(newer);
        server.ProcessHandlerForTests.SeedProcessForTest(terminal);
        Assert.Equal(old, server.OldestProgram());
    }

    [Fact]
    public async Task AServerThatDoesNotHaveItsTerminalsYet_DoesNotSayThatNoneRuns()
    {
        await using var donor = Daemon.CreateIsolatedForTests();
        await using var successor = Daemon.CreateSuccessorForTests(donor);
        Assert.Equal(DateTime.MinValue, successor.OldestProgram());
    }

    /// <summary>A terminal of the older kind (<c>session.create</c>) is as old after an upgrade as it was before.</summary>
    [SkippableFact]
    public async Task AnUpgradeMakesNoTerminalYounger()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            await using (var window = await DaemonWireClient.ConnectAsync(donor))
                LiveUpgradeTests.Result(await window.RequestAsync("session.create", new { command = "cat", cwd = "/", cols = 80, rows = 24 }), "session.create");
            await donor.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
            var began = donor.OldestProgram();
            Assert.NotNull(began);
            Assert.NotEqual(DateTime.MinValue, began);

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await successor.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);

            Assert.Equal(began, successor.OldestProgram());
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }
}
