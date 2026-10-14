using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The default session manager is what an id-less request (<c>sm:exec</c>, <c>sm:cancel</c>, the
/// <c>process:*</c> family) is routed to. It used to be the first manager registered of ANY kind
/// and was never re-elected, so a GUI whose first tab was a WSL or SSH host sent every unnamed
/// request to that host — and once that manager disconnected, to nothing at all.
/// </summary>
public sealed class SessionTransportRegistryTests
{
    [Fact]
    public void Default_IsNeverARemoteManager()
    {
        var registry = new SessionTransportRegistry();

        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        Assert.Null(registry.DefaultSessionManagerId);

        registry.Register("sm-local", new LocalTransportConfig());
        Assert.Equal("sm-local", registry.DefaultSessionManagerId);
    }

    [Fact]
    public void Default_IsReElectedFromTheRemainingLocalManagers_WhenItUnregisters()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-a", new LocalTransportConfig());
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        registry.Register("sm-b", new LocalTransportConfig());

        registry.Unregister("sm-a");

        Assert.Equal("sm-b", registry.DefaultSessionManagerId);
    }

    [Fact]
    public void Default_IsNull_WhenNoLocalManagerRemains()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-a", new LocalTransportConfig());
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });

        registry.Unregister("sm-a");

        Assert.Null(registry.DefaultSessionManagerId);
    }

    [Fact]
    public void Default_FollowsAManagerReRegisteredAsRemote()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-a", new LocalTransportConfig());

        // Same id, now a remote host: it can no longer be the default.
        registry.Register("sm-a", new WslTransportConfig { Distro = "Ubuntu" });

        Assert.Null(registry.DefaultSessionManagerId);
    }
}
