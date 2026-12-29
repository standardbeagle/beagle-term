namespace BeagleTerm.Pty.Transport;

/// <summary>
/// App-side factory that builds a <see cref="TransportConfig"/> (now in BeagleTerm.Core)
/// from a persisted <see cref="BeagleTerm.Store.ConnectionProfile"/>. This stays in the
/// desktop app because it depends on the app's persistence layer (Store); the pure config
/// records + URI/SSH-config parsing live in Core (dROA7H1iEnji).
/// </summary>
public static class TransportConfigProfileFactory
{
    private static IReadOnlyList<(string Alias, SshHostConfig Config)> SshHostsOrNone()
    {
        try { return TransportConfig.ListSshHosts(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Creates a TransportConfig from a persisted ConnectionProfile.
    /// </summary>
    public static TransportConfig? FromProfile(BeagleTerm.Store.ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        switch (profile.TransportKind.ToLowerInvariant())
        {
            case "local":
                return null;

            case "ssh":
            case MoshTransportConfig.Scheme:
                if (string.IsNullOrEmpty(profile.Hostname))
                    throw new ArgumentException("SSH profile requires a hostname");

                // An SSH profile connects through the session server, so it is the workspace
                // config: the raw ssh:// one has no bridge manager and would be refused. A Mosh
                // profile signs in the same way, so it is the same fields.
                SshEndpointConfig endpoint = profile.TransportKind.Equals("ssh", StringComparison.OrdinalIgnoreCase)
                    ? new WorkspaceTransportConfig { Hostname = profile.Hostname }
                    : new MoshTransportConfig { Hostname = profile.Hostname };
                return endpoint with
                {
                    Port = profile.Port,
                    // A profile imported from ~/.ssh/config stores 22 when the import found no
                    // Port — the same placeholder Parse makes, so it gets the same treatment: the
                    // connect leaves the port to the config's own evaluation (Match, Include).
                    // A config that does say 22 loses nothing by it. A hand-made profile's port
                    // is the user's, and is pinned.
                    PortIsDefaulted = !string.IsNullOrEmpty(profile.SshConfigHost) && profile.Port == 22,
                    // A blank user is "not given": the SSH config or the current account fills it.
                    Username = string.IsNullOrEmpty(profile.Username) ? null : profile.Username,
                    // The profile's policy, carried to the connect: a profile saved as key-file
                    // or password-only must not reach the host as an agent connect, which is what
                    // a reparse of its URI made of every saved profile.
                    // An IMPORTED profile connects through its Host block, so its policy is the
                    // block's (SshHostConfig.ImpliedAuthMethod) — the one a parse of its alias
                    // gets — not the stored column, which an earlier import filled with its own
                    // verdict ("keyfile" for any block naming an IdentityFile) and which nothing
                    // rewrites until the user imports again. A manual profile's policy is the
                    // user's choice, and is carried as saved.
                    AuthMethod = string.IsNullOrEmpty(profile.SshConfigHost)
                        ? ParseAuthMethod(profile.AuthMethod)
                        : SshHostConfig.ImpliedAuthMethod,
                    IdentityFiles = ParseIdentityFiles(profile.IdentityFiles),
                    // An imported profile's alias, beside the HostName it resolved to: the config
                    // is evaluated against the alias (`Match originalhost`), as `ssh <alias>` does.
                    HostAlias = !string.IsNullOrEmpty(profile.SshConfigHost)
                        && !string.Equals(profile.SshConfigHost, profile.Hostname, StringComparison.OrdinalIgnoreCase)
                        ? profile.SshConfigHost : null,
                    // A profile made by hand for a host no Host block names is a host typed by
                    // hand: its first key is shown and trusted on the person's say-so, as the Host
                    // box's connect does (HostKeyGate). An imported profile is its block's.
                    AskBeforeTrustingNewHostKey = string.IsNullOrEmpty(profile.SshConfigHost)
                        && HostInputResolver.BlockNaming(profile.Hostname, profile.Port, SshHostsOrNone()) is null,
                };

            case "wsl":
                return new WslTransportConfig
                {
                    // Null, not "", for the default distro: "" would be its own connection key.
                    Distro = string.IsNullOrEmpty(profile.Distro) ? null : profile.Distro,
                };

            case "docker":
                if (string.IsNullOrEmpty(profile.Container))
                    throw new ArgumentException("Docker profile requires a container name");

                return new DockerTransportConfig
                {
                    Container = profile.Container,
                };

            case PsRemoteTransportConfig.Scheme:
                if (string.IsNullOrEmpty(profile.Hostname))
                    throw new ArgumentException("A PowerShell remoting profile requires a hostname");

                // The remoting options (transport, ssl, endpoint, auth, credential SOURCE, timeouts,
                // proxy, insecure certificate opt-ins) are stored in the profile's auth column in
                // the URI's own query syntax, and read by the URI's own parser — one spelling, one
                // reader, and no schema change (a migration would lock an older installed build out
                // of the database). Never a password: only where one comes from.
                return new PsRemoteTransportConfig
                {
                    Hostname = profile.Hostname,
                    Port = profile.Port is > 0 ? profile.Port : null,
                    Username = string.IsNullOrEmpty(profile.Username) ? null : profile.Username,
                }.WithOptions(profile.AuthMethod);

            default:
                throw new ArgumentException(
                    $"Unsupported transport kind: {profile.TransportKind}");
        }
    }

    private static SshAuthMethod ParseAuthMethod(string? method)
    {
        if (method is null)
            return SshAuthMethod.Agent;

        return method.ToLowerInvariant() switch
        {
            "agent" => SshAuthMethod.Agent,
            "keyfile" => SshAuthMethod.KeyFile,
            "password" => SshAuthMethod.Password,
            _ => SshAuthMethod.Agent,
        };
    }

    private static IReadOnlyList<string>? ParseIdentityFiles(string? serialized)
    {
        if (string.IsNullOrEmpty(serialized))
            return null;

        var files = serialized.Split(';', StringSplitOptions.RemoveEmptyEntries);
        return files.Length > 0 ? files : null;
    }
}
