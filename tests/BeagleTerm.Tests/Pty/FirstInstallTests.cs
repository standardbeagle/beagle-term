using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// How long a yes to the first install on a host holds (<see cref="ISessionBridgeManager.SetInstallAllowed"/>), over the
/// real manager. What a connect does with the answer is in <see cref="RemoteBootstrapSequenceTests"/>.
/// </summary>
public sealed class FirstInstallTests
{
    private static readonly FakeHostConfig Box = new("box");

    /// <summary>A host with no session server: a connect fails until the install is allowed, as the bootstrap does.</summary>
    private static Task Fresh(FakeHostConnection c) => c.MayInstall!()
        ? Task.CompletedTask
        : throw ConnectionFailedException.HostSetupNeeded(HostSetup.FirstInstall(null, 71), null);

    private static Task ConnectAsync(FakeHostManager manager) =>
        manager.GetOrCreateAsync(Box, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task AFreshHost_IsAskedAbout_NotPolled_AndConnectsAfterAYes()
    {
        using var manager = new FakeHostManager { Host = Fresh };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(manager));
        Assert.Equal(HostSetupKind.FirstInstall, ex.Setup!.Kind);
        // The watch would find that the host can run the server, say so, and the window would ask again every minute.
        Assert.False(manager.IsWatchingSetup("box"));

        Assert.True(manager.SetInstallAllowed("box", true));
        await ConnectAsync(manager);
    }

    [Fact]
    public async Task AYes_IsSpentByTheConnectItWasGivenFor()
    {
        FakeHostConnection? last = null;
        using var manager = new FakeHostManager { Host = c => Fresh(last = c) };
        await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(manager));
        manager.SetInstallAllowed("box", true);
        await ConnectAsync(manager);

        Assert.False(last!.MayInstall!()); // the host set up from scratch later is another question
    }

    [Fact]
    public async Task AYes_OutlivesAFailedConnect_AndEndsWhenItIsTakenBackOrTheHostIsLeft()
    {
        FakeHostConnection? last = null;
        var broken = true;
        using var manager = new FakeHostManager { Host = c => { last = c; return broken && c.MayInstall!() ? throw new IOException("upload broke off") : Fresh(c); } };
        await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(manager));

        manager.SetInstallAllowed("box", true);
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(manager));
        Assert.True(last!.MayInstall!());

        manager.SetInstallAllowed("box", false);
        Assert.False(last.MayInstall!());

        manager.SetInstallAllowed("box", true);
        manager.Disconnect("box");
        Assert.False(last.MayInstall!());
    }

    [Fact]
    public async Task AYes_ForAHostThatIsConnected_IsSpentByTheNextConnect()
    {
        FakeHostConnection? last = null;
        using var manager = new FakeHostManager { Host = c => { last = c; return Task.CompletedTask; } };
        await ConnectAsync(manager);

        // A second window still shows the question; its retry gets the connection that is there.
        manager.SetInstallAllowed("box", true);
        await ConnectAsync(manager);
        Assert.False(last!.MayInstall!());
    }

    [Fact]
    public async Task LeavingAReconnect_StopsItsInstall_AndTakesTheYesBack()
    {
        FakeHostConnection? last = null;
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new FakeHostManager { Host = c =>
        {
            last = c;
            if (!c.MayInstall!()) return Fresh(c);
            sending.TrySetResult();
            return Task.Delay(Timeout.Infinite); // the upload; the fake's bootstrap ends it with the attempt's token
        } };
        await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectAsync(manager));
        manager.SetInstallAllowed("box", true);
        Assert.True(manager.ReconnectNow("box"));
        await sending.Task.WaitAsync(TestTimeouts.Hang);

        Assert.False(manager.CancelConnect("box")); // it reaches first connects only
        manager.CancelReconnect("box");
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
        Assert.False(last!.MayInstall!());
        Assert.False(manager.IsPublished("box", last));
    }

    [Fact]
    public void AHostThisManagerNeverServed_HasNoAnswer()
    {
        using var manager = new FakeHostManager();
        Assert.False(manager.SetInstallAllowed("elsewhere", true));
        Assert.Null(manager.PlainTerminal("elsewhere"));
    }

    [Fact]
    public async Task ABackendNobodySitsAt_InstallsWithoutAsking()
    {
        using var manager = new FakeHostManager { Host = Fresh, InstallWithoutAsking = true };
        await ConnectAsync(manager);
    }
}
