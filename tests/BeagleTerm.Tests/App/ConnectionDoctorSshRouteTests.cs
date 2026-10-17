using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The doctor reaches an SSH host by the route the real connect takes: the same client builder
/// (<see cref="SshSettingsBuilder.CreateClientAsync"/>), so <c>~/.ssh/config</c> applies — HostName,
/// ProxyJump, <c>Match exec</c> through <see cref="SshConfigPreprocessor"/>. It used to build its
/// own <c>user@host:port</c> settings with no config at all, so for an alias it resolved a name
/// that is not a host. Driven against a loopback port that resets every connection
/// (<see cref="RejectingLoopbackPort"/>), so the failure says where the doctor went.
/// </summary>
[Collection("ProcessEnvironment")] // sets BEAGLETERM_SSH_CONFIG
public sealed class ConnectionDoctorSshRouteTests : IDisposable
{
    private readonly string? _oldConfig = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable);
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-doctor-route-").FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, _oldConfig);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        foreach (var port in _ports) port.Dispose();
    }

    private readonly List<RejectingLoopbackPort> _ports = [];

    private int ClosedPort()
    {
        var port = new RejectingLoopbackPort();
        _ports.Add(port);
        return port.Port;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Doctor_ConnectsByTheConfigsRoute_LikeTheConnectItDiagnoses(bool viaMatchExec)
    {
        // A config built by hand names its port, and a named port is pinned (SshDestinationBuilder),
        // so the route the ssh config decides here is the HOST: an alias only the config can
        // resolve, and — through Match exec, whose first-value-wins HostName precedes the Host
        // block's — a host that is only right when the preprocessor evaluated the exec. The PORT
        // the config decides is the next test's.
        var port = ClosedPort();
        var config = Path.Combine(_dir, "config");
        File.WriteAllText(config,
            (viaMatchExec
                ? $"Match localuser {Environment.UserName} originalhost doctor-fixture exec \"exit 0\"\n    HostName 127.0.0.1\n"
                : string.Empty) +
            "Host doctor-fixture\n" +
            $"    HostName {(viaMatchExec ? "doctor-fixture-wrong.invalid" : "127.0.0.1")}\n" +
            "    User nobody\n");
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, config);

        var target = new WorkspaceTransportConfig { Hostname = "doctor-fixture", Port = port, Username = "nobody" };

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => ConnectionDoctor.ConnectSshAsync(target, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        // Reached the network at the config's host — not a DNS failure for "doctor-fixture" (what
        // the doctor's own user@host:port settings produced), and not the wrong Host-block name.
        var (host, attemptedPort) = Attempted(ex);
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(port, attemptedPort);
    }

    /// <summary>
    /// A <c>workspace://</c> URI that names no port connects to the port <c>~/.ssh/config</c> gives,
    /// wherever in the config it is — including where <see cref="TransportConfig.Parse(string?)"/>
    /// does not read (an <c>Include</c>d file; a <c>Match</c> block, here one whose <c>exec</c> the
    /// preprocessor decides). It used to connect to 22: the parse found no Port, wrote the
    /// placeholder 22 into the destination, and a destination's port beats the config's. A port the
    /// URI does name still wins.
    /// </summary>
    [Theory]
    [InlineData("include", false)]
    [InlineData("match-exec", false)]
    [InlineData("include", true)]
    [InlineData("match-exec", true)]
    public async Task Connect_TakesThePortFromTheConfig_UnlessTheUriNamesOne(string where, bool uriNamesPort)
    {
        var configPort = ClosedPort();
        var uriPort = ClosedPort();
        var config = Path.Combine(_dir, "config");
        if (where == "include")
        {
            // Relative, so it resolves against the config's own directory.
            File.WriteAllText(Path.Combine(_dir, "fleet.conf"),
                $"Host port-fixture\n    HostName 127.0.0.1\n    Port {configPort}\n    User nobody\n");
            File.WriteAllText(config, "Include fleet.conf\n");
        }
        else
        {
            File.WriteAllText(config,
                "Host port-fixture\n    HostName 127.0.0.1\n    User nobody\n" +
                $"Match host 127.0.0.1 exec \"exit 0\"\n    Port {configPort}\n");
        }
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, config);

        var target = Assert.IsType<WorkspaceTransportConfig>(
            TransportConfig.Parse(uriNamesPort ? $"workspace://nobody@port-fixture:{uriPort}" : "workspace://nobody@port-fixture"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => ConnectionDoctor.ConnectSshAsync(target, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        var (host, attemptedPort) = Attempted(ex);
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(uriNamesPort ? uriPort : configPort, attemptedPort);
    }

    /// <summary>The host and port Tmds.Ssh's connect failure names (its ConnectionInfo), read reflectively.</summary>
    private static (string? Host, int Port) Attempted(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var info = e.GetType().GetProperty("ConnectionInfo")?.GetValue(e);
            if (info?.GetType().GetProperty("Port")?.GetValue(info) is int port)
                return (info.GetType().GetProperty("HostName")?.GetValue(info) as string, port);
        }
        Assert.Fail($"no connection info on {ex}");
        return (null, -1);
    }
}
