using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

// Pure connection-identity / URI-parsing / config-record logic (dROA7H1iEnji), moved into
// BeagleTerm.Core so shared connection models are reusable without dragging the desktop
// app's transport implementations into Core. Concrete bridges/transports + the persisted
// ConnectionProfile factory (TransportConfigProfileFactory) stay in BeagleTerm. Namespace is
// unchanged (BeagleTerm.Pty.Transport) so existing consumers resolve without edits.

/// <summary>
/// Resolved SSH config for a host alias. Fields are null when not specified in config.
/// </summary>
public sealed record SshHostConfig
{
    public string? HostName { get; init; }
    public string? User { get; init; }
    public int? Port { get; init; }
    public IReadOnlyList<string>? IdentityFiles { get; init; }
    public string? ProxyJump { get; init; }

    /// <summary>
    /// The auth policy a <c>Host</c> block implies: the config's own choices — the agent, the
    /// default keys, the block's <c>IdentityFile</c>s added to them — exactly as <c>ssh &lt;alias&gt;</c>
    /// reads it. An <c>IdentityFile</c> line ADDS an identity in OpenSSH; it does not imply
    /// <c>IdentitiesOnly</c> or rule out a password, and a block that wants either says so in
    /// directives the SSH client reads from the config itself.
    ///
    /// <para>
    /// This is the ONE answer to "how does a host named by the SSH config authenticate", and every
    /// path that turns a block into a config asks it: <see cref="TransportConfig.Parse(string?)"/>
    /// of a URI or bare alias, the profile import, and an imported profile's connect. The import
    /// used to decide on its own that a block naming an <c>IdentityFile</c> was a key-file
    /// profile, while a parse of the same alias said agent — so the host watch connected the
    /// imported profile under one policy, the desktop's own connect asked under the other, and
    /// <c>WorkspaceConnectionManager.AuthPolicyConflict</c> refused the desktop: "already open
    /// using a key file". The refusal was right; the two producers were wrong to differ.
    /// </para>
    /// </summary>
    public static SshAuthMethod ImpliedAuthMethod => SshAuthMethod.Agent;

    /// <summary><see cref="ImpliedAuthMethod"/> as a profile stores it.</summary>
    public static string ImpliedAuthMethodProfileValue => "agent";
}

/// <summary>
/// Base class for transport-specific configuration.
/// Null config means local transport.
/// </summary>
public abstract record TransportConfig
{
    /// <summary>The connection key every local session server shares.</summary>
    public const string LocalConnectionKey = "local";

    // -- Identity ------------------------------------------------------------------------------
    //
    // What a config IS — its kind, the key its connection is shared under, the URI that names it,
    // the label a person sees — is answered here and nowhere else. Each of these used to be a
    // `config switch` copied into whichever service needed it (the two connection managers, the
    // PTY transport, the session context, the transport registry), and the copies drifted: one
    // keyed a local config as "local" and another as null, and the WSL default distro was
    // "default", "wsl" or "WSL" depending on the file. A new transport kind now has one place to
    // answer, and a caller has nothing to switch on.

    /// <summary>The kind name the frontend and persisted records use: local, wsl, workspace, ssh, docker.</summary>
    public abstract string Kind { get; }

    /// <summary>
    /// The key the connection to this config's SESSION SERVER is shared under, and the
    /// <c>connectionKey</c> its state changes are reported with. Null for a transport that has no
    /// session server behind it (raw <c>ssh://</c>, <c>docker://</c>).
    /// </summary>
    public virtual string? ConnectionKey => null;

    /// <summary>
    /// The URI that parses back to this config (<see cref="Parse(string?)"/>), in the form the
    /// frontend sends on <c>sm:connect</c>. Null for local, which is named by its kind alone.
    /// </summary>
    public virtual string? Uri => null;

    /// <summary>The host as a person names it: a hostname, a distro, a container.</summary>
    public abstract string HostLabel { get; }

    /// <summary>
    /// The host an SSH connect goes to once <c>~/.ssh/config</c> has named it, or null for a transport that
    /// dials none. <see cref="ConnectionKey"/> keeps the name the user gave, so one machine reached by its
    /// alias and by its address has two keys; what says they are one is where they go
    /// (<see cref="EndpointAt"/>).
    /// </summary>
    public virtual string? DialedHost => null;

    /// <summary>Who and where a connect to <paramref name="address"/> of this host is: equal for two configs of one login.</summary>
    public virtual string? EndpointAt(string address) => null;

    /// <summary>
    /// The COMPUTER this config reaches, as a person names it — the one decision behind every host
    /// name the page prints (<see cref="ComputerName"/>). <paramref name="reportedHostName"/> is what
    /// the host's own daemon said it is called (<c>hostName</c> on <c>sm.connect</c> / <c>health</c>;
    /// an older daemon's <c>env.hostname</c>). The base rule, for a host reached over the network:
    /// the reported name, else the SSH-config alias it was connected by, else the label (the
    /// address or DNS name it was reached at) — so an address is printed only when nothing better
    /// is known. This computer and a WSL distro on it are named after this computer, so a Windows
    /// machine and its distros read as one computer.
    /// </summary>
    public virtual string ComputerNameFor(string? reportedHostName)
        => ComputerName.Normalize(reportedHostName) is { } name && !ComputerName.IsAddress(name)
            ? name
            : NameItWasReachedBy ?? HostLabel;

    /// <summary>A name the user reached the host by that is not an address (an SSH alias), or null.</summary>
    protected virtual string? NameItWasReachedBy => null;

    /// <summary>
    /// True when the session server that serves this config is THIS computer's own daemon: a local
    /// config, and a channel the local daemon holds open to another host on the session's behalf
    /// (<see cref="PsRemoteTransportConfig"/> — the daemon owns the remote runspace, so it survives
    /// a GUI reload like any other session). Which bridge manager to use, whether secrets are lent
    /// to a remote daemon, whether the daemon is asked for a local session — all follow from this
    /// one answer, never from the config's type.
    /// </summary>
    public virtual bool ServedByLocalDaemon => false;

    /// <summary>
    /// Null when the session server that serves this config runs on the host the config reaches, so a path of that host
    /// is a path the server can open. Otherwise why files, folders, repositories and agents cannot be had there, in words
    /// for the user: the server is on another computer, where the same path is another file. Whoever opens something by
    /// path for a session asks this first (<see cref="HostWorkUnavailableException.ThrowIfRefused"/>); running commands
    /// in the session never does.
    /// </summary>
    public virtual string? HostWorkRefusal => null;

    /// <summary>
    /// True when the host this config reaches runs on THIS computer's hardware: the local machine, and
    /// a WSL distro (its VM shares this machine's cores and memory). What pairs a distro with the
    /// computer it runs on when resources are shown — asked here, never inferred from the config's type.
    /// </summary>
    public virtual bool RunsOnThisComputer => ServedByLocalDaemon;

    /// <summary>
    /// <c>scheme://[user@]host[:port]</c>. The port is left out when nothing named it, so the URI
    /// parses back to a config that still leaves it to <c>~/.ssh/config</c> — one that pinned the
    /// placeholder 22 would turn a restore or a re-adopt into a connect to :22. An IPv6 literal is
    /// bracketed, or the URI would not parse back at all.
    /// </summary>
    private protected static string SshStyleUri(string scheme, string? username, string hostname, int? port)
        => $"{scheme}://{(username is not null ? $"{username}@" : "")}" +
           $"{(hostname.Contains(':') ? $"[{hostname}]" : hostname)}{(port is { } p ? $":{p}" : "")}";

    /// <summary>
    /// Parse a host URI string into the appropriate TransportConfig.
    /// Returns null for local transport. Resolves bare aliases and enriches
    /// SSH/Workspace URIs via ~/.ssh/config.
    /// </summary>
    /// <remarks>
    /// Supported formats:
    ///   null / "local"                  -> null (local)
    ///   "devbox"                        -> resolved via SSH config -> SshTransportConfig
    ///   "ssh://user@host:port"          -> SshTransportConfig (enriched by SSH config)
    ///   "user@host"                     -> SshTransportConfig (enriched by SSH config)
    ///   "workspace://user@host:port"    -> WorkspaceTransportConfig (enriched by SSH config)
    ///   "mosh://user@host:port"         -> MoshTransportConfig (enriched by SSH config)
    ///   "docker://container"            -> DockerTransportConfig
    ///   "wsl://distro"                  -> WslTransportConfig
    /// </remarks>
    public static TransportConfig? Parse(string? hostUri)
        => Parse(hostUri, sshConfigPath: null);

    /// <summary>
    /// Parse with an explicit SSH config path (for testing).
    /// </summary>
    public static TransportConfig? Parse(string? hostUri, string? sshConfigPath)
    {
        if (string.IsNullOrWhiteSpace(hostUri) || hostUri == "local")
            return null;

        // SSH: ssh://user@host:port or ssh://alias
        if (hostUri.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            var (hostname, port, username) = ParseHostUri(hostUri[6..]);
            var config = new SshTransportConfig
            {
                Hostname = hostname,
                Port = port ?? 22,
                PortIsDefaulted = port is null,
                Username = username
            };
            return ApplySshConfig(config, hostname, port, sshConfigPath);
        }

        // Workspace: workspace://user@host:port (remote dev server over SSH)
        if (hostUri.StartsWith("workspace://", StringComparison.OrdinalIgnoreCase))
        {
            var (hostname, port, username) = ParseHostUri(hostUri[12..]);
            var config = new WorkspaceTransportConfig
            {
                Hostname = hostname,
                Port = port ?? 22,
                PortIsDefaulted = port is null,
                Username = username,
                AskBeforeTrustingNewHostKey =
                    HostInputResolver.BlockNaming(hostname, port, ListSshHostsOrNone(sshConfigPath)) is null
            };
            return WithKnownAs(ApplySshConfig(config, hostname, port, sshConfigPath), sshConfigPath);
        }

        // Mosh: mosh://user@host:port, where the port is SSH's
        if (hostUri.StartsWith(MoshTransportConfig.Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            var (hostname, port, username) = ParseHostUri(hostUri[(MoshTransportConfig.Scheme.Length + 3)..].TrimEnd('/'));
            var config = new MoshTransportConfig
            {
                Hostname = hostname,
                Port = port ?? 22,
                PortIsDefaulted = port is null,
                Username = username,
                AskBeforeTrustingNewHostKey =
                    HostInputResolver.BlockNaming(hostname, port, ListSshHostsOrNone(sshConfigPath)) is null
            };
            return ApplySshConfig(config, hostname, port, sshConfigPath);
        }

        // Docker: docker://container
        if (hostUri.StartsWith("docker://", StringComparison.OrdinalIgnoreCase))
        {
            var container = hostUri[9..].Trim('/');
            if (string.IsNullOrEmpty(container))
                throw new ArgumentException("Docker container name is required");
            return new DockerTransportConfig { Container = container };
        }

        // WSL: wsl://distro
        if (hostUri.StartsWith("wsl://", StringComparison.OrdinalIgnoreCase))
        {
            var distro = hostUri[6..].Trim('/');
            return new WslTransportConfig
            {
                Distro = string.IsNullOrEmpty(distro) ? null : distro
            };
        }

        // PowerShell remoting: psremote://[user@]host[:port][?transport=ssh|wsman&...]
        if (hostUri.StartsWith(PsRemoteTransportConfig.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            return PsRemoteTransportConfig.ParseUri(hostUri);

        // Any other scheme is not a transport. Reject it before alias resolution: a user's
        // `Host *` block would otherwise accept "ftp://server" as an SSH alias.
        if (hostUri.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException(
                "Unsupported host URI scheme. Use ssh://, workspace://, mosh://, wsl://, docker:// or psremote://.");

        // Bare user@host format -> SSH
        if (hostUri.Contains('@'))
        {
            var (hostname, port, username) = ParseHostUri(hostUri);
            var config = new SshTransportConfig
            {
                Hostname = hostname,
                Port = port ?? 22,
                PortIsDefaulted = port is null,
                Username = username
            };
            return ApplySshConfig(config, hostname, port, sshConfigPath);
        }

        // Bare alias (no @, no scheme) -> resolve via SSH config
        return ResolveBareAlias(hostUri, sshConfigPath);
    }

    /// <summary>
    /// Lists SSH Host entries from ~/.ssh/config suitable for UI display.
    /// Returns (alias, resolved config) pairs, each alias once. Skips wildcard and negated patterns.
    /// </summary>
    internal static IReadOnlyList<(string Alias, SshHostConfig Config)> ListSshHosts(
        string? sshConfigPath = null)
    {
        sshConfigPath ??= DefaultSshConfigPath();
        if (!File.Exists(sshConfigPath))
            return [];

        return SshConfigReader.ListHosts(File.ReadAllLines(sshConfigPath),
            Path.GetDirectoryName(Path.GetFullPath(sshConfigPath)) ?? ".");
    }

    private static IReadOnlyList<(string Alias, SshHostConfig Config)> ListSshHostsOrNone(string? sshConfigPath)
    {
        try { return ListSshHosts(sshConfigPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Resolves a bare alias (e.g., "devbox") through SSH config.
    /// </summary>
    private static TransportConfig ResolveBareAlias(string alias, string? sshConfigPath)
    {
        var resolved = SshConfigReader.Resolve(alias, sshConfigPath);
        if (resolved is null)
            throw new ArgumentException(
                $"Unknown host alias '{alias}'. " +
                "Add a Host entry in ~/.ssh/config or use an explicit URI (ssh://user@host).");

        var hostname = resolved.HostName ?? alias;
        var port = resolved.Port ?? 22;

        if (port < 1 || port > 65535)
            throw new ArgumentException($"Invalid SSH port: {port}");

        return new SshTransportConfig
        {
            Hostname = hostname,
            Port = port,
            PortIsDefaulted = resolved.Port is null,
            Username = resolved.User,
            AuthMethod = SshHostConfig.ImpliedAuthMethod,
            IdentityFiles = resolved.IdentityFiles
        };
    }

    /// <summary>
    /// Enriches an SSH or Workspace config with SSH config values.
    /// URI-explicit values win; SSH config fills gaps. Only an UNSPECIFIED port
    /// (null) can be overridden; an explicit :22 is the user's choice and wins.
    ///
    /// <para>
    /// <see cref="SshConfigReader"/> reads the <c>Host</c> blocks of one file — no <c>Include</c>,
    /// no <c>Match</c> — so a port it does not find is not proof the config has none. Such a port
    /// stays <see cref="SshEndpointConfig.PortIsDefaulted"/>, and the connect leaves it to
    /// the SSH client's own reading of the whole config instead of pinning 22.
    /// </para>
    /// </summary>
    private static TransportConfig ApplySshConfig(TransportConfig config, string hostname,
        int? parsedPort, string? sshConfigPath)
    {
        var resolved = SshConfigReader.Resolve(hostname, sshConfigPath);
        if (resolved is null)
            return config;

        bool portIsDefault = parsedPort is null;

        if (config is not SshEndpointConfig endpoint)
            return config;

        var filled = endpoint with
        {
            Hostname = resolved.HostName ?? endpoint.Hostname,
            Port = portIsDefault && resolved.Port.HasValue ? resolved.Port.Value : endpoint.Port,
            PortIsDefaulted = portIsDefault && !resolved.Port.HasValue,
            Username = endpoint.Username ?? resolved.User,
            // A URI carries no auth policy, so the block's is the one there is.
            AuthMethod = SshHostConfig.ImpliedAuthMethod,
            IdentityFiles = endpoint.IdentityFiles ?? resolved.IdentityFiles
        };
        if (endpoint is SshTransportConfig)
            return filled;

        return filled with
        {
            // The name the user gave, kept beside the address it resolved to: the connect
            // evaluates `Match originalhost` against it, as `ssh <alias>` does.
            HostAlias = resolved.HostName is { } hn
                && !string.Equals(hn, endpoint.Hostname, StringComparison.OrdinalIgnoreCase)
                ? endpoint.Hostname : endpoint.HostAlias,
            ProxyJump = endpoint.ProxyJump ?? resolved.ProxyJump
        };
    }

    /// <summary>
    /// A workspace reached at an ADDRESS (<c>workspace://beagle@192.0.2.7</c>, typed by hand) is
    /// labelled by the <c>~/.ssh/config</c> alias whose <c>HostName</c> is that address, when one
    /// is: the name the user knows the machine by. Only the label changes — the connection key, the
    /// URI and the destination stay on the address, because the user did not connect by the alias
    /// (and <c>Match originalhost</c> must not evaluate as though they had). An alias whose
    /// <c>User</c> or <c>Port</c> disagrees with the URI's is a different login and is not taken.
    /// </summary>
    private static TransportConfig WithKnownAs(TransportConfig config, string? sshConfigPath)
    {
        if (config is not WorkspaceTransportConfig { HostAlias: null } ws || !ComputerName.IsAddress(ws.Hostname))
            return config;
        IReadOnlyList<(string Alias, SshHostConfig Config)> hosts;
        try
        {
            hosts = ListSshHosts(sshConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return config;
        }
        foreach (var (alias, host) in hosts)
        {
            if (!string.Equals(host.HostName, ws.Hostname, StringComparison.OrdinalIgnoreCase)) continue;
            if (ws.Username is not null && host.User is not null && !string.Equals(ws.Username, host.User, StringComparison.Ordinal)) continue;
            if (!ws.PortIsDefaulted && host.Port is { } p && p != ws.Port) continue;
            if (ComputerName.IsAddress(alias) || alias.Contains('.')) continue;
            return ws with { KnownAs = alias };
        }
        return config;
    }

    private protected static (string Hostname, int? Port, string? Username) ParseHostUri(string hostPart)
    {
        string? username = null;
        string hostname;
        int? port = null;

        var atIndex = hostPart.IndexOf('@');
        if (atIndex >= 0)
        {
            username = hostPart[..atIndex];
            hostPart = hostPart[(atIndex + 1)..];
        }

        // Handle IPv6 addresses in brackets
        if (hostPart.StartsWith('['))
        {
            var closeBracket = hostPart.IndexOf(']');
            if (closeBracket < 0)
                throw new ArgumentException("Invalid IPv6 address format");
            hostname = hostPart[1..closeBracket];
            var afterBracket = hostPart[(closeBracket + 1)..];
            if (afterBracket.StartsWith(':'))
                port = ParsePort(afterBracket[1..]);
            else if (afterBracket.Length > 0)
                throw new ArgumentException("Invalid IPv6 address format");
        }
        else
        {
            var colonIndex = hostPart.IndexOf(':');
            if (colonIndex >= 0)
            {
                hostname = hostPart[..colonIndex];
                port = ParsePort(hostPart[(colonIndex + 1)..]);
            }
            else
            {
                hostname = hostPart;
            }
        }

        if (string.IsNullOrEmpty(hostname))
            throw new ArgumentException("SSH hostname is required");

        return (hostname, port, username);
    }

    private static int ParsePort(string text)
    {
        if (!int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port)
            || port < 1 || port > 65535)
            throw new ArgumentException($"Invalid SSH port: '{text}'");
        return port;
    }

    internal static string DefaultSshConfigPath()
    {
        var testConfig = Environment.GetEnvironmentVariable("BEAGLETERM_SSH_CONFIG");
        if (!string.IsNullOrWhiteSpace(testConfig))
            return Path.GetFullPath(testConfig);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".ssh", "config");
    }
}

/// <summary>
/// A host reached by signing in over SSH: where it is, who signs in and how. What every config the SSH client dials
/// has in common, whatever it then opens there, so the dial (<c>SshClientDialer</c>) asks for this and not for a kind.
/// </summary>
public abstract record SshEndpointConfig : TransportConfig
{
    public required string Hostname { get; init; }

    /// <summary>
    /// The port as identity knows it: the URI's when it named one, else the alias's <c>Host</c>
    /// block's <c>Port</c> as <see cref="TransportConfig.Parse(string?)"/> reads it, else 22 — and
    /// in that last case <see cref="PortIsDefaulted"/> says the 22 is a placeholder.
    /// </summary>
    public int Port { get; init; } = 22;

    /// <summary>
    /// True when nothing named <see cref="Port"/> — not the URI, not the <c>Host</c> block the
    /// parse read — so its 22 is a placeholder. The connect then gives the SSH client no port
    /// (<c>SshDestinationBuilder</c>) and the client takes one from its own reading of
    /// <c>~/.ssh/config</c> (<c>Match</c>, <c>Include</c>), else 22: OpenSSH's order. False — the
    /// default, so a config built by hand connects where it says — pins <see cref="Port"/>, as
    /// <c>ssh -p</c> does.
    /// </summary>
    public bool PortIsDefaulted { get; init; }

    public string? Username { get; init; }
    public SshAuthMethod AuthMethod { get; init; } = SshAuthMethod.Agent;
    public IReadOnlyList<string>? IdentityFiles { get; init; }

    /// <summary>
    /// The <c>~/.ssh/config</c> alias this destination was named by, when it was named by one
    /// whose <c>HostName</c> resolved it to <see cref="Hostname"/> — an imported profile's
    /// <c>SshConfigHost</c>, or the alias a <c>workspace://box</c> URI parsed through. Null when
    /// the host was given directly.
    ///
    /// <para>
    /// It is provenance, not identity: <see cref="TransportConfig.ConnectionKey"/> and <see cref="TransportConfig.Uri"/> stay on
    /// the resolved host, and the destination the SSH client is handed stays
    /// <see cref="Hostname"/> (see <c>SshDestinationBuilder</c> for why the alias is never given to
    /// the client). What it is for is the config evaluation OpenSSH would run against the alias:
    /// <c>Match originalhost box</c> and <c>%h</c> in a <c>Match exec</c> name the alias, and
    /// evaluating them against the resolved address silently took a different route than
    /// <c>ssh box</c> does.
    /// </para>
    /// </summary>
    public string? HostAlias { get; init; }

    /// <summary>
    /// The alias's <c>ProxyJump</c>, as its <c>Host</c> block names it. The connect is handed the
    /// resolved <see cref="Hostname"/>, so the alias's own block never applies to it and the jump
    /// would be skipped; it is carried here and given to the client explicitly.
    /// </summary>
    public string? ProxyJump { get; init; }

    /// <summary>
    /// True for a host typed by hand: no <c>~/.ssh/config</c> Host block names it (by alias, or
    /// by its address and port — <see cref="HostInputResolver.BlockNaming"/>). Its first host key
    /// is then shown to the person and trusted only when they say so, instead of on sight; a
    /// block-named host keeps trust-on-first-use. Set by <see cref="TransportConfig.Parse(string?)"/>;
    /// false (the old behaviour) for a config built any other way.
    /// </summary>
    public bool AskBeforeTrustingNewHostKey { get; init; }
}

/// <summary>
/// SSH transport configuration: a raw shell channel. A parse leaves <see cref="SshEndpointConfig.HostAlias"/>,
/// <see cref="SshEndpointConfig.ProxyJump"/> and <see cref="SshEndpointConfig.AskBeforeTrustingNewHostKey"/> unset for it.
/// </summary>
public sealed record SshTransportConfig : SshEndpointConfig
{
    public override string Kind => "ssh";
    public override string? Uri => SshStyleUri("ssh", Username, Hostname, PortIsDefaulted ? null : Port);
    public override string HostLabel => Hostname;
}

/// <summary>Remote workspace transport configuration (SSH-based dev server).</summary>
public sealed record WorkspaceTransportConfig : SshEndpointConfig
{
    public string? ServerVersion { get; init; }

    public override string Kind => "workspace";

    /// <summary>
    /// What a list names this destination by (Recent): the <c>~/.ssh/config</c> alias it was named
    /// through, else <c>user@host</c> (or the host alone when no user was given), with the port only
    /// when one was spelled out and is not 22. Never the URI.
    /// </summary>
    public string ShortLabel
    {
        get
        {
            if (HostAlias is { Length: > 0 } alias) return alias;
            var host = Hostname.Contains(':') ? $"[{Hostname}]" : Hostname;
            var user = Username is { Length: > 0 } u ? u + "@" : "";
            var port = !PortIsDefaulted && Port != 22 ? $":{Port}" : "";
            return user + host + port;
        }
    }

    /// <summary>
    /// Always carries the port and a user: two configs for one host that differ only in whether
    /// the user was spelled out must share a connection, not open two.
    ///
    /// <para>
    /// The port is <see cref="Port"/> — the parse-time reading — even when it is a placeholder.
    /// It has to be: the key is what a second connect is matched against and what state is
    /// reported under, before any connect has resolved anything. Every producer takes it from the
    /// same parse (a URI; a profile through the same record; the frontend from the key the backend
    /// sends), so it stays one key per named destination. Where the port lives somewhere the parse
    /// does not read (an <c>Include</c>d file, a <c>Match</c> block) the key says :22 while the
    /// connect goes to the config's port: a stable label on a correct connection, not a second host.
    /// </para>
    /// </summary>
    public override string? ConnectionKey => $"{Username ?? Environment.UserName}@{HostAlias ?? Hostname}:{Port}";
    public override string? DialedHost => Hostname;
    public override string? EndpointAt(string address) => $"{Username ?? Environment.UserName}@{address.ToLowerInvariant()}:{Port}";
    public override string? Uri => SshStyleUri("workspace", Username, HostAlias ?? Hostname, PortIsDefaulted ? null : Port);

    /// <summary>
    /// The <c>~/.ssh/config</c> alias whose <c>HostName</c> is <see cref="Hostname"/>, for a host
    /// given directly as an address (<see cref="TransportConfig"/>'s <c>WithKnownAs</c>). A label
    /// only: it is not in <see cref="ConnectionKey"/>, <see cref="Uri"/> or the destination.
    /// </summary>
    public string? KnownAs { get; init; }

    public override string HostLabel => KnownAs ?? Hostname;
    protected override string? NameItWasReachedBy => (ComputerName.IsAddress(HostAlias) ? null : HostAlias) ?? KnownAs;
}

public enum SshAuthMethod
{
    Agent,
    KeyFile,
    Password
}

/// <summary>Docker exec transport configuration.</summary>
public sealed record DockerTransportConfig : TransportConfig
{
    public required string Container { get; init; }
    public string? DockerHost { get; init; }

    public override string Kind => "docker";
    public override string? Uri => $"docker://{Container}";
    public override string HostLabel => Container;

    /// <summary>A container is named by itself: the daemon behind it, if any, is not its computer.</summary>
    public override string ComputerNameFor(string? reportedHostName) => Container;
}

/// <summary>WSL transport configuration.</summary>
public sealed record WslTransportConfig : TransportConfig
{
    /// <summary>WSL distribution name. Null means default distribution.</summary>
    public string? Distro { get; init; }

    /// <summary>What the default distribution is called wherever a name is needed.</summary>
    public const string DefaultDistroKey = "default";

    public override string Kind => "wsl";
    public override string? ConnectionKey => Distro ?? DefaultDistroKey;
    /// <summary>
    /// <c>wsl://</c> with no name, not <c>wsl://default</c>: null means "whichever distro is the
    /// default", and a distro literally named "default" is a different thing.
    /// </summary>
    public override string? Uri => Distro is not null ? $"wsl://{Distro}" : "wsl://";
    public override string HostLabel => Distro ?? "WSL";
    public override bool RunsOnThisComputer => true;

    /// <summary>
    /// <c>basebox (WSL Ubuntu-24.04)</c>: a distro runs on this computer, so it is named after it —
    /// the Windows machine and its distros read as one computer. The distro's own host name is not
    /// asked; <c>wsl.conf</c> can set it to anything.
    /// </summary>
    public override string ComputerNameFor(string? reportedHostName)
        => Distro is { Length: > 0 } d ? $"{ComputerName.Current} (WSL {d})" : $"{ComputerName.Current} (WSL)";
}

/// <summary>Local SessionServer transport configuration (TCP on 127.0.0.1).</summary>
public sealed record LocalTransportConfig : TransportConfig
{
    /// <summary>The <see cref="TransportConfig.Kind"/> of a local config, and of no config at all.</summary>
    public const string LocalKind = "local";

    public override string Kind => LocalKind;
    public override string? ConnectionKey => LocalConnectionKey;
    public override string HostLabel => "local";
    public override bool ServedByLocalDaemon => true;

    /// <summary>This computer's own name, whatever the daemon reports.</summary>
    public override string ComputerNameFor(string? reportedHostName) => ComputerName.Current;
}

/// <summary>
/// Reads ~/.ssh/config to resolve Host aliases to connection parameters.
/// Used for UI display (alias resolution, host listing). Actual SSH connections
/// use Tmds.Ssh's native SshConfigSettings which handles ProxyJump, Include,
/// Match, and other advanced directives.
/// </summary>
internal static class SshConfigReader
{
    /// <summary>
    /// Resolves an alias against the SSH config file.
    /// Returns null if the config file doesn't exist or no matching Host block is found.
    /// </summary>
    public static SshHostConfig? Resolve(string alias, string? configPath = null)
    {
        configPath ??= TransportConfig.DefaultSshConfigPath();

        if (!File.Exists(configPath))
            return null;

        var lines = ExpandIncludes(File.ReadAllLines(configPath),
            Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".", 0);
        var blocks = ParseBlocks(lines);
        return ApplyMatchingBlocks(alias, blocks);
    }

    /// <summary>
    /// Every concrete alias the config names, resolved, each ONCE (OpenSSH matches host names
    /// case-insensitively). The one listing: the profile import kept a second parser of its own
    /// that skipped Includes (so an alias it listed could resolve differently at connect) and
    /// yielded an alias once per Host line naming it — the duplicate profiles that then made
    /// the next sync throw on its by-alias dictionary.
    /// </summary>
    /// <param name="readIncluded">Reads one included file for a caller with a limit; null reads it whole.</param>
    /// <param name="leaveOut">Included paths a caller does not want touched at all; they are skipped like missing ones.</param>
    internal static IReadOnlyList<(string Alias, SshHostConfig Config)> ListHosts(
        IEnumerable<string> lines, string baseDir, Func<string, string[]>? readIncluded = null, Func<string, bool>? leaveOut = null)
    {
        var blocks = ParseBlocks(ExpandIncludes(lines, baseDir, 0, readIncluded, leaveOut));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = new List<(string, SshHostConfig)>();
        foreach (var block in blocks)
        {
            foreach (var pattern in block.Patterns)
            {
                if (pattern.Contains('*') || pattern.Contains('?') || pattern.StartsWith('!'))
                    continue;
                if (!seen.Add(pattern))
                    continue;

                var config = ApplyMatchingBlocks(pattern, blocks);
                if (config is not null)
                    hosts.Add((pattern, config));
            }
        }
        return hosts;
    }

    private const int MaxIncludeDepth = 16;

    /// <summary>
    /// Replaces each <c>Include</c> line with the lines of the files it names, in place. OpenSSH
    /// includes textually: an included file's directives apply under whatever <c>Host</c> block
    /// the <c>Include</c> sits in, until the file starts a block of its own. Without this a
    /// <c>ProxyJump</c> (or HostName, User, Port) supplied through an Include is invisible here, and
    /// the connect, handed the resolved address, goes straight to the target instead of through
    /// its bastion. Relative paths are taken from the config's directory (<c>~/.ssh</c> for the
    /// user config), as OpenSSH does; a wildcard in the file name expands in lexical order. A
    /// missing file or glob is skipped, as OpenSSH skips it.
    /// </summary>
    internal static IEnumerable<string> ExpandIncludes(IEnumerable<string> lines, string baseDir, int depth,
        Func<string, string[]>? readIncluded = null, Func<string, bool>? leaveOut = null)
    {
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            var (key, value) = trimmed.Length == 0 || trimmed[0] == '#' ? (null, "") : ParseDirective(trimmed);
            if (key is null || !key.Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                yield return raw;
                continue;
            }

            if (depth >= MaxIncludeDepth)
                continue;

            foreach (var spec in SplitIncludeArgs(value))
            {
                foreach (var file in ResolveIncludeFiles(spec, baseDir, leaveOut))
                {
                    string[] included;
                    try { included = (readIncluded ?? File.ReadAllLines)(file); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }

                    foreach (var line in ExpandIncludes(included, baseDir, depth + 1, readIncluded, leaveOut))
                        yield return line;
                }
            }
        }
    }

    /// <summary>Whitespace-separated Include arguments, each optionally double-quoted.</summary>
    private static IEnumerable<string> SplitIncludeArgs(string value)
    {
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var c in value)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && (c == ' ' || c == '\t'))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static IEnumerable<string> ResolveIncludeFiles(string spec, string baseDir, Func<string, bool>? leaveOut)
    {
        var path = ExpandTilde(spec);
        if (!Path.IsPathRooted(path))
            path = Path.Combine(baseDir, path);
        if (leaveOut?.Invoke(path) == true) yield break;

        var dir = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
            yield break;

        if (name.IndexOfAny(['*', '?']) < 0)
        {
            if (File.Exists(path)) yield return path;
            yield break;
        }

        if (!Directory.Exists(dir))
            yield break;

        string[] matches;
        try { matches = Directory.GetFiles(dir, name); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        Array.Sort(matches, StringComparer.Ordinal);
        foreach (var m in matches) yield return m;
    }

    /// <summary>
    /// Parses SSH config lines into blocks. Each block has a set of Host patterns
    /// and a dictionary of directives. Lines before the first Host directive are
    /// treated as Host * (global defaults).
    /// </summary>
    internal static SshConfigBlock[] ParseBlocks(IEnumerable<string> lines)
    {
        var blocks = new List<SshConfigBlock>();
        var currentPatterns = new[] { "*" }; // implicit global block
        var currentDirectives = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();

            if (line.Length == 0 || line[0] == '#')
                continue;

            var (key, value) = ParseDirective(line);
            if (key is null)
                continue;

            // Skip Match blocks entirely (not supported in reader)
            if (key.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                if (currentDirectives.Count > 0)
                    blocks.Add(new SshConfigBlock(currentPatterns, currentDirectives));
                currentPatterns = [];
                currentDirectives = new(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (currentDirectives.Count > 0)
                    blocks.Add(new SshConfigBlock(currentPatterns, currentDirectives));

                currentPatterns = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                currentDirectives = new(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (!currentDirectives.TryGetValue(key, out var existing))
            {
                existing = [];
                currentDirectives[key] = existing;
            }
            existing.Add(value);
        }

        if (currentDirectives.Count > 0)
            blocks.Add(new SshConfigBlock(currentPatterns, currentDirectives));

        return blocks.ToArray();
    }

    /// <summary>
    /// Applies matching blocks to resolve a host alias. First-match-wins per directive,
    /// except IdentityFile which accumulates across all matching blocks.
    /// </summary>
    internal static SshHostConfig? ApplyMatchingBlocks(string alias, SshConfigBlock[] blocks)
    {
        string? hostName = null;
        string? user = null;
        int? port = null;
        List<string>? identityFiles = null;
        string? proxyJump = null;
        bool anyMatch = false;

        foreach (var block in blocks)
        {
            if (!BlockMatchesAlias(block.Patterns, alias))
                continue;

            anyMatch = true;

            if (hostName is null && block.TryGetFirst("HostName", out var hn))
                hostName = hn;

            if (user is null && block.TryGetFirst("User", out var u))
                user = u;

            if (port is null && block.TryGetFirst("Port", out var portStr)
                && int.TryParse(portStr, out var p))
                port = p;

            if (proxyJump is null && block.TryGetFirst("ProxyJump", out var pj))
                proxyJump = pj;

            if (block.TryGetAll("IdentityFile", out var files))
            {
                identityFiles ??= [];
                foreach (var f in files)
                    identityFiles.Add(ExpandTilde(f));
            }
        }

        if (!anyMatch)
            return null;

        return new SshHostConfig
        {
            HostName = hostName,
            User = user,
            Port = port,
            IdentityFiles = identityFiles?.Count > 0 ? identityFiles : null,
            ProxyJump = proxyJump
        };
    }

    private static bool BlockMatchesAlias(string[] patterns, string alias)
    {
        if (patterns.Length == 0)
            return false;

        bool hasPositiveMatch = false;

        foreach (var pattern in patterns)
        {
            if (pattern.StartsWith('!'))
            {
                if (MatchPattern(pattern[1..], alias))
                    return false;
            }
            else
            {
                if (MatchPattern(pattern, alias))
                    hasPositiveMatch = true;
            }
        }

        return hasPositiveMatch;
    }

    /// <summary>
    /// Matches a pattern against a hostname using SSH-style wildcards.
    /// * matches any sequence of characters, ? matches exactly one character.
    /// </summary>
    internal static bool MatchPattern(string pattern, string hostname)
    {
        int pi = 0, ti = 0;
        int starPi = -1, starTi = -1;
        var text = hostname.AsSpan();
        var pat = pattern.AsSpan();

        while (ti < text.Length)
        {
            if (pi < pat.Length && pat[pi] == '*')
            {
                starPi = pi;
                starTi = ti;
                pi++;
            }
            else if (pi < pat.Length && (pat[pi] == '?' || pat[pi] == text[ti]))
            {
                pi++;
                ti++;
            }
            else if (starPi >= 0)
            {
                pi = starPi + 1;
                starTi++;
                ti = starTi;
            }
            else
            {
                return false;
            }
        }

        while (pi < pat.Length && pat[pi] == '*')
            pi++;

        return pi == pat.Length;
    }

    internal static string ExpandTilde(string path)
    {
        if (path.StartsWith("~/") || path == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return path.Length == 1 ? home : Path.Combine(home, path[2..]);
        }
        return path;
    }

    private static (string? Key, string Value) ParseDirective(string line)
    {
        int sepIndex = -1;

        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '=' || line[i] == ' ' || line[i] == '\t')
            {
                sepIndex = i;
                break;
            }
        }

        if (sepIndex < 1)
            return (null, "");

        var key = line[..sepIndex];
        var rest = line[(sepIndex + 1)..].TrimStart();

        if (line[sepIndex] != '=' && rest.StartsWith('='))
            rest = rest[1..].TrimStart();

        return (key, rest);
    }
}

/// <summary>
/// A parsed block from an SSH config file: Host patterns + directives.
/// </summary>
internal sealed class SshConfigBlock
{
    public string[] Patterns { get; }
    private readonly Dictionary<string, List<string>> _directives;

    public SshConfigBlock(string[] patterns, Dictionary<string, List<string>> directives)
    {
        Patterns = patterns;
        _directives = new Dictionary<string, List<string>>(directives, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGetFirst(string key, out string value)
    {
        if (_directives.TryGetValue(key, out var list) && list.Count > 0)
        {
            value = list[0];
            return true;
        }
        value = "";
        return false;
    }

    public bool TryGetAll(string key, out List<string> values)
    {
        if (_directives.TryGetValue(key, out var list) && list.Count > 0)
        {
            values = list;
            return true;
        }
        values = [];
        return false;
    }
}
