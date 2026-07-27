namespace BeagleTerm.Pty.Transport;

/// <summary>
/// App-side factory that builds a <see cref="TransportConfig"/> (now in BeagleTerm.Core)
/// from a persisted <see cref="BeagleTerm.Store.ConnectionProfile"/>. This stays in the
/// desktop app because it depends on the app's persistence layer (Store); the pure config
/// records + URI/SSH-config parsing live in Core (dROA7H1iEnji).
/// </summary>
public static class TransportConfigProfileFactory
{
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
                if (string.IsNullOrEmpty(profile.Hostname))
                    throw new ArgumentException("SSH profile requires a hostname");

                return new SshTransportConfig
                {
                    Hostname = profile.Hostname,
                    Port = profile.Port,
                    Username = profile.Username,
                    AuthMethod = ParseAuthMethod(profile.AuthMethod),
                    IdentityFiles = ParseIdentityFiles(profile.IdentityFiles),
                };

            case "wsl":
                return new WslTransportConfig
                {
                    Distro = profile.Distro,
                };

            case "docker":
                if (string.IsNullOrEmpty(profile.Container))
                    throw new ArgumentException("Docker profile requires a container name");

                return new DockerTransportConfig
                {
                    Container = profile.Container,
                };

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
