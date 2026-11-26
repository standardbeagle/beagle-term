namespace BeagleTerm.Utilities;

/// <summary>
/// Where this instance keeps its state, and what namespace its daemon lives in.
///
/// <para>
/// Two copies of the app can share everything or share nothing, and which one you get is decided
/// here. By default they share: one database of desktops, one daemon, so a second window reconnects
/// to the work already running — that is the tmux model and it is what most people want. Naming an
/// instance (<c>--instance work</c> or <c>BEAGLETERM_INSTANCE</c>) gives that copy its own database
/// AND its own socket namespace, so it cannot see, reconnect to, or shut down the other's sessions.
/// </para>
///
/// <para>
/// <b>Both halves or neither.</b> Isolating the database alone would leave two instances sharing a
/// daemon, so one could still reach the other's PTY sessions through ids it happened to learn;
/// isolating the socket alone would leave them writing the same desktop rows from two daemons.
/// Instance identity is therefore a single value that scopes both, rather than two flags a caller
/// can set inconsistently.
/// </para>
/// </summary>
public static class BeagleTermPaths
{
    /// <summary>Environment variable naming this instance. Empty or unset means the shared default.</summary>
    public const string InstanceVariable = "BEAGLETERM_INSTANCE";

    /// <summary>The instance every copy joins unless told otherwise.</summary>
    public const string DefaultInstance = "default";

    /// <summary>
    /// This process's instance name, normalised. Never empty, never path-bearing: the name becomes
    /// a directory component and part of a socket path, so a caller passing <c>../../etc</c> would
    /// otherwise choose where the app writes.
    /// </summary>
    public static string InstanceName => Normalize(Environment.GetEnvironmentVariable(InstanceVariable));

    /// <summary>True when this process is sharing the default instance with any other copy.</summary>
    public static bool IsDefaultInstance =>
        string.Equals(InstanceName, DefaultInstance, StringComparison.Ordinal);

    /// <summary>
    /// Reduces a caller-supplied instance name to something safe to put in a path. Anything outside
    /// <c>[A-Za-z0-9._-]</c> becomes a hyphen, the result is lower-cased and length-capped, and an
    /// empty result falls back to the default rather than producing a nameless directory.
    ///
    /// <para>
    /// The cap matters beyond tidiness: the instance name lands in a Unix socket path, and
    /// <c>sun_path</c> is a hard 108 bytes that fails <c>bind()</c> rather than truncating. See
    /// <see cref="SocketPathBuilder"/>.
    /// </para>
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return DefaultInstance;

        var cleaned = new string(name.Trim()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')
            .ToArray())
            .Trim('-', '.')
            .ToLowerInvariant();

        if (cleaned.Length == 0) return DefaultInstance;
        return cleaned.Length <= 24 ? cleaned : cleaned[..24];
    }

    /// <summary>The shared root: <c>~/.config/beagleterm</c>.</summary>
    public static string ConfigRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "beagleterm");

    /// <summary>
    /// This instance's data directory. The default instance keeps the historical location so an
    /// existing install is not silently orphaned from its own desktops by an upgrade; a named one
    /// gets <c>instances/&lt;name&gt;</c>.
    /// </summary>
    public static string DataDirectory => DataDirectoryFor(InstanceName);

    /// <summary>
    /// This instance's secrets vault (<c>docs/design/secrets/SPEC.md</c> §4.2): under the data
    /// directory, so it is per instance exactly as the database is — an E2E or dev instance never
    /// opens the installed app's vault. Only the LOCAL daemon ever uses it; a remote daemon keeps
    /// leases in memory and writes nothing here.
    /// </summary>
    public static string SecretsDirectory => Path.Combine(DataDirectory, "secrets");

    public static string DataDirectoryFor(string? instance)
    {
        var name = Normalize(instance);
        return string.Equals(name, DefaultInstance, StringComparison.Ordinal)
            ? ConfigRoot
            : Path.Combine(ConfigRoot, "instances", name);
    }

    /// <summary>The desktops/profiles/history database for this instance.</summary>
    public static string SessionDatabasePath => Path.Combine(DataDirectory, "sessions.db");

    public static string SessionDatabasePathFor(string? instance)
        => Path.Combine(DataDirectoryFor(instance), "sessions.db");

    /// <summary>
    /// The session server's own directory under the home of the account it runs as:
    /// <c>.beagle-term</c> for the default instance (the historical path), <c>.beagle-term-&lt;name&gt;</c>
    /// for a named one. On a WSL/SSH host it is the install directory (payload, version markers);
    /// everywhere it holds the daemon's log (<see cref="ServerLogFileName"/>).
    ///
    /// <para>
    /// The rule lives here, not in <c>RemoteHostLayout</c> that publishes it to host scripts, because
    /// the daemon has to apply it to itself — it is what decides where the daemon logs, and the
    /// daemon cannot see the GUI's layout. One rule, two readers: they cannot drift apart.
    /// </para>
    /// </summary>
    public static string ServerDirNameFor(string? instance)
    {
        var name = Normalize(instance);
        return string.Equals(name, DefaultInstance, StringComparison.Ordinal)
            ? DefaultServerDirName
            : $"{DefaultServerDirName}-{name}";
    }

    /// <summary>The default instance's <see cref="ServerDirNameFor"/>.</summary>
    public const string DefaultServerDirName = ".beagle-term";

    /// <summary>
    /// The daemon's log, inside <see cref="ServerDirNameFor"/> — the same name for every instance,
    /// because the directory is already the instance's own.
    /// </summary>
    public const string ServerLogFileName = "server.log";
}
