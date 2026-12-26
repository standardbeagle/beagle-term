using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Pty.Transport;

/// <summary>Which PowerShell remoting protocol carries a <see cref="PsRemoteTransportConfig"/>.</summary>
public enum PsRemoteTransport
{
    /// <summary>PSRP over WS-Management (WinRM): the Windows remoting every domain already has. Windows daemon only.</summary>
    WSMan,

    /// <summary>PSRP over SSH (the target runs the <c>powershell</c> sshd subsystem). Any daemon OS.</summary>
    Ssh,
}

/// <summary>Where a WSMan connection's credential comes from. SSH remoting always uses keys/agent.</summary>
public enum PsRemoteCredentialKind
{
    /// <summary>WSMan: Kerberos/Negotiate as the daemon's user (single sign-on). SSH: the user's keys/agent.</summary>
    Default,

    /// <summary>Asked for interactively, through the GUI's credential prompt, at connect.</summary>
    Prompt,

    /// <summary>A BeagleTerm secret, by name; the value never leaves the local daemon's vault.</summary>
    Secret,
}

/// <summary>The WSMan authentication mechanism. CredSSP is deliberately absent (see <see cref="PsRemoteTransportConfig"/>).</summary>
public enum PsRemoteAuthentication
{
    /// <summary>WinRM's own choice (Negotiate for a domain or workgroup target).</summary>
    Default,
    Negotiate,
    Kerberos,
}

/// <summary>How a WSMan connection finds its HTTP proxy.</summary>
public enum PsRemoteProxy
{
    /// <summary>No proxy setting is given; WinRM's default applies.</summary>
    Default,
    None,
    InternetExplorer,
    WinHttp,
    AutoDetect,
}

/// <summary>
/// A PowerShell console whose runspace runs on another host, over PSRP:
/// <c>psremote://[user@]host[:port][?option=value&amp;…]</c>.
///
/// <para>
/// Unlike <c>workspace://</c> nothing is deployed to the target: the LOCAL daemon opens the remote
/// runspace and owns it, so the session survives a GUI reload like any other
/// (<see cref="ServedByLocalDaemon"/>), and commands come back as deserialized PSObjects, rendered by
/// the same widgets as local output. PSRP has no terminal, so a program that needs one is refused
/// in such a session rather than run on the wrong machine.
/// </para>
/// <para>
/// WSMan (WinRM) is the primary transport and the default when the daemon runs on Windows: it is
/// what an enterprise has already turned on, it authenticates as the signed-in user with
/// Kerberos/Negotiate, it lets a session be <i>disconnected</i> and picked up again after a network
/// drop or a daemon restart, and it is how JEA endpoints (<see cref="ConfigurationName"/>) are
/// reached. SSH remoting rides the same channel code for hosts that have no WinRM.
/// </para>
/// <para>
/// CredSSP is not offered: it hands the user's credential to the target to delegate onward, which
/// is the second-hop exposure enterprises disable it to avoid. A double hop is the target's to
/// solve (resource-based constrained delegation, or JEA RunAs), not a credential to ship.
/// </para>
/// <para>
/// A credential is never part of the config: <see cref="Credential"/> says only WHERE one comes from
/// (a prompt, or a secret's name), so the URI and a saved profile are safe to persist and log.
/// </para>
/// </summary>
/// <remarks>
/// Options (all optional): <c>transport=wsman|ssh</c>, <c>ssl=1</c> (HTTPS, port 5986),
/// <c>skipca=1</c> / <c>skipcn=1</c> / <c>skiprevocation=1</c> (INSECURE: accept a certificate that
/// fails that check), <c>configuration=NAME</c> (a session configuration, e.g. a JEA endpoint),
/// <c>auth=default|negotiate|kerberos</c>, <c>credential=default|prompt|secret:NAME</c>,
/// <c>opentimeout=SECONDS</c>, <c>operationtimeout=SECONDS</c>, <c>idletimeout=SECONDS</c> (how long the host
/// should keep the session after a lost connection), <c>proxy=none|ie|winhttp|auto</c>,
/// <c>session=INSTANCE-ID</c> (attach to a disconnected session), <c>keyfile=PATH</c> (SSH only).
/// </remarks>
public sealed partial record PsRemoteTransportConfig : TransportConfig
{
    /// <summary>The URI scheme, and the <see cref="TransportConfig.Kind"/>.</summary>
    public const string Scheme = "psremote";

    public const int DefaultSshPort = 22;
    public const int DefaultWsmanHttpPort = 5985;
    public const int DefaultWsmanHttpsPort = 5986;

    /// <summary>Longest open or operation timeout a URI may ask for: a day.</summary>
    public const int MaxTimeoutSeconds = 24 * 60 * 60;

    /// <summary>
    /// How long a host is asked to keep a disconnected WinRM session when the connection doesn't say: a day.
    /// Windows' own default is 2 hours, which a lunch and a meeting use up.
    /// </summary>
    public const int DefaultIdleTimeoutSeconds = 24 * 60 * 60;

    /// <summary>WinRM takes an idle limit from a minute up to what fits its milliseconds (24.8 days).</summary>
    public const int MinIdleTimeoutSeconds = 60;
    public const int MaxIdleTimeoutSeconds = int.MaxValue / 1000;

    public required string Hostname { get; init; }

    /// <summary>The port the URI named, or null for the transport's default (<see cref="EffectivePort"/>).</summary>
    public int? Port { get; init; }

    /// <summary>The remote account; null for the daemon's own user (and, over WSMan, its own logon).</summary>
    public string? Username { get; init; }

    /// <summary>The transport the URI named, or null for the platform default (<see cref="EffectiveTransport"/>).</summary>
    public PsRemoteTransport? Transport { get; init; }

    public PsRemoteCredentialKind Credential { get; init; } = PsRemoteCredentialKind.Default;

    /// <summary>The secret's name when <see cref="Credential"/> is <see cref="PsRemoteCredentialKind.Secret"/>.</summary>
    public string? CredentialSecret { get; init; }

    /// <summary>WSMan: HTTPS (port 5986 by default). Certificate validation is ON unless a Skip* opt-in says otherwise.</summary>
    public bool UseSsl { get; init; }

    /// <summary>INSECURE opt-in: accept a certificate no trusted authority issued.</summary>
    public bool SkipCaCheck { get; init; }

    /// <summary>INSECURE opt-in: accept a certificate issued to another name.</summary>
    public bool SkipCnCheck { get; init; }

    /// <summary>INSECURE opt-in: do not check the certificate's revocation.</summary>
    public bool SkipRevocationCheck { get; init; }

    /// <summary>WSMan: the session configuration to connect to (a JEA endpoint); null for <c>Microsoft.PowerShell</c>.</summary>
    public string? ConfigurationName { get; init; }

    public PsRemoteAuthentication Authentication { get; init; } = PsRemoteAuthentication.Default;

    /// <summary>Seconds to wait for the session to open; null for WinRM's default (3 minutes).</summary>
    public int? OpenTimeoutSeconds { get; init; }

    /// <summary>Seconds any one operation may take before WinRM gives up; null for its default.</summary>
    public int? OperationTimeoutSeconds { get; init; }

    /// <summary>
    /// WSMan: seconds the host should keep the session, and what runs in it, once nobody is connected; null for
    /// <see cref="DefaultIdleTimeoutSeconds"/>. A request: the host's own maximum wins.
    /// </summary>
    public int? IdleTimeoutSeconds { get; init; }

    public PsRemoteProxy Proxy { get; init; } = PsRemoteProxy.Default;

    /// <summary>A disconnected session to attach to (its instance id), instead of opening a new one.</summary>
    public Guid? SessionInstanceId { get; init; }

    /// <summary>SSH only: the private key to offer, else whatever the user's ssh client offers.</summary>
    public string? KeyFile { get; init; }

    /// <summary>
    /// The transport a connect uses: the one named, else WSMan on a Windows daemon and SSH elsewhere
    /// (WinRM's client exists only on Windows). Evaluated in the process asking, which for this
    /// config — served by the local daemon — is the daemon's own machine.
    /// </summary>
    public PsRemoteTransport EffectiveTransport =>
        Transport ?? (OperatingSystem.IsWindows() ? PsRemoteTransport.WSMan : PsRemoteTransport.Ssh);

    public int EffectivePort => Port ?? (EffectiveTransport, UseSsl) switch
    {
        (PsRemoteTransport.Ssh, _) => DefaultSshPort,
        (_, true) => DefaultWsmanHttpsPort,
        _ => DefaultWsmanHttpPort,
    };

    /// <summary>
    /// Which computer an answer of the user is for: the host name, with the port when it is not WinRM's own. Behind forwarded
    /// ports one name stands for several computers.
    /// </summary>
    public string ComputerLabel => EffectivePort is DefaultWsmanHttpPort or DefaultWsmanHttpsPort ? Hostname : $"{Hostname}:{EffectivePort}";

    /// <summary>True when any certificate check is switched off: the UI labels such a connection insecure.</summary>
    public bool SkipsCertificateChecks => SkipCaCheck || SkipCnCheck || SkipRevocationCheck;

    public override string Kind => Scheme;

    /// <summary>
    /// The channel's own key: the state of THIS kind of remote runspace (connected, reconnecting,
    /// lost) is reported under it, distinct from the local daemon's <c>local</c>, which only
    /// carries it. Transport, endpoint, and the resolved user and port are part of it.
    /// </summary>
    public override string? ConnectionKey =>
        $"{Scheme}:{TransportName(EffectiveTransport)}:{Username ?? Environment.UserName}@{Hostname}:{EffectivePort}" +
        (string.IsNullOrEmpty(ConfigurationName) ? "" : "/" + ConfigurationName);

    public override string? Uri
    {
        get
        {
            var uri = new StringBuilder(SshStyleUri(Scheme, Username, Hostname, Port));
            uri.Append(QueryString(includeSession: true) is { Length: > 0 } q ? "?" + q : "");
            return uri.ToString();
        }
    }

    public override string HostLabel => Hostname;

    /// <summary>
    /// The remote host as it was named: the daemon answering is THIS computer's, which holds the
    /// runspace on the host's behalf, so its reported name is not the host's.
    /// </summary>
    public override string ComputerNameFor(string? reportedHostName) => Hostname;

    public override bool ServedByLocalDaemon => true;

    /// <summary>The daemon that holds the runspace is this computer's: a path on the host would be opened on this disk.</summary>
    public override string? HostWorkRefusal =>
        $"This tab reaches {HostLabel} through PowerShell remoting, which carries commands only. BeagleTerm can't open " +
        $"files, folders, repositories or agents on {HostLabel} this way, and nothing on this computer was used instead. " +
        $"Use commands in the tab (Get-Content, Set-Content, git), or connect to {HostLabel} over SSH.";

    /// <summary>
    /// The options as the URI's query (without the leading <c>?</c>): what a saved profile stores
    /// beside its host, user and port, so both are read by ONE parser (<see cref="WithOptions"/>).
    /// </summary>
    public string QueryString(bool includeSession = false)
    {
        var q = new StringBuilder();
        void Add(string key, string value)
        {
            if (q.Length > 0) q.Append('&');
            q.Append(key).Append('=').Append(System.Uri.EscapeDataString(value));
        }
        if (Transport is { } t) Add("transport", TransportName(t));
        if (UseSsl) Add("ssl", "1");
        if (SkipCaCheck) Add("skipca", "1");
        if (SkipCnCheck) Add("skipcn", "1");
        if (SkipRevocationCheck) Add("skiprevocation", "1");
        if (!string.IsNullOrEmpty(ConfigurationName)) Add("configuration", ConfigurationName);
        if (Authentication != PsRemoteAuthentication.Default) Add("auth", Authentication.ToString().ToLowerInvariant());
        if (Credential == PsRemoteCredentialKind.Prompt) Add("credential", "prompt");
        else if (Credential == PsRemoteCredentialKind.Secret) Add("credential", "secret:" + CredentialSecret);
        if (OpenTimeoutSeconds is { } open) Add("opentimeout", open.ToString(CultureInfo.InvariantCulture));
        if (OperationTimeoutSeconds is { } op) Add("operationtimeout", op.ToString(CultureInfo.InvariantCulture));
        if (IdleTimeoutSeconds is { } idle) Add("idletimeout", idle.ToString(CultureInfo.InvariantCulture));
        if (Proxy != PsRemoteProxy.Default) Add("proxy", ProxyName(Proxy));
        if (!string.IsNullOrEmpty(KeyFile)) Add("keyfile", KeyFile);
        if (includeSession && SessionInstanceId is { } id) Add("session", id.ToString("D"));
        return q.ToString();
    }

    /// <summary>The wire spelling of a transport: <c>wsman</c>, <c>ssh</c>.</summary>
    public static string TransportName(PsRemoteTransport transport) =>
        transport == PsRemoteTransport.WSMan ? "wsman" : "ssh";

    private static string ProxyName(PsRemoteProxy proxy) => proxy switch
    {
        PsRemoteProxy.None => "none",
        PsRemoteProxy.InternetExplorer => "ie",
        PsRemoteProxy.WinHttp => "winhttp",
        PsRemoteProxy.AutoDetect => "auto",
        _ => "default",
    };

    /// <summary>
    /// A BeagleTerm secret name, as the vault accepts one (a portable environment variable name).
    /// Mirrors <c>SecretRules.IsValidName</c> in the daemon, which owns the vault.
    /// </summary>
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex SecretNamePattern();

    /// <summary>Whether <paramref name="name"/> can name a BeagleTerm secret.</summary>
    public static bool IsValidSecretName(string? name) => name is not null && SecretNamePattern().IsMatch(name);

    // A session configuration name as Register-PSSessionConfiguration accepts one.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,127}$")]
    private static partial Regex ConfigurationNamePattern();

    /// <summary>Parses <c>psremote://…</c>. Throws <see cref="ArgumentException"/> naming what is wrong.</summary>
    internal static PsRemoteTransportConfig ParseUri(string hostUri)
    {
        var rest = hostUri[(Scheme.Length + 3)..];
        var queryAt = rest.IndexOf('?');
        var authority = (queryAt >= 0 ? rest[..queryAt] : rest).TrimEnd('/');
        var query = queryAt >= 0 ? rest[(queryAt + 1)..] : "";
        if (authority.Length == 0)
            throw new ArgumentException("A psremote:// URI needs a host: psremote://[user@]host[:port]");

        var (hostname, port, username) = ParseHostUri(authority);
        if (username is { Length: 0 }) username = null;

        return new PsRemoteTransportConfig { Hostname = hostname, Port = port, Username = Unescape(username) }
            .WithOptions(query);
    }

    private static string? Unescape(string? value) => value is null ? null : System.Uri.UnescapeDataString(value);

    /// <summary>
    /// This config with the options of <paramref name="query"/> (the URI query syntax, no leading
    /// <c>?</c>) applied and the result validated. The one reader of the option spelling: the URI
    /// and a saved profile both come through here.
    /// </summary>
    public PsRemoteTransportConfig WithOptions(string? query)
    {
        var config = this;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = (eq >= 0 ? pair[..eq] : pair).ToLowerInvariant();
            var value = eq >= 0 ? System.Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
            if (!seen.Add(key))
                throw new ArgumentException($"psremote:// names '{key}' more than once");
            config = key switch
            {
                "transport" => config with { Transport = ParseTransport(value) },
                "ssl" => config with { UseSsl = ParseFlag(key, value) },
                "skipca" => config with { SkipCaCheck = ParseFlag(key, value) },
                "skipcn" => config with { SkipCnCheck = ParseFlag(key, value) },
                "skiprevocation" => config with { SkipRevocationCheck = ParseFlag(key, value) },
                "configuration" => config with { ConfigurationName = value.Length == 0 ? null : value },
                "auth" => config with { Authentication = ParseAuthentication(value) },
                "credential" => WithCredential(config, value),
                "opentimeout" => config with { OpenTimeoutSeconds = ParseSeconds(key, value) },
                "operationtimeout" => config with { OperationTimeoutSeconds = ParseSeconds(key, value) },
                "idletimeout" => config with { IdleTimeoutSeconds = ParseSeconds(key, value, MinIdleTimeoutSeconds, MaxIdleTimeoutSeconds) },
                "proxy" => config with { Proxy = ParseProxy(value) },
                "session" => config with { SessionInstanceId = ParseSession(value) },
                "keyfile" when value.Length > 0 => config with { KeyFile = value },
                "keyfile" => throw new ArgumentException("psremote:// keyfile= needs a path"),
                _ => throw new ArgumentException($"psremote:// does not understand '{key}'"),
            };
        }
        return config.Validated();
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> for a combination no connect could honour, so it is
    /// refused when it is named rather than at connect.
    /// </summary>
    public PsRemoteTransportConfig Validated()
    {
        if (string.IsNullOrWhiteSpace(Hostname))
            throw new ArgumentException("A PowerShell remoting connection needs a host");
        if (Port is < 1 or > 65535)
            throw new ArgumentException($"Invalid port: {Port}");
        if (Credential == PsRemoteCredentialKind.Secret && !IsValidSecretName(CredentialSecret))
            throw new ArgumentException("credential=secret:NAME needs a BeagleTerm secret name (letters, digits, _)");
        if (ConfigurationName is { } cfg && !ConfigurationNamePattern().IsMatch(cfg))
            throw new ArgumentException("configuration= must be a session configuration name");

        if (Transport == PsRemoteTransport.Ssh)
        {
            // SSH remoting authenticates with keys; the WinRM-only knobs would be silently ignored,
            // and an option that is named and ignored is a setting the user believes is in force.
            if (Credential != PsRemoteCredentialKind.Default)
                throw new ArgumentException(
                    "PowerShell remoting over SSH authenticates with your SSH keys or agent; " +
                    "a password credential is for transport=wsman");
            if (UseSsl || SkipsCertificateChecks || ConfigurationName is not null
                || Authentication != PsRemoteAuthentication.Default || Proxy != PsRemoteProxy.Default
                || OperationTimeoutSeconds is not null || IdleTimeoutSeconds is not null || SessionInstanceId is not null)
                throw new ArgumentException(
                    "ssl, certificate checks, configuration, auth, proxy, operationtimeout, idletimeout and session " +
                    "apply to transport=wsman only");
        }
        else if (Transport == PsRemoteTransport.WSMan && !string.IsNullOrEmpty(KeyFile))
        {
            throw new ArgumentException("keyfile= applies to transport=ssh only");
        }

        if (SkipsCertificateChecks && !UseSsl)
            throw new ArgumentException("skipca, skipcn and skiprevocation apply to ssl=1 connections only");
        return this;
    }

    private static PsRemoteTransport ParseTransport(string value) => value.ToLowerInvariant() switch
    {
        "wsman" or "winrm" => PsRemoteTransport.WSMan,
        "ssh" => PsRemoteTransport.Ssh,
        _ => throw new ArgumentException($"psremote:// transport must be wsman or ssh, not '{value}'"),
    };

    private static PsRemoteAuthentication ParseAuthentication(string value) => value.ToLowerInvariant() switch
    {
        "" or "default" => PsRemoteAuthentication.Default,
        "negotiate" => PsRemoteAuthentication.Negotiate,
        "kerberos" => PsRemoteAuthentication.Kerberos,
        "credssp" => throw new ArgumentException(
            "CredSSP is not offered: it delegates your credential to the remote host. " +
            "Use Kerberos constrained delegation or a JEA endpoint for a second hop."),
        "basic" => throw new ArgumentException(
            "Basic authentication sends the password to the host as is; use negotiate or kerberos"),
        _ => throw new ArgumentException($"psremote:// auth must be default, negotiate or kerberos, not '{value}'"),
    };

    private static PsRemoteProxy ParseProxy(string value) => value.ToLowerInvariant() switch
    {
        "" or "default" => PsRemoteProxy.Default,
        "none" => PsRemoteProxy.None,
        "ie" => PsRemoteProxy.InternetExplorer,
        "winhttp" => PsRemoteProxy.WinHttp,
        "auto" => PsRemoteProxy.AutoDetect,
        _ => throw new ArgumentException($"psremote:// proxy must be none, ie, winhttp or auto, not '{value}'"),
    };

    private static bool ParseFlag(string key, string value) => value.ToLowerInvariant() switch
    {
        "" or "1" or "true" or "yes" => true,
        "0" or "false" or "no" => false,
        _ => throw new ArgumentException($"psremote:// {key}= must be 1 or 0"),
    };

    private static int ParseSeconds(string key, string value, int min = 1, int max = MaxTimeoutSeconds)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < min || seconds > max)
            throw new ArgumentException($"psremote:// {key}= must be a number of seconds from {min} to {max}");
        return seconds;
    }

    private static Guid ParseSession(string value) =>
        Guid.TryParse(value, out var id) && id != Guid.Empty
            ? id
            : throw new ArgumentException("psremote:// session= must be a session instance id");

    /// <summary>
    /// Reads a credential source: <c>default</c>, <c>prompt</c>, or <c>secret:NAME</c>.
    /// </summary>
    public static (PsRemoteCredentialKind Kind, string? Secret) ParseCredentialSource(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Equals("default", StringComparison.OrdinalIgnoreCase))
            return (PsRemoteCredentialKind.Default, null);
        if (value.Equals("prompt", StringComparison.OrdinalIgnoreCase))
            return (PsRemoteCredentialKind.Prompt, null);
        if (value.StartsWith("secret:", StringComparison.OrdinalIgnoreCase))
            return (PsRemoteCredentialKind.Secret, value[7..]);
        throw new ArgumentException("credential must be default, prompt or secret:NAME");
    }

    private static PsRemoteTransportConfig WithCredential(PsRemoteTransportConfig config, string value)
    {
        var (kind, secret) = ParseCredentialSource(value);
        return config with { Credential = kind, CredentialSecret = secret };
    }
}
