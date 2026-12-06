using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The manager half of <see cref="RemoteConnectPolicy.AttachOnly"/>: a one-way latch the web host sets on its
/// process's remote managers before anything can connect, reported through the manager interface so the
/// remote-host watch can refuse a manager that was not restricted. Private manager instances: the singletons
/// are never latched in a test.
/// </summary>
public sealed class RemoteConnectPolicyTests
{
    [Fact]
    public void AManager_IsFull_UntilRestricted_AndTheRestrictionCannotBeUndone()
    {
        using var wsl = new WslConnectionManager();
        using var ssh = new WorkspaceConnectionManager();
        foreach (var manager in new ISessionBridgeManager[] { wsl, ssh })
            Assert.Equal(RemoteConnectPolicy.Full, manager.ConnectPolicy);

        wsl.RestrictToAttachOnly();
        ssh.RestrictToAttachOnly();
        wsl.RestrictToAttachOnly(); // idempotent

        // Read through the interface: a member declared on a derived class would not implement it, and the
        // watch would see the default (Full) and refuse every host.
        foreach (var manager in new ISessionBridgeManager[] { wsl, ssh })
            Assert.Equal(RemoteConnectPolicy.AttachOnly, manager.ConnectPolicy);
    }

    [Fact]
    public void TheInterfaceDefault_IsFull_SoAManagerThatSaysNothingIsNeverTakenForAttachOnly()
    {
        ISessionBridgeManager quiet = new QuietManager();
        Assert.Equal(RemoteConnectPolicy.Full, quiet.ConnectPolicy);
    }

    [Fact]
    public async Task AnAttachOnlyManager_RefusesToReplaceAConnection()
    {
        using var ssh = new WorkspaceConnectionManager();
        ssh.RestrictToAttachOnly();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ssh.ReplaceBridgeAsync(new WorkspaceTransportConfig { Hostname = "devbox" }).WaitAsync(TestTimeouts.Hang));
    }

    private sealed class QuietManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null) => throw new NotSupportedException();
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}
