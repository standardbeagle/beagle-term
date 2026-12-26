using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// A terminal on another computer over a live upgrade or a crash: two session servers and a holder over their real pipes, the other
/// computer a stand-in (<see cref="FakeRemoteHost"/> for commands, <see cref="FakeRemoteTarget"/> for the terminal).
/// Models: tests/Statewalk/models/checked/remote-manager-upgrade.kdl, remote-terminal-recovery.kdl.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")] // sets LiveUpgradeFaults.Override
public sealed class RemoteTerminalUpgradeTests : IAsyncLifetime
{
    private const string Uri = "psremote://user@host.example?transport=wsman";
    private const string Key = "remote-upgrade";

    private readonly TestRemoteHolder _holder = new(PsRemoteTransportConfig.ParseUri(Uri));
    private readonly FakeRemoteHost _host = new();
    private readonly string _processId = Guid.NewGuid().ToString("N");
    private readonly List<PtyHostClient> _connections = [];
    private Daemon _donor = null!;
    private Daemon _successor = null!;
    private string _managerId = "";

    public async Task InitializeAsync()
    {
        _donor = Daemon.CreateIsolatedForTests();
        await _donor.StartAsync();
        ReachesTheHost(_donor);
        await using (var client = await DaemonWireClient.ConnectAsync(_donor)) _managerId = await ConnectAsync(client);

        var (server, terminal) = await _holder.OpenAsync();
        Hold(server, terminal, _processId);
        _successor = Daemon.CreateSuccessorForTests(_donor);
        ReachesTheHost(_successor);
    }

    private void Hold(PtyHostClient server, HostPtyConnection terminal, string processId)
    {
        _connections.Add(server);
        server.LeavesWithLast = true;
        var model = new ProcessModel
        {
            Id = processId, SessionManagerId = _managerId, Pid = null, Kind = ProcessKind.Pty, Command = "cmd.exe", Args = [], Name = "cmd.exe",
            Cols = 80, Rows = 24, StartedAt = DateTime.UtcNow,
        };
        _donor.ProcessHandlerForTests.AdoptHandedOver(
            new ManagedProcess(model, terminal, _donor.ProcessHandlerForTests.OnProcessExited),
            new HandedProcess { Id = processId, SessionManagerId = _managerId, Pid = 0, MasterFd = -1, Command = "cmd.exe" });
    }

    public async Task DisposeAsync()
    {
        await _donor.DisposeAsync();
        await _successor.DisposeAsync();
        foreach (var connection in _connections) await connection.DisposeAsync();
        await _holder.DisposeAsync();
    }

    private void ReachesTheHost(Daemon server)
    {
        var handler = server.HandlerForTests<SmRpcHandler>();
        handler.OpenRemote = (config, credential, name, id, ct) => PsRemoteChannel.OpenAsync(config, credential, name, id, _host.Dialer, ct);
        handler.RemoteDialer = _host.Dialer;
    }

    private static async Task<string> ConnectAsync(DaemonWireClient client) =>
        LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "psremote", connectionUri = Uri, sessionKey = Key }), "sm.connect")
            .GetProperty("sessionManagerId").GetString()!;

    private async Task<Daemon.UpgradeOutcome> UpgradeAsync(string? fault = null)
    {
        Task? adoption = null;
        LiveUpgradeFaults.Override = fault;
        try
        {
            var outcome = await _donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(_successor, path); return 0; }, CancellationToken.None);
            if (outcome.Upgraded) await adoption!.WaitAsync(TestTimeouts.Hang);
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));
            return outcome;
        }
        finally { LiveUpgradeFaults.Override = null; }
    }

    private async Task AttachAsync(DaemonWireClient client) => LiveUpgradeTests.Result(
        await client.RequestAsync("process.attach", new { processId = _processId, cols = 80, rows = 24, takeover = (string?)null }), "process.attach");

    private Task ShowsAsync(DaemonWireClient client, string text) =>
        LiveUpgradeTests.WaitForOutputAsync(client, _processId, s => s.Contains(text, StringComparison.Ordinal), text);

    private async Task TypeAsync(DaemonWireClient client, string keys) => LiveUpgradeTests.Result(
        await client.RequestAsync("process.input", new { processId = _processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)) }), "process.input");

    private static Task Until(Func<bool> what) => EventWaiters.WaitForConditionAsync(what, TestTimeouts.Hang);

    [Fact]
    public async Task TheTerminalGoesOn_ItsSessionWaits_AndIsConnectedAgain()
    {
        await using (var before = await DaemonWireClient.ConnectAsync(_donor))
        {
            await AttachAsync(before);
            _holder.Target.Write("one-");
            await ShowsAsync(before, "one-");
        }

        var outcome = await UpgradeAsync();
        Assert.True(outcome.Upgraded, $"{outcome.Stage}: {outcome.Reason}");
        _holder.Target.Write("two");
        await _donor.DisposeAsync(); // ends nothing

        await using var client = await DaemonWireClient.ConnectAsync(_successor);
        await AttachAsync(client);
        await ShowsAsync(client, "one-");
        await ShowsAsync(client, "two");
        await TypeAsync(client, "k");
        await Until(() => _holder.Target.Only.Typed.ToString() == "k");
        Assert.Equal((1, 1), (_holder.Target.Starts, _holder.Target.Opened));

        await Until(() => _successor.SessionManagersForTests.ContainsKey(_managerId));
        var manager = _successor.SessionManagersForTests[_managerId];
        Assert.Equal((ConnectionKind.PsRemote, "host.example"), (manager.ConnectionKind, manager.WaitingFor));
        Assert.Equal(1, _host.Dials);
        Assert.Equal(_managerId, await ConnectAsync(client));
        Assert.Null(manager.WaitingFor);
        Assert.Contains(_processId, LiveUpgradeTests.Result(
            await client.RequestAsync("process.list", new { sessionManagerId = _managerId }), "process.list").GetRawText());

        // Closed by the user: its program ends, and then its holder, which no server keeps any more.
        LiveUpgradeTests.Result(await client.RequestAsync("process.kill", new { processId = _processId }), "process.kill");
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>An older successor makes a session of this computer of the remote one: a command typed for the other computer would run here.</summary>
    [Fact]
    public async Task AnOlderSuccessor_IsRefused_AndTheTerminalStays()
    {
        var outcome = await UpgradeAsync("adopter-before-remote-managers");
        Assert.Equal((false, "format"), (outcome.Upgraded, outcome.Stage));

        await using var client = await DaemonWireClient.ConnectAsync(_donor);
        await AttachAsync(client);
        _holder.Target.Write("still-here");
        await ShowsAsync(client, "still-here");
        await TypeAsync(client, "k");
        await Until(() => _holder.Target.Only.Typed.ToString() == "k");
        Assert.Null(_donor.SessionManagersForTests[_managerId].WaitingFor);
    }

    /// <summary>
    /// The donor names no session for the terminal: none is made up on this computer, and the terminal still counts as one of another
    /// computer when this server hands it on.
    /// </summary>
    [Fact]
    public async Task ATerminalWhoseSessionWasNotHanded_GetsNoneOfThisComputer()
    {
        Assert.True((await UpgradeAsync("donor-without-managers")).Upgraded);
        await _donor.DisposeAsync();

        Assert.Empty(_successor.ManagersToHand([_managerId]));
        // Nor is a path of the other computer opened on this one.
        Assert.Contains("another computer", _successor.HostWorkRefusalOf(_managerId));
        await using (var client = await DaemonWireClient.ConnectAsync(_successor))
        {
            await AttachAsync(client);
            _holder.Target.Write("goes-on");
            await ShowsAsync(client, "goes-on");
        }

        (_donor, _successor) = (_successor, Daemon.CreateSuccessorForTests(_successor));
        var outcome = await UpgradeAsync("adopter-before-remote-managers");
        Assert.Equal((false, "format"), (outcome.Upgraded, outcome.Stage));

        // No session sweeps it once it has ended: closed, its holder ends all the same.
        await using var last = await DaemonWireClient.ConnectAsync(_donor);
        LiveUpgradeTests.Result(await last.RequestAsync("process.kill", new { processId = _processId }), "process.kill");
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>The donor goes as a killed process does; the successor starts beside the holders that still run.</summary>
    private async Task CrashAsync(bool noted = true, Func<string[]>? alsoRuns = null, params TestRemoteHolder[] others)
    {
        if (noted) await _donor.WriteCrashNotesAsync();
        await _donor.CrashForTestsAsync();
        _donor.KeepStateRootOnDisposeForTests = true;
        await _donor.DisposeAsync();
        _successor.CrashRecovery = _successor.TakesCrashLeftovers = true;
        _successor.RemoteHolders = () => [.. others.Prepend(_holder).Where(h => !h.Running.IsCompleted).Select(h => h.Pipe), .. alsoRuns?.Invoke() ?? []];
        await _successor.StartAsync().WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task ACrash_LeavesTheTerminalRunning_AndTheNextServerTakesItOver()
    {
        await using (var before = await DaemonWireClient.ConnectAsync(_donor))
        {
            await AttachAsync(before);
            _holder.Target.Write("one-");
            await ShowsAsync(before, "one-");
        }

        await CrashAsync();
        await using var client = await DaemonWireClient.ConnectAsync(_successor);
        await AttachAsync(client);
        await ShowsAsync(client, "one-");
        _holder.Target.Write("two");
        await ShowsAsync(client, "two");
        await TypeAsync(client, "k");
        await Until(() => _holder.Target.Only.Typed.ToString() == "k");
        Assert.Equal((1, 1), (_holder.Target.Starts, _holder.Target.Opened));

        // Nobody signs in for the user: the session waits.
        await Until(() => _successor.SessionManagersForTests.ContainsKey(_managerId));
        Assert.Equal((ConnectionKind.PsRemote, "host.example"),
            (_successor.SessionManagersForTests[_managerId].ConnectionKind, _successor.SessionManagersForTests[_managerId].WaitingFor));
        Assert.Equal(1, _host.Dials);

        LiveUpgradeTests.Result(await client.RequestAsync("process.kill", new { processId = _processId }), "process.kill");
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>Nothing says whose it is. Left alone it would run on the other computer for ever.</summary>
    [Fact]
    public async Task ATerminalWithNoNote_IsEnded_AndItsHolderWithIt()
    {
        await CrashAsync(noted: false);
        await _holder.Running.WaitAsync(TestTimeouts.Hang);
        Assert.Empty(_successor.LeftRunning.StillRunning);
        Assert.False(_successor.LeftRunning.Any);
    }

    /// <summary>
    /// A holder that runs and can't be reached at all: what it has may be any terminal of another computer, and none of this one.
    /// </summary>
    [Fact]
    public async Task AHolderThatCannotBeReached_MakesOnlyRemoteTerminalsUnsure()
    {
        var gone = false;
        await CrashAsync(alsoRuns: () => Volatile.Read(ref gone) ? [] : [_holder.Pipe + "-x"]);
        Assert.Equal((false, true), (_successor.LeftRunning.Unnamed, _successor.LeftRunning.UnnamedRemote));
        await using var client = await DaemonWireClient.ConnectAsync(_successor);
        var said = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = "sm-of-before" }), "sm.reconcile").GetProperty("stillRunning");
        Assert.Equal((false, true), (said.GetProperty("unnamed").GetBoolean(), said.GetProperty("unnamedRemote").GetBoolean()));
        // Asked by its id alone, it may be one of them.
        Assert.Contains("may still be running", (await client.RequestAsync("process.attach", new { processId = "p-of-before" })).GetRawText());

        Volatile.Write(ref gone, true);
        await Until(() => !_successor.LeftRunning.Any);
        Assert.Contains("not found", (await client.RequestAsync("process.attach", new { processId = "p-of-before" })).GetRawText());
    }

    /// <summary>
    /// Nor does it hold an upgrade up. The next server is handed nothing of it, and says from its start that there may be more on
    /// another computer, until it has asked the holder itself.
    /// </summary>
    [Fact]
    public async Task AHolderThatCannotBeReached_DoesNotHoldAnUpgradeUp_AndTheNextServerAsksIt()
    {
        var gone = false;
        await CrashAsync(alsoRuns: () => Volatile.Read(ref gone) ? [] : [_holder.Pipe + "-x"]);
        await Until(() => _successor.SessionManagersForTests.ContainsKey(_managerId));

        var holders = _successor.RemoteHolders;
        (_donor, _successor) = (_successor, Daemon.CreateSuccessorForTests(_successor));
        ReachesTheHost(_successor);
        (_successor.CrashRecovery, _successor.RemoteHolders, _successor.HostScanDelay) = (true, holders, TimeSpan.FromMilliseconds(200));
        var outcome = await UpgradeAsync();
        Assert.True(outcome.Upgraded, $"{outcome.Stage}: {outcome.Reason}");
        Assert.Equal((false, true), (_successor.LeftRunning.Unnamed, _successor.LeftRunning.UnnamedRemote));

        Volatile.Write(ref gone, true);
        await Until(() => !_successor.LeftRunning.Any);
        await using var client = await DaemonWireClient.ConnectAsync(_successor);
        await AttachAsync(client);
        _holder.Target.Write("goes-on");
        await ShowsAsync(client, "goes-on");
    }

    /// <summary>A holder that has gone silent is found out while everything runs: no successor is started, and nothing is frozen.</summary>
    [Fact]
    public async Task AHolderThatWentSilent_RefusesTheUpgradeBeforeItBegins()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = _connections[0];
        holder.ReadsHeldForTests = gate.Task;
        try
        {
            var outcome = await _donor.UpgradeAsync(_ => throw new InvalidOperationException("no successor may be started"), CancellationToken.None);
            Assert.Equal((false, "preflight"), (outcome.Upgraded, outcome.Stage));
            Assert.Contains("does not answer", outcome.Reason);
        }
        finally
        {
            holder.ReadsHeldForTests = null;
            gate.SetResult();
        }
        await using var client = await DaemonWireClient.ConnectAsync(_donor);
        await AttachAsync(client);
        _holder.Target.Write("still-here");
        await ShowsAsync(client, "still-here");
    }

    /// <summary>Each holder counts its terminals from its own start: one that answers says nothing about the same number elsewhere.</summary>
    [Fact]
    public async Task OfTwoHolders_TheOneThatDoesNotAnswer_IsSaidToRun_AndIsTakenOverLater()
    {
        await using var other = new TestRemoteHolder(PsRemoteTransportConfig.ParseUri("psremote://user@other.example?transport=wsman"));
        var (server, terminal) = await other.OpenAsync();
        var second = Guid.NewGuid().ToString("N");
        Hold(server, terminal, second);
        var silent = true;
        _successor.UnansweredForTests = id => id == second && Volatile.Read(ref silent);

        await CrashAsync(others: [other]);
        Assert.Equal(second, Assert.Single(_successor.LeftRunning.StillRunning));
        Assert.Equal(second, Assert.Single(_successor.LeftRunning.Remote));
        await using var client = await DaemonWireClient.ConnectAsync(_successor);
        await AttachAsync(client);
        Assert.Contains("Still running", (await client.RequestAsync("process.attach", new { processId = second })).GetRawText());
        Assert.False(other.Running.IsCompleted);

        Volatile.Write(ref silent, false);
        await Until(() => !_successor.LeftRunning.Any);
        LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId = second }), "process.attach");
        Assert.Equal((1, 1), (_holder.Target.Starts, other.Target.Starts));
        LiveUpgradeTests.Result(await client.RequestAsync("process.kill", new { processId = second }), "process.kill");
        await other.Running.WaitAsync(TestTimeouts.Hang);
        Assert.False(_holder.Running.IsCompleted);
    }

    /// <summary>That the holders can't be looked up says nothing of what runs in them: it is no answer, and they are looked for again.</summary>
    [Fact]
    public async Task HoldersThatCanNotBeLookedUp_MayRun_AndAreLookedForAgain()
    {
        var fails = true;
        _successor.HostScanDelay = TimeSpan.FromMilliseconds(100);
        await CrashAsync(alsoRuns: () => Volatile.Read(ref fails) ? throw new IOException("busy") : []);
        Assert.True(_successor.LeftRunning.UnnamedRemote);
        Assert.DoesNotContain(_successor.ProcessHandlerForTests.LiveProcesses(), p => p.Id == _processId);

        Volatile.Write(ref fails, false);
        await Until(() => _successor.ProcessHandlerForTests.LiveProcesses().Any(p => p.Id == _processId));
        await Until(() => !_successor.LeftRunning.UnnamedRemote);
    }
}
