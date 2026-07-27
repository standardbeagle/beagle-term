namespace BeagleTerm.Store;

/// <summary>
/// Raised when a profile change occurs (create, update, delete, or sync).
/// </summary>
public sealed class ProfileChangedEventArgs : EventArgs
{
    public required string ProfileId { get; init; }
    public required ProfileChangeKind Kind { get; init; }
}

public enum ProfileChangeKind
{
    Created,
    Updated,
    Deleted,
    Synced
}

/// <summary>
/// Service layer over SessionStore for connection profile management.
/// Provides validation, SSH config import/sync, and WSL/Docker detection.
/// </summary>
public sealed class ConnectionProfileService
{
    private static readonly HashSet<string> ValidTransportKinds =
        new(StringComparer.OrdinalIgnoreCase) { "ssh", "wsl", "docker", "local" };

    private static readonly HashSet<string> ValidAuthMethods =
        new(StringComparer.OrdinalIgnoreCase) { "agent", "keyfile", "password" };

    private readonly SessionStore _store;

    public event EventHandler<ProfileChangedEventArgs>? ProfileChanged;

    public ConnectionProfileService(SessionStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// Creates a new connection profile after validation.
    /// </summary>
    public ConnectionProfile Create(ConnectionProfile profile)
    {
        Validate(profile);

        if (profile.SshConfigHost is not null)
            throw new ArgumentException("Manual profiles cannot have SshConfigHost set");

        var now = DateTime.UtcNow;
        var created = profile with
        {
            Id = string.IsNullOrEmpty(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };

        _store.UpsertConnectionProfile(created);
        ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
        {
            ProfileId = created.Id,
            Kind = ProfileChangeKind.Created,
        });
        return created;
    }

    /// <summary>
    /// Updates an existing manual profile. SSH-config-sourced profiles cannot be updated.
    /// </summary>
    public ConnectionProfile Update(ConnectionProfile profile)
    {
        if (string.IsNullOrEmpty(profile.Id))
            throw new ArgumentException("Profile Id is required for update");

        var existing = _store.GetConnectionProfile(profile.Id)
            ?? throw new KeyNotFoundException($"Profile '{profile.Id}' not found");

        if (existing.SshConfigHost is not null)
            throw new InvalidOperationException(
                "SSH-config-sourced profiles are read-only; edit ~/.ssh/config instead");

        Validate(profile);

        var updated = profile with { UpdatedAt = DateTime.UtcNow, CreatedAt = existing.CreatedAt };
        _store.UpsertConnectionProfile(updated);
        ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
        {
            ProfileId = updated.Id,
            Kind = ProfileChangeKind.Updated,
        });
        return updated;
    }

    /// <summary>
    /// Gets a single profile by id, or null if not found.
    /// </summary>
    public ConnectionProfile? Get(string id) => _store.GetConnectionProfile(id);

    /// <summary>
    /// Gets all profiles ordered by sort order then name.
    /// </summary>
    public List<ConnectionProfile> GetAll() => _store.GetAllConnectionProfiles();

    /// <summary>
    /// Deletes a profile. SSH-config-sourced profiles cannot be deleted manually.
    /// </summary>
    public bool Delete(string id)
    {
        var existing = _store.GetConnectionProfile(id);
        if (existing is null)
            return false;

        if (existing.SshConfigHost is not null)
            throw new InvalidOperationException(
                "SSH-config-sourced profiles are read-only; remove the Host from ~/.ssh/config instead");

        var result = _store.DeleteConnectionProfile(id);
        if (result)
        {
            ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
            {
                ProfileId = id,
                Kind = ProfileChangeKind.Deleted,
            });
        }
        return result;
    }

    /// <summary>
    /// Imports SSH hosts from ~/.ssh/config as read-only profiles.
    /// New hosts are added, existing ssh-config profiles are updated,
    /// and ssh-config profiles whose host no longer exists are removed.
    /// Returns the number of profiles changed (added + updated + removed).
    /// </summary>
    public int SyncSshConfigProfiles(string? sshConfigPath = null)
    {
        sshConfigPath ??= DefaultSshConfigPath();
        if (!File.Exists(sshConfigPath))
            return 0;

        var lines = File.ReadAllLines(sshConfigPath);
        var configHosts = ParseSshConfigHosts(lines);
        var existingProfiles = _store.GetAllConnectionProfiles();

        var sshConfigProfiles = existingProfiles
            .Where(p => p.SshConfigHost is not null)
            .ToDictionary(p => p.SshConfigHost!, StringComparer.OrdinalIgnoreCase);

        int changes = 0;
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (alias, hostConfig) in configHosts)
        {
            seenHosts.Add(alias);

            var now = DateTime.UtcNow;
            var identityFiles = hostConfig.IdentityFiles is { Count: > 0 }
                ? string.Join(";", hostConfig.IdentityFiles)
                : null;
            var authMethod = hostConfig.IdentityFiles is { Count: > 0 } ? "keyfile" : "agent";

            if (sshConfigProfiles.TryGetValue(alias, out var existing))
            {
                var updated = existing with
                {
                    Name = alias,
                    Hostname = hostConfig.HostName ?? alias,
                    Port = hostConfig.Port ?? 22,
                    Username = hostConfig.User,
                    AuthMethod = authMethod,
                    IdentityFiles = identityFiles,
                    UpdatedAt = now,
                };

                if (ProfileDiffers(existing, updated))
                {
                    _store.UpsertConnectionProfile(updated);
                    changes++;
                    ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
                    {
                        ProfileId = updated.Id,
                        Kind = ProfileChangeKind.Synced,
                    });
                }
            }
            else
            {
                var profile = new ConnectionProfile
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = alias,
                    TransportKind = "ssh",
                    Hostname = hostConfig.HostName ?? alias,
                    Port = hostConfig.Port ?? 22,
                    Username = hostConfig.User,
                    AuthMethod = authMethod,
                    IdentityFiles = identityFiles,
                    SshConfigHost = alias,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                _store.UpsertConnectionProfile(profile);
                changes++;
                ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
                {
                    ProfileId = profile.Id,
                    Kind = ProfileChangeKind.Created,
                });
            }
        }

        foreach (var (host, profile) in sshConfigProfiles)
        {
            if (!seenHosts.Contains(host))
            {
                _store.DeleteConnectionProfile(profile.Id);
                changes++;
                ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
                {
                    ProfileId = profile.Id,
                    Kind = ProfileChangeKind.Deleted,
                });
            }
        }

        return changes;
    }

    /// <summary>
    /// Detects available WSL distributions via <c>wsl --list --quiet</c>.
    /// Returns distribution names suitable for creating WSL profiles.
    /// </summary>
    public static List<string> DetectWslDistros()
    {
        var distros = new List<string>();

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "--list --quiet",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
                return distros;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim().TrimEnd('\r', '\0');
                if (name.Length > 0)
                    distros.Add(name);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // wsl.exe not available (non-Windows or not installed)
        }

        return distros;
    }

    /// <summary>
    /// Detects running Docker containers via <c>docker ps</c>.
    /// Returns container names suitable for creating Docker profiles.
    /// </summary>
    public static List<string> DetectDockerContainers()
    {
        var containers = new List<string>();

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "docker",
                Arguments = "ps --format {{.Names}}",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
                return containers;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim();
                if (name.Length > 0)
                    containers.Add(name);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // docker not available
        }

        return containers;
    }

    private static void Validate(ConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name))
            throw new ArgumentException("Profile name is required");

        if (string.IsNullOrWhiteSpace(profile.TransportKind))
            throw new ArgumentException("TransportKind is required");

        if (!ValidTransportKinds.Contains(profile.TransportKind))
            throw new ArgumentException(
                $"Invalid TransportKind '{profile.TransportKind}'. " +
                $"Must be one of: {string.Join(", ", ValidTransportKinds)}");

        if (profile.AuthMethod is not null && !ValidAuthMethods.Contains(profile.AuthMethod))
            throw new ArgumentException(
                $"Invalid AuthMethod '{profile.AuthMethod}'. " +
                $"Must be one of: {string.Join(", ", ValidAuthMethods)}");

        switch (profile.TransportKind.ToLowerInvariant())
        {
            case "ssh":
                if (string.IsNullOrWhiteSpace(profile.Hostname))
                    throw new ArgumentException("Hostname is required for SSH profiles");
                if (profile.Port < 1 || profile.Port > 65535)
                    throw new ArgumentException($"Invalid port: {profile.Port}");
                break;

            case "wsl":
                // Distro can be null (default distro)
                break;

            case "docker":
                if (string.IsNullOrWhiteSpace(profile.Container))
                    throw new ArgumentException("Container name is required for Docker profiles");
                break;

            case "local":
                break;
        }
    }

    private static bool ProfileDiffers(ConnectionProfile a, ConnectionProfile b)
    {
        return a.Hostname != b.Hostname
            || a.Port != b.Port
            || a.Username != b.Username
            || a.AuthMethod != b.AuthMethod
            || a.IdentityFiles != b.IdentityFiles;
    }

    /// <summary>
    /// Parses SSH config content into (alias, config) pairs.
    /// Skips wildcard and negated patterns.
    /// </summary>
    internal static List<(string Alias, SshHostConfig Config)> ParseSshConfigHosts(
        string[] lines)
    {
        var results = new List<(string, SshHostConfig)>();
        var blocks = ParseBlocks(lines);

        foreach (var block in blocks)
        {
            foreach (var pattern in block.Patterns)
            {
                if (pattern.Contains('*') || pattern.Contains('?') || pattern.StartsWith('!'))
                    continue;

                var config = ApplyMatchingBlocks(pattern, blocks);
                if (config is not null)
                    results.Add((pattern, config));
            }
        }

        return results;
    }

    private static SshConfigBlock[] ParseBlocks(string[] lines)
    {
        var blocks = new List<SshConfigBlock>();
        var currentPatterns = new[] { "*" };
        var currentDirectives = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var (key, value) = ParseDirective(line);
            if (key is null)
                continue;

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

    private static SshHostConfig? ApplyMatchingBlocks(string alias, SshConfigBlock[] blocks)
    {
        string? hostName = null;
        string? user = null;
        int? port = null;
        List<string>? identityFiles = null;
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

    private static bool MatchPattern(string pattern, string hostname)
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

    private static string ExpandTilde(string path)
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

    private static string DefaultSshConfigPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".ssh", "config");
    }
}

/// <summary>
/// Resolved SSH config for a host alias (used by ConnectionProfileService).
/// Mirrors the record in TransportConfig.cs for service-layer independence.
/// </summary>
internal sealed record SshHostConfig
{
    public string? HostName { get; init; }
    public string? User { get; init; }
    public int? Port { get; init; }
    public IReadOnlyList<string>? IdentityFiles { get; init; }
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
