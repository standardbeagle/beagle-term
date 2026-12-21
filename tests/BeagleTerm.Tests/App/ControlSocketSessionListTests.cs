using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>bt sessions</c> / <c>bt status</c> listed the GUI's in-process companion runspaces — local
/// tabs only, each with a cwd that never moved, since no command ran on them. With the companion
/// gone they list what the GUI actually routes: every registered session, local and remote.
/// </summary>
public sealed class ControlSocketSessionListTests
{
    [Fact]
    public async Task SessionList_IsTheRegisteredSessions_AndBuildsNoGuiRunspace()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        container.LocalBridgeManager.BridgeFactory = _ =>
            Task.FromResult<ISessionBridge?>(new CreateSessionDispatchTests.ScriptedBridge());
        Assert.True(await container.LocalBridgeManager.TryInitializeAsync());
        container.SessionContextManager.RegisterLocalBridgeSession("tab-1", "sm-1");
        container.SessionContextManager.RegisterBridgeSession("wsl-sm", new WslTransportConfig { Distro = "Ubuntu" });

        var sender = new MessageSender(new CreateSessionDispatchTests.RecordingTransport(), new JsonSerializerOptions());
        new ControlSocketHandler(container, sender).Wire();

        var sessions = container.ControlSocket!.SessionListHandler!();

        Assert.Equal(["tab-1", "wsl-sm"], sessions.Select(s => s.Id).Order().ToArray());
        Assert.Contains(sessions, s => s.Id == "tab-1" && s.Name == "local");
        Assert.Empty(sm.ListSessions());
    }
}
