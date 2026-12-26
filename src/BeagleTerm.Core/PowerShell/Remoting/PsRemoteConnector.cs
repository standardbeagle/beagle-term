using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>Why a PowerShell remoting connect failed, in the vocabulary the console and the UI switch on.</summary>
public enum PsRemoteFailure
{
    Unknown,
    /// <summary>The transport cannot run here (WSMan on a non-Windows daemon).</summary>
    Unsupported,
    HostUnreachable,
    AuthFailed,
    /// <summary>The connection needs a credential this request did not carry.</summary>
    CredentialRequired,
    CertificateRejected,
    /// <summary>The session configuration (JEA endpoint) is missing or not open to this user.</summary>
    EndpointUnavailable,
    /// <summary>SSH reached the host but it has no <c>powershell</c> subsystem.</summary>
    SubsystemMissing,
    HostKeyRejected,
    /// <summary>WinRM: this computer may not sign in to a host it cannot identify (TrustedHosts, or HTTPS).</summary>
    NotTrusted,
    SshClientMissing,
    /// <summary>The disconnected session asked for is not there (ended, or another user's).</summary>
    SessionNotFound,
    Timeout,
    Cancelled,
}

/// <summary>
/// A remoting failure whose <see cref="Exception.Message"/> is composed by BeagleTerm from fixed
/// text and the config's own names (host, user, port, endpoint) — never from an SDK message, and
/// never carrying a credential — so it is safe to send to a client as is (security rule 3).
/// <see cref="Detail"/> is the underlying cause, redacted, for the daemon's log only.
/// </summary>
public sealed class PsRemoteException : Exception
{
    public PsRemoteFailure Reason { get; }

    /// <summary>The SDK's own account of the failure, credential-redacted. Log it; never send it.</summary>
    public string? Detail { get; }

    /// <summary>What has to be set up, and the exact way to do it, when that is known.</summary>
    public HostSetupProblem? Setup { get; }

    public PsRemoteException(PsRemoteFailure reason, string message, string? detail, Exception? inner, HostSetupProblem? setup)
        : this(reason, message, detail, inner) => Setup = setup;

    public PsRemoteException(PsRemoteFailure reason, string message, string? detail = null, Exception? inner = null)
        : base(message, inner)
    {
        Reason = reason;
        Detail = detail;
    }
}

/// <summary>
/// Opens, lists and reattaches PowerShell remoting runspaces for a <see cref="PsRemoteTransportConfig"/>.
/// Stateless: the session that holds a runspace (the daemon's session manager) owns its lifetime.
/// </summary>
public static class PsRemoteConnector
{
    /// <summary>The PSRP shell URI prefix a session configuration name is appended to.</summary>
    public const string ShellUriPrefix = "http://schemas.microsoft.com/powershell/";

    /// <summary>The session configuration a plain <c>Enter-PSSession</c> reaches.</summary>
    public const string DefaultConfigurationName = "Microsoft.PowerShell";

    /// <summary>The sshd subsystem PSRP-over-SSH asks for.</summary>
    public const string SshSubsystem = "powershell";

    /// <summary>
    /// Points the SSH client at an isolated known_hosts file (tests and fixtures; security rule 4).
    /// The same variable <c>SshPtyTransport</c> honours.
    /// </summary>
    public const string KnownHostsEnvironmentVariable = "BEAGLETERM_SSH_KNOWN_HOSTS";

    /// <summary>
    /// Whether this process can make a WSMan connection at all: WinRM's client is part of Windows.
    /// A non-Windows daemon refuses such a config with <see cref="PsRemoteFailure.Unsupported"/>
    /// instead of letting the SDK fail on a missing native library.
    /// </summary>
    public static bool WsmanSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// The SDK connection info for <paramref name="config"/>. <paramref name="credential"/> is null
    /// for the default (the daemon's own logon over WSMan; keys/agent over SSH).
    /// </summary>
    public static RunspaceConnectionInfo BuildConnectionInfo(PsRemoteTransportConfig config, PSCredential? credential)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validated();

        if (config.EffectiveTransport == PsRemoteTransport.Ssh)
        {
            if (credential is not null || config.Credential != PsRemoteCredentialKind.Default)
                throw new PsRemoteException(PsRemoteFailure.Unsupported,
                    $"PowerShell remoting over SSH to {config.HostLabel} authenticates with SSH keys or an agent, " +
                    "not a password. Use transport=wsman for a credential, or add your key to the host.");

            var options = new Hashtable(StringComparer.OrdinalIgnoreCase)
            {
                // Nothing can answer an interactive ssh prompt from the daemon: fail, don't hang.
                ["BatchMode"] = "yes",
            };
            if (Environment.GetEnvironmentVariable(KnownHostsEnvironmentVariable) is { Length: > 0 } knownHosts)
            {
                options["UserKnownHostsFile"] = Path.GetFullPath(knownHosts);
                options["StrictHostKeyChecking"] = "accept-new";
            }

            return new SSHConnectionInfo(
                config.Username ?? Environment.UserName,
                config.Hostname,
                string.IsNullOrEmpty(config.KeyFile) ? null : config.KeyFile,
                config.EffectivePort,
                SshSubsystem,
                config.OpenTimeoutSeconds is { } openSeconds ? openSeconds * 1000 : Timeout.Infinite,
                options);
        }

        if (!WsmanSupported)
            throw new PsRemoteException(PsRemoteFailure.Unsupported,
                $"WinRM (WSMan) remoting to {config.HostLabel} needs BeagleTerm's session server to run on Windows; " +
                "this one runs on " + PlatformName() + ". Use transport=ssh, or open the session from a Windows machine.");

        var shellUri = ShellUriPrefix + (config.ConfigurationName ?? DefaultConfigurationName);
        var info = new WSManConnectionInfo(config.UseSsl, config.Hostname, config.EffectivePort, "/wsman", shellUri, credential)
        {
            AuthenticationMechanism = config.Authentication switch
            {
                PsRemoteAuthentication.Negotiate => AuthenticationMechanism.Negotiate,
                PsRemoteAuthentication.Kerberos => AuthenticationMechanism.Kerberos,
                _ => AuthenticationMechanism.Default,
            },
            // Validation ON unless the profile opted out of a specific check (labelled insecure).
            SkipCACheck = config.SkipCaCheck,
            SkipCNCheck = config.SkipCnCheck,
            SkipRevocationCheck = config.SkipRevocationCheck,
        };
        if (config.OpenTimeoutSeconds is { } open) info.OpenTimeout = open * 1000;
        if (config.OperationTimeoutSeconds is { } op) info.OperationTimeout = op * 1000;
        info.IdleTimeout = (config.IdleTimeoutSeconds ?? PsRemoteTransportConfig.DefaultIdleTimeoutSeconds) * 1000;
        if (config.Proxy != PsRemoteProxy.Default)
        {
            info.ProxyAccessType = config.Proxy switch
            {
                PsRemoteProxy.None => ProxyAccessType.NoProxyServer,
                PsRemoteProxy.InternetExplorer => ProxyAccessType.IEConfig,
                PsRemoteProxy.WinHttp => ProxyAccessType.WinHttpConfig,
                _ => ProxyAccessType.AutoDetect,
            };
        }
        return info;
    }

    /// <summary>
    /// Opens a new remote runspace. Throws <see cref="PsRemoteException"/> (only) on failure, with
    /// the cause classified and its message safe for a client.
    /// </summary>
    public static async Task<Runspace> OpenAsync(PsRemoteTransportConfig config, PSCredential? credential,
        CancellationToken ct)
    {
        var info = BuildConnectionInfo(config, credential);
        while (true)
        {
            Runspace? runspace = null;
            try
            {
                runspace = RunspaceFactory.CreateRunspace(info, host: null, DefaultTypeTable());
                await RunBlockingAsync(runspace, static r => r.Open(), ct).ConfigureAwait(false);
                return runspace;
            }
            catch (Exception ex)
            {
                try { runspace?.Dispose(); } catch { }
                // A host that keeps sessions for less time than asked refuses the whole session, not just the
                // number. Ask again for what it allows; IdleLimitOf then says what was granted.
                if (!ct.IsCancellationRequested && PsRemoteIdleLimit.NextRequest(ex, info.IdleTimeout) is { } allowed)
                {
                    info.IdleTimeout = allowed;
                    continue;
                }
                throw await ExplainAsync(Classify(ex, config, credential), config, credential, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Asks the host (or its port) what the failure alone does not say, and turns it into what to set up.
    /// Anything the question cannot answer leaves <paramref name="failure"/> as it was.
    /// </summary>
    internal static async Task<PsRemoteException> ExplainAsync(
        PsRemoteException failure, PsRemoteTransportConfig config, PSCredential? credential, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return failure;
        HostSetupProblem? setup = null;
        if (config.EffectiveTransport == PsRemoteTransport.Ssh)
        {
            if (failure.Reason is PsRemoteFailure.SubsystemMissing or PsRemoteFailure.Unknown or PsRemoteFailure.Timeout)
                setup = PsRemoteSshProbe.Judge(await PsRemoteSshProbe.AskAsync(config, ct).ConfigureAwait(false),
                    subsystemRefused: failure.Reason == PsRemoteFailure.SubsystemMissing
                        || await PsRemoteSshProbe.SubsystemRefusedAsync(config, ct).ConfigureAwait(false));
        }
        else
        {
            setup = failure.Reason switch
            {
                PsRemoteFailure.NotTrusted => PsRemoteWinRm.AddTrustedHost(config),
                PsRemoteFailure.EndpointUnavailable => PsRemoteWinRm.NoEndpoint(config),
                // A prompted password is asked for again; that is the first thing to try.
                PsRemoteFailure.AuthFailed when config.Credential != PsRemoteCredentialKind.Prompt && (credential is not null || config.Username is not null) =>
                    PsRemoteWinRm.NoRights(config, credential?.UserName ?? config.Username!),
                PsRemoteFailure.HostUnreachable or PsRemoteFailure.Timeout =>
                    await PsRemoteWinRm.TryPortAsync(config.Hostname, config.EffectivePort, ct).ConfigureAwait(false) switch
                    {
                        PsRemoteWinRm.Port.Refused => PsRemoteWinRm.NotListening(config),
                        PsRemoteWinRm.Port.NoAnswer => PsRemoteWinRm.Blocked(config),
                        _ => null,
                    },
                _ => null,
            };
        }
        if (setup is null) return failure;
        // A terminal only for what runs in a shell on the host itself: an administrator's PowerShell is the user's to open.
        if (setup.RunOn is null) setup = setup with { Terminal = HostTerminal.For(config, setup.Command) };
        return new PsRemoteException(failure.Reason, setup.Sentence(config.HostLabel), failure.Detail, failure.InnerException, setup);
    }

    /// <summary>
    /// The disconnected sessions this user has on the config's host (WSMan only), each one's
    /// identity and state — including sessions started outside BeagleTerm (<c>New-PSSession</c>,
    /// <c>Invoke-Command -InDisconnectedSession</c>). The runspaces are not connected; they are
    /// disposed before returning.
    /// </summary>
    public static async Task<IReadOnlyList<PsRemoteSessionInfo>> ListDisconnectedAsync(
        PsRemoteTransportConfig config, PSCredential? credential, CancellationToken ct)
    {
        RequireWsman(config, "list disconnected sessions");
        var info = BuildConnectionInfo(config, credential);
        Runspace[] found;
        try
        {
            found = await Task.Run(() => Runspace.GetRunspaces(info, host: null, DefaultTypeTable()), ct)
                .WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw Classify(ex, config, credential);
        }

        var sessions = new List<PsRemoteSessionInfo>(found.Length);
        foreach (var runspace in found)
        {
            sessions.Add(new PsRemoteSessionInfo(
                runspace.InstanceId,
                runspace.Name,
                runspace.RunspaceStateInfo.State.ToString(),
                runspace.RunspaceAvailability.ToString(),
                ConfigurationOf(runspace) ?? config.ConfigurationName ?? DefaultConfigurationName,
                config.Hostname,
                PsRemoteIdleLimit.Of(runspace, config)?.GrantedSeconds));
            // A listed runspace object is only a handle on the server's session; disposing it does
            // not end that session (it was never connected by this process).
        }
        return sessions;
    }

    /// <summary>
    /// Connects to the disconnected session <paramref name="instanceId"/> on the config's host
    /// (WSMan only). Returns the connected runspace, and — when a command was still running in it
    /// when it was disconnected — a PowerShell whose output can be resumed with
    /// <see cref="System.Management.Automation.PowerShell.ConnectAsync()"/>.
    /// </summary>
    public static async Task<(Runspace Runspace, System.Management.Automation.PowerShell? Running)> ReattachAsync(
        PsRemoteTransportConfig config, PSCredential? credential, Guid instanceId, CancellationToken ct)
    {
        RequireWsman(config, "reattach a disconnected session");
        var info = BuildConnectionInfo(config, credential);
        Runspace? match = null;
        try
        {
            var found = await Task.Run(() => Runspace.GetRunspaces(info, host: null, DefaultTypeTable()), ct)
                .WaitAsync(ct).ConfigureAwait(false);
            match = found.FirstOrDefault(r => r.InstanceId == instanceId);
            if (match is null)
                throw new PsRemoteException(PsRemoteFailure.SessionNotFound,
                    $"The disconnected session {instanceId:D} is no longer on {config.HostLabel}: it ended, " +
                    "timed out on the server, or belongs to another user.");

            // A running pipeline must be claimed before Connect(): after it, the server hands
            // the pipeline's buffered output to whoever reconnects the command.
            System.Management.Automation.PowerShell? running = null;
            try { running = match.CreateDisconnectedPowerShell(); }
            catch { running = null; }

            await RunBlockingAsync(match, static r => r.Connect(), ct).ConfigureAwait(false);
            return (match, running);
        }
        catch (PsRemoteException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Classify(ex, config, credential);
        }
    }

    /// <summary>
    /// Maps an SDK or transport failure to a <see cref="PsRemoteException"/> whose message names the
    /// host and what to do, and never quotes the SDK (whose text can carry a user name, a path, or
    /// an endpoint's internals). The SDK's own text is kept, redacted, as <see cref="PsRemoteException.Detail"/>.
    /// </summary>
    public static PsRemoteException Classify(Exception ex, PsRemoteTransportConfig config, PSCredential? credential)
    {
        if (ex is PsRemoteException already) return already;
        var detail = Redact(Describe(ex), credential);
        var host = config.HostLabel;
        var port = config.EffectivePort;
        var transport = config.EffectiveTransport;
        var text = detail ?? "";

        if (ex is OperationCanceledException)
            return new(PsRemoteFailure.Cancelled, $"Connecting to {host} was cancelled", detail, ex);
        if (ex is TimeoutException || Has(text, "timed out", "timeout"))
            return new(PsRemoteFailure.Timeout,
                $"Timed out opening a PowerShell session on {host}:{port}. The host may be down, or a firewall " +
                "may be dropping the connection.", detail, ex);

        if (transport == PsRemoteTransport.Ssh)
        {
            if (Has(text, "subsystem request failed", "subsystem"))
                return new(PsRemoteFailure.SubsystemMissing,
                    $"{host} accepted the SSH connection but has no PowerShell remoting subsystem. On the host, add " +
                    "'Subsystem powershell /usr/bin/pwsh -sshs -nologo' (Windows: the path to pwsh.exe) to sshd_config " +
                    "and restart sshd.", detail, ex);
            if (Has(text, "host key verification failed", "remote host identification has changed"))
                return new(PsRemoteFailure.HostKeyRejected,
                    $"{host}'s SSH host key is unknown or has changed. Connect once with ssh to check and accept it.",
                    detail, ex);
            if (Has(text, "permission denied", "publickey"))
                return new(PsRemoteFailure.AuthFailed,
                    $"{host} refused the SSH key for {config.Username ?? Environment.UserName}. Add your public key to " +
                    "the host's authorized_keys, or name the key with keyfile=.", detail, ex);
            if (Has(text, "cannot find the file", "no such file or directory: ssh", "is not recognized as", "ssh: not found", "ssh client is not installed"))
                return new(PsRemoteFailure.SshClientMissing,
                    "PowerShell remoting over SSH needs the OpenSSH client (ssh) on this computer's PATH.", detail, ex);
            if (Has(text, "could not resolve", "connection refused", "no route", "unreachable", "network is"))
                return new(PsRemoteFailure.HostUnreachable,
                    $"Could not reach SSH on {host}:{port}.", detail, ex);
            return new(PsRemoteFailure.Unknown,
                $"Could not open a PowerShell remoting session to {host} over SSH.", detail, ex);
        }

        var code = (ex as PSRemotingTransportException)?.ErrorCode
            ?? (ex.InnerException as PSRemotingTransportException)?.ErrorCode ?? 0;
        // Default credentials that Windows does not HAVE (0x8009030E, "a specified logon session
        // does not exist"): the signed-in user's logon keeps no password-derived secret, which is
        // what a Microsoft-account or Windows Hello (PIN, face) sign-in leaves. Nothing was refused,
        // so saying "refused" sends the user to check permissions that are fine. Seen on a real
        // Windows 11 box against its own WinRM.
        if (credential is null && Has(text, "8009030e", "logon session does not exist"))
            return new(PsRemoteFailure.AuthFailed,
                $"Windows has no credentials for the signed-in user that WinRM on {host} can use (a Microsoft " +
                "account or Windows Hello sign-in keeps none). Use credential=prompt, or a stored secret.", detail, ex);
        // Before the certificate and reachability texts: WinRM's sentence about TrustedHosts mentions both.
        if (PsRemoteWinRm.IsNotTrusted(code, text))
            return new(PsRemoteFailure.NotTrusted,
                $"This computer cannot verify {host} (it is not in the same domain, and the connection is not HTTPS), so " +
                "Windows will not sign in to it. Connect over HTTPS (ssl=1), or add it to TrustedHosts.", detail, ex);
        if (IsRefusedSignIn(code) || Has(text, "access is denied", "access denied", "logon failure", "the user name or password"))
            return new(PsRemoteFailure.AuthFailed,
                $"WinRM on {host} refused the credentials for {credential?.UserName ?? config.Username ?? "the signed-in user"}" +
                (string.IsNullOrEmpty(config.ConfigurationName) ? "" : $" (endpoint {config.ConfigurationName})") +
                ". Check the account is allowed to use remoting there, or use credential=prompt.", detail, ex);
        if (Has(text, "certificate", "ssl", "the server certificate"))
            return new(PsRemoteFailure.CertificateRejected,
                $"The HTTPS certificate {host} presented was not trusted (issuer, name or revocation). Install the " +
                "issuing CA, connect by the name on the certificate, or — knowing it is insecure — opt out of the " +
                "failing check for this connection.", detail, ex);
        if (Has(text, "session configuration", "configuration name", "endpoint", "not found in the winrm",
                "the wsman service could not launch a host process", "not a valid configuration"))
            return new(PsRemoteFailure.EndpointUnavailable,
                $"The PowerShell endpoint '{config.ConfigurationName ?? DefaultConfigurationName}' is not available on {host}, " +
                "or this account may not use it.", detail, ex);
        if (code is 53 or 1722 or 12029 or PsRemoteWinRm.CannotConnect or PsRemoteWinRm.NoAnswer || ex is SocketException
            || Has(text, "cannot find the computer", "cannot complete the operation", "winrm client cannot",
                "the client cannot connect", "network path", "could not be resolved", "no such host"))
            return new(PsRemoteFailure.HostUnreachable,
                $"Could not reach WinRM on {host}:{port}. Check remoting is enabled there (Enable-PSRemoting), " +
                (config.UseSsl ? "an HTTPS listener exists, " : "") + "and the firewall allows it.", detail, ex);
        return new(PsRemoteFailure.Unknown,
            $"Could not open a PowerShell remoting session to {host} over WinRM.", detail, ex);
    }

    /// <summary>
    /// The numbers Windows gives a sign-in that was refused, whatever language its words are in: access denied, wrong name or
    /// password, password expired or to be changed, account restricted, disabled or locked, and "the logon attempt failed" (SSPI).
    /// </summary>
    internal static bool IsRefusedSignIn(int code) =>
        code is 5 or 1326 or 1327 or 1330 or 1331 or 1907 or 1909 or unchecked((int)0x8009030C);

    /// <summary>
    /// <paramref name="text"/> with the credential's password replaced. A defence in depth: no SDK
    /// message is known to quote a password, but a log line is forever.
    /// </summary>
    public static string? Redact(string? text, PSCredential? credential)
    {
        if (text is null || credential is null) return text;
        var password = credential.GetNetworkCredential().Password;
        return string.IsNullOrEmpty(password) ? text : text.Replace(password, "***", StringComparison.Ordinal);
    }

    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 4; e = e.InnerException)
            parts.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(" <- ", parts);
    }

    private static bool Has(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static void RequireWsman(PsRemoteTransportConfig config, string what)
    {
        if (config.EffectiveTransport != PsRemoteTransport.WSMan)
            throw new PsRemoteException(PsRemoteFailure.Unsupported,
                $"Only WinRM (WSMan) sessions can be disconnected and picked up again; cannot {what} over SSH.");
        if (!WsmanSupported)
            throw new PsRemoteException(PsRemoteFailure.Unsupported,
                $"WinRM (WSMan) remoting needs BeagleTerm's session server to run on Windows; cannot {what} from " +
                PlatformName() + ".");
    }

    private static string PlatformName() =>
        OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "this platform";

    private static string? ConfigurationOf(Runspace runspace)
    {
        if (runspace.ConnectionInfo is WSManConnectionInfo w
            && w.ShellUri?.StartsWith(ShellUriPrefix, StringComparison.OrdinalIgnoreCase) == true)
            return w.ShellUri[ShellUriPrefix.Length..];
        return null;
    }

    /// <summary>
    /// The default type table, so a deserialized object carries the type adaptations a local one
    /// would (property sets, script properties): what makes a remote <c>Get-Process</c> row look like
    /// a local one. Null when the type files cannot be loaded; the SDK then uses its own.
    /// </summary>
    private static TypeTable? DefaultTypeTable()
    {
        try { return TypeTable.LoadDefaultTypeFiles(); }
        catch { return null; }
    }

    /// <summary>
    /// Runs a blocking SDK call (<c>Open</c>, <c>Connect</c>) off the caller's thread and honours
    /// <paramref name="ct"/> by abandoning the runspace — the SDK has no cancellable open.
    /// </summary>
    private static async Task RunBlockingAsync(Runspace runspace, Action<Runspace> op, CancellationToken ct)
    {
        var task = Task.Run(() => op(runspace), CancellationToken.None);
        try
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = task.ContinueWith(static (_, r) => { try { ((Runspace)r!).Dispose(); } catch { } }, runspace,
                TaskScheduler.Default);
            throw;
        }
    }
}

/// <summary>One disconnected (or connectable) session on a host, as <see cref="PsRemoteConnector.ListDisconnectedAsync"/> reports it.</summary>
public sealed record PsRemoteSessionInfo(
    Guid InstanceId,
    string Name,
    string State,
    string Availability,
    string ConfigurationName,
    string ComputerName,
    int? KeptForSeconds = null);
