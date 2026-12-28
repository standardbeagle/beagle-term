using System.Net.Sockets;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>
/// What stands between this computer and WinRM on a host, and the elevated command that changes it. Told apart
/// by WinRM's own error code (its text is localized) and by whether the port answers. A command is only ever
/// shown: nothing here runs one, and one that widens access says what it opens.
/// </summary>
internal static class PsRemoteWinRm
{
    /// <summary>"The client cannot connect to the destination": nothing accepted the connection.</summary>
    internal const int CannotConnect = unchecked((int)0x80338012);
    /// <summary>"WinRM cannot complete the operation": no answer (a firewall, or the host is down).</summary>
    internal const int NoAnswer = unchecked((int)0x80338126);
    /// <summary>Not Kerberos or not a domain: the host must be in TrustedHosts, or reached over HTTPS.</summary>
    internal const int NotTrusted = unchecked((int)0x803380E4);
    /// <summary>The same rule for a target named by its address.</summary>
    internal const int AddressNotTrusted = unchecked((int)0x8033809D);

    internal enum Port { Unknown, Open, Refused, NoAnswer }

    internal static bool IsNotTrusted(int code, string text) =>
        code is NotTrusted or AddressNotTrusted || text.Contains("TrustedHosts", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How long a port gets to answer. Windows retries a refused connect for about 2s per address, and a name
    /// often has two: a shorter limit reads a stopped service as a firewall.
    /// </summary>
    private static readonly TimeSpan PortBudget = TimeSpan.FromSeconds(12);

    /// <summary>One TCP connect to the WinRM port.</summary>
    internal static async Task<Port> TryPortAsync(string host, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PortBudget);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            return Port.Open;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Port.NoAnswer; }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => Port.Refused,
                SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable => Port.NoAnswer,
                _ => Port.Unknown,
            };
        }
    }

    internal static HostSetupProblem NotListening(PsRemoteTransportConfig config) => config.UseSsl
        ? new(HostSetupKind.WinRm, $"WinRM is not listening for HTTPS on port {config.EffectivePort}", "winrm quickconfig -transport:https", null)
        {
            RunOn = Elevated(config),
            Opens = "needs a server certificate for that computer's name, and opens the port to the accounts WinRM allows",
        }
        : new(HostSetupKind.WinRm, "the WinRM service there is stopped or remoting was never enabled", "Enable-PSRemoting -Force", null)
        {
            RunOn = Elevated(config),
            Opens = "starts WinRM and lets that computer's Administrators and Remote Management Users run commands on it over the network",
        };

    internal static HostSetupProblem Blocked(PsRemoteTransportConfig config) => new(HostSetupKind.WinRm,
        $"nothing answers on port {config.EffectivePort}: a firewall is dropping it, or the computer is off",
        config.UseSsl
            ? $"New-NetFirewallRule -Name WinRM-HTTPS -DisplayName 'WinRM (HTTPS)' -Direction Inbound -Protocol TCP -LocalPort {config.EffectivePort} -Action Allow"
            : "Enable-NetFirewallRule -Name 'WINRM-HTTP-In-TCP*'", null)
    {
        RunOn = Elevated(config),
        Opens = "lets other computers reach that computer's WinRM port",
    };

    /// <summary>Runs HERE: it is this computer that refuses to send credentials to a host it cannot identify.</summary>
    internal static HostSetupProblem AddTrustedHost(PsRemoteTransportConfig config) => new(HostSetupKind.WinRm,
        "this computer cannot verify it (not the same domain, and not HTTPS), so Windows will not sign in to it",
        $"Set-Item WSMan:\\localhost\\Client\\TrustedHosts -Value '{config.Hostname.Replace("'", "''", StringComparison.Ordinal)}' -Concatenate -Force", null)
    {
        RunOn = "this computer, in PowerShell as administrator",
        Opens = "this computer will then send your sign-in to whatever answers at that name without checking it is that host; HTTPS (ssl=1) avoids that",
    };

    internal static HostSetupProblem NoRights(PsRemoteTransportConfig config, string user) => new(HostSetupKind.WinRm,
        "the sign-in was refused: the password is wrong, or the account may not use remoting there",
        $"Add-LocalGroupMember -Group 'Remote Management Users' -Member '{user.Replace("'", "''", StringComparison.Ordinal)}'", null)
    {
        RunOn = Elevated(config),
        Opens = "lets that account run commands on that computer remotely; check the password first",
    };

    internal static HostSetupProblem NoEndpoint(PsRemoteTransportConfig config) => config.ConfigurationName is null
        ? NotListening(config) with { Reason = "its PowerShell endpoint is missing or disabled" }
        : new(HostSetupKind.WinRm, $"the PowerShell endpoint '{config.ConfigurationName}' is not registered there, or is not open to this account",
            "Get-PSSessionConfiguration | Format-List Name, Permission", null)
        { RunOn = Elevated(config) };

    /// <summary>
    /// What lets a disconnected session live as long as the connection asks. For Windows' own endpoint, a command that
    /// raises that one limit and nothing else. For an endpoint somebody made or restricted there is none: who may use it
    /// and for how long is its administrator's design, and a command from us, or another endpoint beside it, would go around it.
    /// </summary>
    /// <param name="restricted">The endpoint lets the account run less than full PowerShell, whatever its name.</param>
    internal static HostSetupProblem LongerSessions(PsRemoteTransportConfig config, bool restricted)
    {
        const string reason = "it ends a disconnected session sooner than this connection asks for";
        var endpoint = config.ConfigurationName ?? PsRemoteConnector.DefaultConfigurationName;
        if (restricted || !endpoint.Equals(PsRemoteConnector.DefaultConfigurationName, StringComparison.OrdinalIgnoreCase))
            return new(HostSetupKind.WinRm, reason, null,
                $"The administrator of {config.HostLabel} sets this limit on the endpoint {endpoint}.");

        var asked = (config.IdleTimeoutSeconds ?? PsRemoteTransportConfig.DefaultIdleTimeoutSeconds) * 1000L;
        return new(HostSetupKind.WinRm, reason,
            $"Set-Item WSMan:\\localhost\\Plugin\\{PsRemoteConnector.DefaultConfigurationName}\\Quotas\\MaxIdleTimeoutms -Value {asked} -Force; " +
            "Restart-Service WinRM", null)
        {
            RunOn = Elevated(config),
            Opens = "lets everyone who uses that computer's standard PowerShell endpoint keep a disconnected session that long, not only " +
                "this connection, in place of the limit set there now; and restarts WinRM, which ends every remote session open on it, " +
                "this one too",
        };
    }

    private static string Elevated(PsRemoteTransportConfig config) => $"{config.HostLabel}, in PowerShell as administrator";
}
