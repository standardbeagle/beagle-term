using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// An SSH alias keeps the identity and the route its <c>Host</c> block gave it (production-readiness
/// R1/R2). Two aliases whose effective ports differ only in a <c>Match</c> block parsed to the same
/// key and shared the first one's connection; and the connect, handed the alias's resolved HostName,
/// never applied the alias's <c>ProxyJump</c>, so the bastion was bypassed.
/// </summary>
[Collection("ProcessEnvironment")]
public class SshAliasRouteTests
{
    [Fact]
    public void AliasesThatResolveToTheSameAddressKeepDistinctConnectionKeys()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-alias-key-").FullName;
        try
        {
            var cfg = Path.Combine(dir, "config");
            File.WriteAllText(cfg,
                "Host alpha beta\n  HostName 127.0.0.1\n  User audit\n" +
                "Match originalhost alpha\n  Port 2201\nMatch originalhost beta\n  Port 2202\n");

            var alpha = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://alpha", cfg));
            var beta = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://beta", cfg));

            Assert.NotEqual(alpha.ConnectionKey, beta.ConnectionKey);
            Assert.Equal("audit@alpha:22", alpha.ConnectionKey);

            // The URI names the alias, so a restore reparses to the same identity and route.
            var again = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(alpha.Uri, cfg));
            Assert.Equal(alpha.ConnectionKey, again.ConnectionKey);
            Assert.Equal("alpha", again.HostAlias);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ProxyJumpHopsAreResolvedThroughTheConfigAndNoneMeansNoJump()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-jump-resolve-").FullName;
        try
        {
            var cfg = Path.Combine(dir, "config");
            File.WriteAllText(cfg,
                "Host bastion\n  HostName 10.0.0.9\n  Port 2222\n  User jumper\nHost other\n  HostName 10.0.0.10\n");

            Assert.Equal("jumper@10.0.0.9:2222", SshSettingsBuilder.ResolveProxyJump("bastion", cfg));
            Assert.Equal("me@10.0.0.9:2200", SshSettingsBuilder.ResolveProxyJump("me@bastion:2200", cfg));
            Assert.Equal("jumper@10.0.0.9:2222,10.0.0.10", SshSettingsBuilder.ResolveProxyJump("bastion, other", cfg));
            Assert.Equal("unknown.example.com", SshSettingsBuilder.ResolveProxyJump("unknown.example.com", cfg));
            Assert.Null(SshSettingsBuilder.ResolveProxyJump("none", cfg));
            Assert.Null(SshSettingsBuilder.ResolveProxyJump(null, cfg));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AHostGivenDirectlyKeepsItsHostKey()
    {
        var config = Assert.IsType<WorkspaceTransportConfig>(
            TransportConfig.Parse("workspace://me@box.example.com:2200", Path.Combine(Path.GetTempPath(), "no-such-ssh-config")));
        Assert.Equal("me@box.example.com:2200", config.ConnectionKey);
    }

    [Fact]
    public async Task AnAliasScopedProxyJumpIsHonouredAndTheTargetIsNotContactedDirectly()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-alias-jump-").FullName;
        var prior = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable);
        using var target = new TcpListener(IPAddress.Loopback, 0);
        using var jump = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        jump.Start();
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        var jumpPort = ((IPEndPoint)jump.LocalEndpoint).Port;
        try
        {
            var cfg = Path.Combine(dir, "config");
            File.WriteAllText(cfg,
                $"Host audit-target\n  HostName 127.0.0.1\n  Port {targetPort}\n  User audit\n  ProxyJump audit-jump\n" +
                $"Host audit-jump\n  HostName 127.0.0.1\n  Port {jumpPort}\n  User audit\n");
            Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, cfg);
            var config = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://audit-target", cfg));
            Assert.Equal("audit-jump", config.ProxyJump);

            using var bound = TestTimeouts.HangToken();
            using var client = await SshSettingsBuilder.CreateClientAsync(config, null, bound.Token);
            var connecting = client.ConnectAsync(bound.Token);

            var accepting = jump.AcceptTcpClientAsync(bound.Token).AsTask();
            if (await Task.WhenAny(accepting, connecting) == connecting && !accepting.IsCompleted)
                await connecting; // surfaces why the client never reached the jump host
            using var viaJump = await accepting;
            Assert.False(target.Pending(), "the target was contacted directly, bypassing the jump host");

            await bound.CancelAsync();
            try { await connecting.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
        finally
        {
            Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, prior);
            Directory.Delete(dir, true);
        }
    }
}
