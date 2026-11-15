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

    // ── Supersession: which ids a reconnect replaced ────────────────────────────

    private static WslTransportConfig Ubuntu => new() { Distro = "Ubuntu" };

    [Fact]
    public void Supersession_ADifferentDaemonOnTheSameHost_RetiresTheOldId()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-old", Ubuntu, "key", "daemon-1");
        registry.Register("sm-new", Ubuntu, "key", "daemon-2");

        var (retired, suspects) = registry.Supersession("sm-new");

        Assert.Equal(["sm-old"], retired);
        Assert.Empty(suspects);
    }

    [Fact]
    public void Supersession_TheSameDaemonAndKey_IsOnlyASuspect()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-old", Ubuntu, "key", "daemon-1");
        registry.Register("sm-new", Ubuntu, "key", "daemon-1");

        var (retired, suspects) = registry.Supersession("sm-new");

        Assert.Empty(retired);
        Assert.Equal(["sm-old"], suspects);
    }

    [Fact]
    public void Supersession_TheSameDaemonUnderAnotherKey_IsNeither()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-other", Ubuntu, "other-key", "daemon-1");
        registry.Register("sm-new", Ubuntu, "key", "daemon-1");

        AssertNeither(registry.Supersession("sm-new"));
    }

    [Fact]
    public void Supersession_AnUnknownInstanceOrAnotherHost_ProvesNothing()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-unknown", Ubuntu, "key", daemonInstanceId: null);
        registry.Register("sm-elsewhere", new WslTransportConfig { Distro = "Debian" }, "key", "daemon-0");
        registry.Register("sm-new", Ubuntu, "key", "daemon-2");

        AssertNeither(registry.Supersession("sm-new"));

        // And a new manager whose own instance is unknown supersedes nothing.
        registry.Register("sm-blind", Ubuntu, "key", daemonInstanceId: null);
        AssertNeither(registry.Supersession("sm-blind"));
    }

    [Fact]
    public void Supersession_ForgetsAnUnregisteredIdsIdentity()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-old", Ubuntu, "key", "daemon-1");
        registry.Register("sm-new", Ubuntu, "key", "daemon-2");
        registry.Unregister("sm-old");

        AssertNeither(registry.Supersession("sm-new"));
        Assert.Equal(1, registry.Count);
    }

    private static void AssertNeither((IReadOnlyList<string> Retired, IReadOnlyList<string> Suspects) s)
    {
        Assert.Empty(s.Retired);
        Assert.Empty(s.Suspects);
    }
}
