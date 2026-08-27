using BeagleTerm.App.Handlers;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The persistence behind port-forward survival. Two records live here: the per-port POLICY
/// (ask/always/never) and the set of ports the user forwarded by hand and never stopped. The
/// tunnel itself is GUI-owned and dies with the process, so these records are the only thing
/// that lets a restart re-establish the user's forwards instead of coming back with none.
/// </summary>
public class ForwardPolicyStoreTests
{
    [Fact]
    public void StartedPorts_RoundTripThroughTheSessionStore()
    {
        using var store = TempStore.Create();
        var policy = new SessionStoreForwardPolicyStore(store);

        Assert.Empty(policy.GetStartedPorts("ssh:host-a"));

        policy.SetStartedPorts("ssh:host-a", [5173, 5280]);

        Assert.Equal(new[] { 5173, 5280 },
            policy.GetStartedPorts("ssh:host-a").OrderBy(p => p));
    }

    [Fact]
    public void StartedPorts_AreScopedPerConnection()
    {
        // Forwarding is per SSH connection; host-b's dev server is not host-a's decision.
        using var store = TempStore.Create();
        var policy = new SessionStoreForwardPolicyStore(store);

        policy.SetStartedPorts("ssh:host-a", [5173]);

        Assert.Empty(policy.GetStartedPorts("ssh:host-b"));
    }

    [Fact]
    public void StartedPorts_CorruptRecordReadsAsEmpty_NotAsACrash()
    {
        using var store = TempStore.Create();
        store.SetUiPreference("forward.started::ssh:host-a", "{not json[");
        var policy = new SessionStoreForwardPolicyStore(store);

        Assert.Empty(policy.GetStartedPorts("ssh:host-a"));
    }

    [Fact]
    public void Policy_RoundTripsAndDefaultsToAsk()
    {
        using var store = TempStore.Create();
        var policy = new SessionStoreForwardPolicyStore(store);

        Assert.Equal(ForwardPolicy.Ask, policy.Get("ssh:host-a", 8080));

        policy.Set("ssh:host-a", 8080, ForwardPolicy.Always);
        policy.Set("ssh:host-a", 9090, ForwardPolicy.Never);

        Assert.Equal(ForwardPolicy.Always, policy.Get("ssh:host-a", 8080));
        Assert.Equal(ForwardPolicy.Never, policy.Get("ssh:host-a", 9090));
    }

    [Fact]
    public void InMemoryStore_HonoursTheSameStartedPortsContract()
    {
        var policy = new InMemoryForwardPolicyStore();

        Assert.Empty(policy.GetStartedPorts("k"));
        policy.SetStartedPorts("k", [3000]);
        Assert.Equal([3000], policy.GetStartedPorts("k"));
        policy.SetStartedPorts("k", []);
        Assert.Empty(policy.GetStartedPorts("k"));
    }
}
