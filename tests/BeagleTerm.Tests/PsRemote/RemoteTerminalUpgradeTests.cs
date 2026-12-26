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
/// A terminal on another computer over a live upgrade: two session servers and a holder over their real pipes, the other
/// computer a stand-in (<see cref="FakeRemoteHost"/> for commands, <see cref="FakeRemoteTarget"/> for the terminal).
/// Model: tests/Statewalk/models/checked/remote-manager-upgrade.kdl.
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
        _connections.Add(server);
        server.LeavesWithLast = true;
        var model = new ProcessModel
        {
            Id = _processId, SessionManagerId = _managerId, Pid = null, Kind = ProcessKind.Pty, Command = "cmd.exe", Args = [], Name = "cmd.exe",
            Cols = 80, Rows = 24, StartedAt = DateTime.UtcNow,
        };
        _donor.ProcessHandlerForTests.AdoptHandedOver(
            new ManagedProcess(model, terminal, _donor.ProcessHandlerForTests.OnProcessExited),
            new HandedProcess { Id = _processId, SessionManagerId = _managerId, Pid = 0, MasterFd = -1, Command = "cmd.exe" });
        _successor = Daemon.CreateSuccessorForTests(_donor);
        ReachesTheHost(_successor);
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
        await using (var client = await DaemonWireClient.ConnectAsync(_successor))
        {
            await AttachAsync(client);
            _holder.Target.Write("goes-on");
            await ShowsAsync(client, "goes-on");
        }

        (_donor, _successor) = (_successor, Daemon.CreateSuccessorForTests(_successor));
        var outcome = await UpgradeAsync("adopter-before-remote-managers");
        Assert.Equal((false, "format"), (outcome.Upgraded, outcome.Stage));
    }
}
