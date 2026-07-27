using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Builds Tmds.Ssh credentials from transport config.
/// Shared by SshPtyTransport and WorkspaceConnection to eliminate duplication.
/// </summary>
internal static class SshAuthBuilder
{
    /// <summary>
    /// Builds an ordered list of credentials based on the config.
    /// For Agent/KeyFile modes, tries configured identity files or default key paths.
    /// Password auth is added as fallback when a PasswordProvider is supplied.
    /// </summary>
    public static async Task<List<Credential>> BuildAsync(
        SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles,
        Func<string, Task<string>>? passwordProvider,
        string hostDisplay)
    {
        var credentials = new List<Credential>();

        switch (authMethod)
        {
            case SshAuthMethod.Agent:
                // Try configured identity files, or fall back to default key paths
                AddKeyCredentials(credentials, identityFiles ?? GetDefaultKeyPaths());
                break;

            case SshAuthMethod.KeyFile:
                if (identityFiles is { Count: > 0 })
                    AddKeyCredentials(credentials, identityFiles);
                break;

            case SshAuthMethod.Password:
                break; // password added below
        }

        if (passwordProvider != null)
        {
            var password = await passwordProvider($"Password for {hostDisplay}:");
            credentials.Add(new PasswordCredential(password));
        }

        return credentials;
    }

    /// <summary>
    /// Returns default SSH key paths in preference order: ed25519, then RSA.
    /// Only includes paths that exist on disk.
    /// </summary>
    internal static IReadOnlyList<string> GetDefaultKeyPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var paths = new List<string>();

        var ed25519 = Path.Combine(home, ".ssh", "id_ed25519");
        if (File.Exists(ed25519)) paths.Add(ed25519);

        var rsa = Path.Combine(home, ".ssh", "id_rsa");
        if (File.Exists(rsa)) paths.Add(rsa);

        return paths;
    }

    private static void AddKeyCredentials(List<Credential> credentials, IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (File.Exists(path))
                credentials.Add(new PrivateKeyCredential(path));
        }
    }
}
