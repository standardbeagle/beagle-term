using BeagleTerm.Pty.Transport;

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
/// A change refused because the profile was imported from <c>~/.ssh/config</c>, which owns it.
/// The message is composed HERE, from the attempted change, so it is safe to show the user
/// verbatim (<c>ErrorSanitizer</c> allowlists the type). It was a bare
/// <see cref="InvalidOperationException"/>, which the sanitizer rightly hides — so the user saw
/// "The request failed on the backend" for a refusal whose whole point is telling them where to
/// make the edit instead.
/// </summary>
public sealed class ReadOnlyProfileException : InvalidOperationException
{
    public ReadOnlyProfileException(bool delete)
        : base(delete
            ? "This connection was imported from your SSH config and cannot be deleted here; remove its Host entry from ~/.ssh/config instead."
            : "This connection was imported from your SSH config and is read-only; edit its Host entry in ~/.ssh/config instead.")
    {
    }
}

/// <summary>
/// Service layer over SessionStore for connection profile management.
/// Provides validation, SSH config import/sync, and WSL/Docker detection.
/// </summary>
public sealed class ConnectionProfileService
{
    private static readonly HashSet<string> ValidTransportKinds =
        new(StringComparer.OrdinalIgnoreCase) { "ssh", "wsl", "docker", "local", BeagleTerm.Pty.Transport.MoshTransportConfig.Scheme, BeagleTerm.Pty.Transport.PsRemoteTransportConfig.Scheme };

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
        // Before Validate: a client that sent an alias INSTEAD of a hostname must hear why the
        // alias was refused, not "Hostname is required" — which is what the editor's SSH Config
        // Host field produced. SshConfigHost marks an IMPORTED profile (read-only, synced with
        // the config, deleted when its Host goes); a manual profile names an alias in Hostname.
        if (!string.IsNullOrEmpty(profile.SshConfigHost))
            throw new ArgumentException(
                "SshConfigHost is set only by importing from SSH config. To connect through an " +
                "SSH config alias, enter the alias as the Hostname.");

        Validate(profile);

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
            throw new ReadOnlyProfileException(delete: false);

        Validate(profile);

        // The provenance is the store's, never the client's: an update that carried an alias would
        // otherwise turn a manual profile into an "imported" one that the next sync deletes.
        var updated = profile with
        {
            SshConfigHost = existing.SshConfigHost,
            // Pinning has its own act (SetAlwaysShow), which an imported profile allows too; an edit
            // of the other fields never unpins.
            AlwaysShow = existing.AlwaysShow,
            UpdatedAt = DateTime.UtcNow,
            CreatedAt = existing.CreatedAt,
        };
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
    /// <summary>
    /// Pins or unpins a profile's host in the rail. Allowed on an imported (SSH config) profile, whose
    /// other fields are the config's: whether to list a host is the user's choice, not the config's,
    /// and the sync keeps it (it rewrites the imported fields over the existing row).
    /// </summary>
    public ConnectionProfile SetAlwaysShow(string id, bool alwaysShow)
    {
        if (string.IsNullOrEmpty(id))
            throw new ArgumentException("Profile Id is required");
        var existing = _store.GetConnectionProfile(id)
            ?? throw new KeyNotFoundException($"Profile '{id}' not found");
        if (existing.AlwaysShow == alwaysShow)
            return existing;
        var updated = existing with { AlwaysShow = alwaysShow, UpdatedAt = DateTime.UtcNow };
        _store.UpsertConnectionProfile(updated);
        ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
        {
            ProfileId = updated.Id,
            Kind = ProfileChangeKind.Updated,
        });
        return updated;
    }

    public bool Delete(string id)
    {
        var existing = _store.GetConnectionProfile(id);
        if (existing is null)
            return false;

        if (existing.SshConfigHost is not null)
            throw new ReadOnlyProfileException(delete: true);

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
        // The transport's own default (BEAGLETERM_SSH_CONFIG honoured): an import that read a
        // different file pulled the developer's real hosts into the E2E instance's database.
        sshConfigPath ??= TransportConfig.DefaultSshConfigPath();
        if (!File.Exists(sshConfigPath))
            return 0;

        // The transport's own reader (includes expanded, each alias once), so an imported
        // profile names exactly what a connect to that alias resolves.
        var configHosts = TransportConfig.ListSshHosts(sshConfigPath);
        var existingProfiles = _store.GetAllConnectionProfiles();

        int changes = 0;

        // One profile per alias. An earlier import listed an alias once per Host line naming it
        // and so stored duplicates, which made ToDictionary throw here on every sync after: the
        // import was dead for good. Keep the first and retire the rest.
        var sshConfigProfiles = new Dictionary<string, ConnectionProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in existingProfiles.Where(p => p.SshConfigHost is not null))
        {
            if (sshConfigProfiles.TryAdd(profile.SshConfigHost!, profile))
                continue;
            _store.DeleteConnectionProfile(profile.Id);
            changes++;
            ProfileChanged?.Invoke(this, new ProfileChangedEventArgs
            {
                ProfileId = profile.Id,
                Kind = ProfileChangeKind.Deleted,
            });
        }
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (alias, hostConfig) in configHosts)
        {
            seenHosts.Add(alias);

            var now = DateTime.UtcNow;
            var identityFiles = hostConfig.IdentityFiles is { Count: > 0 }
                ? string.Join(";", hostConfig.IdentityFiles)
                : null;
            // The block's policy, decided where a parse of the same alias decides it: an imported
            // profile "connects through that Host block", so it must ask for exactly what
            // `workspace://<alias>` asks for. Deciding "keyfile" here for any block that named an
            // IdentityFile made the two connects to one host refuse each other.
            var authMethod = SshHostConfig.ImpliedAuthMethodProfileValue;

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
    public static Task<List<string>> DetectWslDistrosAsync(CancellationToken ct = default)
        => BeagleTerm.Utilities.WslCli.ListDistrosAsync(ct);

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
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("docker"),
                WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
                Arguments = "ps --format {{.Names}}",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
                return containers;

            var output = BeagleTerm.Utilities.BoundedProcessOutput.ReadStdoutOrKill(process, TimeSpan.FromSeconds(5));
            if (output is null)
                return containers;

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

        // A PowerShell remoting profile keeps its options in the auth column (URI query syntax),
        // validated with the rest of it below.
        var isPsRemote = string.Equals(profile.TransportKind, BeagleTerm.Pty.Transport.PsRemoteTransportConfig.Scheme,
            StringComparison.OrdinalIgnoreCase);
        if (!isPsRemote && profile.AuthMethod is not null && !ValidAuthMethods.Contains(profile.AuthMethod))
            throw new ArgumentException(
                $"Invalid AuthMethod '{profile.AuthMethod}'. " +
                $"Must be one of: {string.Join(", ", ValidAuthMethods)}");

        switch (profile.TransportKind.ToLowerInvariant())
        {
            case "ssh":
            case BeagleTerm.Pty.Transport.MoshTransportConfig.Scheme:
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

            case BeagleTerm.Pty.Transport.PsRemoteTransportConfig.Scheme:
                if (string.IsNullOrWhiteSpace(profile.Hostname))
                    throw new ArgumentException("Hostname is required for PowerShell remoting profiles");
                // 0 is "the transport's default port" (5985, 5986 with SSL, 22 over SSH).
                if (profile.Port < 0 || profile.Port > 65535)
                    throw new ArgumentException($"Invalid port: {profile.Port}");
                // The URI's own parser: refuses CredSSP, Basic, an option it does not know, and an
                // option that does not apply to the chosen transport, by name.
                new BeagleTerm.Pty.Transport.PsRemoteTransportConfig
                {
                    Hostname = profile.Hostname,
                    Port = profile.Port > 0 ? profile.Port : null,
                    Username = string.IsNullOrEmpty(profile.Username) ? null : profile.Username,
                }.WithOptions(profile.AuthMethod);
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
}
