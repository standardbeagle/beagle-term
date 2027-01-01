using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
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

    /// <summary>
    /// A file that came now, and the daemon's clock 45 days on. Never a new file with its times set back: a virus scanner reads
    /// each new file once, within some 50 ms (measured with Windows Defender), and that read makes its access time now again.
    /// </summary>
    private static async Task<(string File, FakeTimeProvider Clock)> FileOf45DaysAgoAsync(Daemon server)
    {
        var dir = Directory.CreateDirectory(Path.Combine(server.IsolatedStateRootForTests!, "pasted-files", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-abcdef01")).FullName;
        var file = Path.Combine(dir, "report.pdf");
        await File.WriteAllBytesAsync(file, [1]);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(45));
        server.PasteForTests.UseClockForTests(clock);
        return (file, clock);
    }

    /// <summary>The server's own look: nobody attaches anything, and the agent has not read its file for 45 days.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSweepKeepsAndMarksWhatARunningTerminalMayHave_AndClearsTheRest(bool runs)
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
        using var terminal = Terminal(DateTime.UtcNow.AddDays(-1));
        var (file, clock) = await FileOf45DaysAgoAsync(server);
        if (runs) server.ProcessHandlerForTests.SeedProcessForTest(terminal);

        server.Sweep();

        Assert.Equal(runs, File.Exists(file));
        if (!runs) return;
        if (!Marked())
        {
            // The scanner's one read can come after the mark. The next day's look marks the file again.
            clock.Advance(PasteRpcHandler.SweepEvery);
            server.Sweep();
        }
        Assert.True(Marked(), $"last access {File.GetLastAccessTimeUtc(file):O}, the daemon's clock {clock.GetUtcNow():O}");

        bool Marked() => (clock.GetUtcNow().UtcDateTime - File.GetLastAccessTimeUtc(file)).Duration() < TimeSpan.FromHours(1);
    }

    [Theory]
    [InlineData("addon:x", false)]
    [InlineData("service:x", false)]
    [InlineData("service-outside:x", true)]
    [InlineData("mine", true)]
    public async Task WhatTheDaemonKeepsRunningItself_IsNoAgent(string tag, bool counts)
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
        var old = DateTime.UtcNow.AddDays(-40);
        using var terminal = Terminal(old);
        server.ProcessHandlerForTests.SeedProcessForTest(terminal);
        server.ProcessHandlerForTests.SetInitialTags(terminal, [tag]);
        Assert.Equal(counts ? old : (DateTime?)null, server.OldestProgram());
    }

    [Fact]
    public async Task AServerThatDoesNotHaveItsTerminalsYet_DoesNotSayThatNoneRuns()
    {
        await using var donor = Daemon.CreateIsolatedForTests();
        await using var successor = Daemon.CreateSuccessorForTests(donor);
        Assert.Equal(DateTime.MinValue, successor.OldestProgram());

        // Nor does its sweep look yet: it would mark every file as used, after each upgrade again.
        var (file, clock) = await FileOf45DaysAgoAsync(successor);
        successor.Sweep();
        Assert.True(File.GetLastAccessTimeUtc(file) < clock.GetUtcNow().UtcDateTime.AddDays(-44));
    }

    /// <summary>A terminal of the older kind (<c>session.create</c>) is as old after an upgrade as it was before.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)] // the donor had it from a server too old to say when it was started, and says so too
    public async Task AnUpgradeMakesNoTerminalYounger(bool startUnknown)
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
            if (startUnknown) Assert.Single(donor.SessionHandlerForTests.HandoverCandidates()).StartUnknown = true;
            var began = donor.OldestProgram();
            Assert.NotNull(began);
            Assert.Equal(startUnknown, began == DateTime.MinValue);

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await successor.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);

            Assert.Equal(began, successor.OldestProgram());
            Assert.Equal(startUnknown, Assert.Single(successor.SessionHandlerForTests.HandoverCandidates()).StartUnknown);
            // It has no terminal any more, and must not take that for "none runs".
            Assert.Equal(DateTime.MinValue, donor.OldestProgram());
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }
}
