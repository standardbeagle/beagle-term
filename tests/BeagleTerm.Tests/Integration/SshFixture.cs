using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Shared usability probe for the Docker SSH fixtures (tests/playwright/fixtures/ssh).
///
/// <para>
/// A fixture test connects to an ALIAS (<c>beagle-test-ssh</c>, <c>beagle-test-ssh-noserver</c>, …)
/// that only means something through the ssh config the fixture setup writes
/// (<c>BEAGLETERM_SSH_CONFIG</c>, else <c>~/.ssh/config</c>). Probing a hard-coded
/// <c>127.0.0.1:&lt;port&gt;</c> instead answered a different question: on a machine where the
/// fixture containers are up but this process's ssh config has no Host block for the alias (a CI
/// runner whose E2E fixtures are running under another account's config), the probe passed and
/// every connect failed with <c>ConnectFailedException … No such host is known</c>.
/// </para>
///
/// <para>
/// So <see cref="Unavailable{TConfig}"/> parses the alias exactly as the test will, and probes what
/// that parse yields: the alias must resolve to the fixture's port through a Host block (not stay
/// the alias, which is what an unknown host does), the resolved host name must resolve, and that
/// host and port must accept a TCP connection. The test then connects with the config it was
/// handed, never a second parse.
/// </para>
/// </summary>
internal static class SshFixture
{
    private const string SetupHint = "run tests/playwright/fixtures/ssh/setup.sh";

    /// <summary>
    /// Null when <c>&lt;scheme&gt;://&lt;alias&gt;</c> reaches the fixture on <paramref name="fixturePort"/>;
    /// otherwise why not, for <c>Skip.If</c>. <paramref name="config"/> is the parse the test must
    /// connect with (null when the alias did not parse to a <typeparamref name="TConfig"/>).
    /// </summary>
    public static string? Unavailable<TConfig>(string scheme, string alias, int fixturePort,
        out TConfig? config, int timeoutMs = 2_000) where TConfig : TransportConfig
    {
        config = null;
        var uri = $"{scheme}://{alias}";
        try
        {
            config = TransportConfig.Parse(uri) as TConfig;
        }
        catch (ArgumentException ex)
        {
            return $"Could not parse {uri} ({ex.Message}) -- {SetupHint}";
        }
        if (config is null)
            return $"Could not parse {uri} as {typeof(TConfig).Name} -- {SetupHint}";

        var (host, port) = config switch
        {
            SshTransportConfig s => (s.Hostname, s.Port),
            WorkspaceTransportConfig w => (w.Hostname, w.Port),
            _ => throw new ArgumentException($"{typeof(TConfig).Name} has no host and port to probe"),
        };

        // An ssh config with no Host block for the alias leaves the alias as the host name and
        // port 22. A listener on the fixture port elsewhere on this machine must not pass for it.
        if (port != fixturePort || string.Equals(host, alias, StringComparison.OrdinalIgnoreCase))
            return $"{uri} resolves to {host}:{port}, not the fixture on port {fixturePort} -- no Host block " +
                $"for it in {TransportConfig.DefaultSshConfigPath()}; {SetupHint}";

        if (!CanResolve(host))
            return $"{uri} resolves to host '{host}', which does not resolve -- {SetupHint}";

        if (!IsReachable(host, port, timeoutMs))
            return $"SSH fixture not reachable at {host}:{port} -- {SetupHint}";

        return null;
    }

    /// <summary>True if <paramref name="host"/>:<paramref name="port"/> accepts a TCP connection quickly.</summary>
    public static bool IsReachable(string host, int port, int timeoutMs = 500)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(host, port);
            return connect.Wait(timeoutMs) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True if the fixture SSH port on 127.0.0.1 accepts a TCP connection quickly.
    /// Only for a test that connects to 127.0.0.1 by address, never through an alias.</summary>
    public static bool IsReachable(int port, int timeoutMs = 500) => IsReachable("127.0.0.1", port, timeoutMs);

    private static bool CanResolve(string host)
    {
        if (IPAddress.TryParse(host, out _))
            return true;
        try
        {
            return Dns.GetHostAddresses(host).Length > 0;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
