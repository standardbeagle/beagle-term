using BeagleTerm.App;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

public class ServiceContainerTests
{
    [Fact]
    public void Constructor_CreatesAllServices()
    {
        using var sessionManager = new SessionManager();
        using var container = new ServiceContainer(sessionManager, TempStore.Create());

        Assert.NotNull(container.BackgroundManager);
        Assert.NotNull(container.PtySessionManager);
        Assert.NotNull(container.CopilotService);
        Assert.NotNull(container.ProcessWatcher);
        Assert.NotNull(container.NotificationService);
        Assert.NotNull(container.PluginService);
        Assert.NotNull(container.ControlSocket);
        Assert.NotNull(container.SessionStore);
        Assert.NotNull(container.SessionContextManager);
        Assert.NotNull(container.ConnectionProfileService);
        Assert.NotNull(container.ViewFileServer);
        Assert.NotNull(container.LocalBridgeManager);
    }

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        using var sessionManager = new SessionManager();
        var container = new ServiceContainer(sessionManager, TempStore.Create());

        var exception = Record.Exception(() => container.Dispose());

        Assert.Null(exception);
    }
}
