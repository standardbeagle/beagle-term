using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// Builds Unix domain socket paths using XDG_RUNTIME_DIR with a temp-directory fallback.
/// Centralises the socket path logic shared by TerminalSocket, ControlSocket, and SessionServer.
/// </summary>
public static class SocketPathBuilder
{
    /// <summary>
    /// Budget for the whole socket path, in bytes.
    ///
    /// <para>
    /// A Unix domain socket address is a fixed <c>sun_path[108]</c> on Linux and 104 on macOS —
    /// including the NUL terminator, and Windows' AF_UNIX uses the same 108-byte struct. This is
    /// not a soft limit that truncates: <c>bind()</c> fails, and the caller sees a platform errno
    /// with no mention of length.
    /// </para>
    /// <para>
    /// The default fallback path is already close. On an ordinary Windows profile,
    /// <c>{Temp}/beagle-term-{user}/{guid}.sock</c> measures 93 bytes — 15 to spare. A
    /// twenty-character username, a redirected TEMP (common on managed/corporate machines), or a
    /// deeper XDG_RUNTIME_DIR crosses it, and the app fails at startup on that machine only.
    /// 100 leaves room for the terminator and for a slightly longer name than we generate today.
    /// </para>
    /// </summary>
    internal const int MaxSocketPathBytes = 100;

    /// <summary>
    /// Returns the base directory for beagle-term Unix domain sockets.
    /// Uses <c>$XDG_RUNTIME_DIR/beagle-term</c> when available, otherwise
    /// falls back to <c>{TempPath}/beagle-term-{account name}</c>.
    /// <para>
    /// The account name, never an exported <c>UID</c>: the host prologue uses <c>id -un</c>, and the
    /// three implementations must name the same directory (<see cref="UserTagFrom"/>).
    /// </para>
    /// </summary>
    private static string GetBaseDir(SocketInputs inputs, bool compactInstance = false)
    {
        // A named instance gets its own socket namespace, so its daemon is not merely a different
        // process but an unreachable one: discovery cannot find the other instance's socket, so
        // there is no id by which one could attach to, or shut down, the other's sessions. The
        // default instance keeps the historical directory, or every existing daemon is orphaned.
        //
        // Computed once and applied to BOTH branches. It used to apply only to the temp fallback,
        // so on any host with XDG_RUNTIME_DIR set (every Linux desktop) two instances that were
        // supposed to be isolated shared one socket directory — and one daemon.
        var suffix = compactInstance ? CompactInstanceSuffixFor(inputs.Instance) : InstanceSuffixFor(inputs.Instance);

        // A configured runtime root is the user's answer to "where can sockets go on this machine"
        // and is used as given: the default instance binds in it, a named one one level down. No
        // "beagle-term" component — every byte counts against the socket path, and the user chose
        // the directory for this purpose.
        if (inputs.RuntimeRoot is { } root)
            return suffix.Length == 0 ? root : Path.Combine(root, suffix[1..]);

        if (!string.IsNullOrEmpty(inputs.XdgRuntimeDir))
            return Path.Combine(inputs.XdgRuntimeDir, $"beagle-term{suffix}");

        return Path.Combine(inputs.TempDir, $"beagle-term-{inputs.UserTag}{suffix}");
    }

    /// <summary>
    /// Everything a socket path depends on, so the rule can be computed for inputs other than this
    /// process's (the shared vectors in <c>tests/fixtures/paths-vectors.json</c>, which bctl's
    /// Go mirror is held to as well).
    /// </summary>
    /// <param name="XdgRuntimeDir">Only when it exists; null otherwise.</param>
    public sealed record SocketInputs(string? RuntimeRoot, string? XdgRuntimeDir, string TempDir, string UserTag, string Instance);

    /// <summary>This process's <see cref="SocketInputs"/>.</summary>
    public static SocketInputs CurrentInputs(PathSettings settings)
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return new SocketInputs(
            BeagleTermPaths.RuntimeRoot(settings),
            !string.IsNullOrEmpty(xdg) && Directory.Exists(xdg) ? xdg : null,
            Path.GetTempPath(),
            UserTag(),
            BeagleTermPaths.InstanceName);
    }

    private static string UserTag() => Volatile.Read(ref _donorsUserTag) ?? UserTagFrom(Environment.GetEnvironmentVariable, Environment.UserName,
        OperatingSystem.IsWindows() ? null : LocalDaemonProof.EffectiveUid);

    /// <summary>
    /// The user part of a fallback socket directory: what the host prologue gets from <c>id -un</c>. The account name the
    /// OS reports for this process (<paramref name="account"/>), whole on Unix, where a domain account can be
    /// <c>CORP\user</c>, and without its domain on Windows. A Unix user with no account is its uid's number, as
    /// <c>id -un</c> prints it; Windows then falls back to <c>USERNAME</c>. An exported <c>UID</c> used to come first, so
    /// the daemon bound one directory while the prologue and discovery looked in another
    /// (<see cref="LegacyUidDirectories"/>). Held to <c>tests/fixtures/paths-vectors.json</c> ("userTags").
    /// </summary>
    /// <param name="unixUid">The effective uid; null on Windows.</param>
    internal static string UserTagFrom(Func<string, string?> environment, string? account, uint? unixUid)
    {
        if (unixUid is { } uid)
            return string.IsNullOrEmpty(account) ? uid.ToString(System.Globalization.CultureInfo.InvariantCulture) : account;
        if (string.IsNullOrEmpty(account)) account = environment("USERNAME") ?? "";
        return account[(account.LastIndexOf('\\') + 1)..];
    }

    /// <summary>
    /// Where a daemon of a build that named its directory after an exported <c>UID</c> may still be serving: the
    /// directories <see cref="CandidateDirectories(SocketInputs)"/> gives for that name and not for the account's. Only
    /// for LOOKING (discovery, the install sweep), after this build's own: nothing binds there any more. The variable is
    /// anybody's to set, so it must be a plain name; what is found there is trusted only as anything in a runtime
    /// directory is (<see cref="LocalDaemonProof"/>).
    /// </summary>
    internal static IReadOnlyList<string> LegacyUidDirectories(SocketInputs inputs, string? exportedUid)
    {
        if (string.IsNullOrEmpty(exportedUid) || exportedUid.Length > 64 || exportedUid.Trim('.').Length == 0
            || !exportedUid.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return [];
        return CandidateDirectories(inputs with { UserTag = exportedUid }).Except(CandidateDirectories(inputs), StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// For a live upgrade's successor, before it makes any path: when the donor serves in one of
    /// <see cref="LegacyUidDirectories(SocketInputs)"/>, this process keeps to that name too. Every open terminal holds the
    /// path of its daemon's socket, so a successor may not move it. The next daemon started afresh does. True when it stays.
    /// </summary>
    internal static bool StayWithDonor(string? donorDirectory)
    {
        if (donorDirectory is null || !LegacyUidDirectories(CurrentInputs(PathSettings.Current)).Contains(donorDirectory, StringComparer.Ordinal)) return false;
        Volatile.Write(ref _donorsUserTag, Environment.GetEnvironmentVariable("UID"));
        return true;
    }

    private static string? _donorsUserTag;

    internal static void ForgetDonorForTests() => Volatile.Write(ref _donorsUserTag, null);

    /// <summary><see cref="LegacyUidDirectories(SocketInputs, string?)"/> for this process's exported <c>UID</c>.</summary>
    internal static IReadOnlyList<string> LegacyUidDirectories(SocketInputs inputs) =>
        LegacyUidDirectories(inputs, Environment.GetEnvironmentVariable("UID"));

    /// <summary>
    /// The last resort before giving up: <c>bt-&lt;8 hex&gt;</c> beside the default directory, the
    /// digest taken over the user tag and the instance suffix — still one directory per user and
    /// per instance, 11 characters instead of up to 50. Exists for the machine whose TEMP is so
    /// long that even a digest-named socket does not fit under <c>beagle-term-&lt;user&gt;-&lt;instance&gt;</c>
    /// (a service account's <c>C:\Windows\ServiceProfiles\…\Temp</c>, a redirected profile).
    /// Public for the remote host prologue, which computes the same name with <c>sha256sum</c>.
    /// </summary>
    public static string ShortFolderName(string userTag, string instanceSuffix)
        => $"bt-{ShortDigest(userTag + instanceSuffix)[..8]}";

    /// <summary>
    /// The per-instance suffix appended to the socket directory name: empty for the default
    /// instance, <c>-{name}</c> otherwise. Public so discovery can enumerate sibling namespaces
    /// with the same rule rather than a second copy of it.
    /// </summary>
    public static string InstanceSuffix() => InstanceSuffixFor(BeagleTermPaths.InstanceName);

    /// <summary>
    /// <see cref="InstanceSuffix"/> for a named instance rather than this process's. Public for the
    /// remote host scripts, which must name the socket directory a daemon started under that
    /// instance binds (<c>RemoteHostLayout</c>) — the same rule, never a second copy of it.
    /// </summary>
    public static string InstanceSuffixFor(string? instance)
    {
        var name = BeagleTermPaths.Normalize(instance);
        return string.Equals(name, BeagleTermPaths.DefaultInstance, StringComparison.Ordinal)
            ? string.Empty
            : $"-{name}";
    }

    /// <summary>
    /// The instance suffix with the name replaced by an 8-hex digest of itself, for hosts whose
    /// socket directory leaves no room for a full-length instance name (a 24-character name plus
    /// a long profile path). Deterministic, so every process derives the same directory.
    /// Public for the remote host scripts (see <see cref="InstanceSuffixFor"/>).
    /// </summary>
    public static string CompactInstanceSuffixFor(string? instance)
    {
        var name = BeagleTermPaths.Normalize(instance);
        return string.Equals(name, BeagleTermPaths.DefaultInstance, StringComparison.Ordinal)
            ? string.Empty
            : $"-{ShortDigest(name)[..8]}";
    }

    /// <summary>
    /// The name <see cref="Build"/> substitutes for <paramref name="socketName"/> when the natural
    /// path does not fit. Public for the same reason as <see cref="InstanceSuffixFor"/>.
    /// </summary>
    public static string ShortSocketName(string socketName) => ShortDigest(socketName);

    /// <summary>
    /// How a remote daemon announces the socket it bound, on its startup output:
    /// <c>{prefix}&lt;path&gt; (pid &lt;n&gt;)</c>. The host's start script
    /// (<c>RemoteConnectionBase.DaemonStartScript</c>) reads the path back as the daemon's own word on
    /// where it is listening, so a daemon that bound somewhere the script did not compute is never
    /// mistaken for one that did not bind. Change both together.
    /// </summary>
    public const string DaemonListeningPrefix = "beagle-session-server listening on ";

    /// <summary>
    /// Builds the full path for a named Unix domain socket.
    ///
    /// <para>
    /// When the natural path would exceed <see cref="MaxSocketPathBytes"/>, the NAME is replaced
    /// by a short digest of itself. The digest is deterministic, so both ends still derive the
    /// same path from the same inputs and discovery keeps working — which a random or truncated
    /// name would break. The directory keeps its per-user ownership and permissions, the access
    /// boundary. Only when even that does not fit is a named instance's suffix compacted to a
    /// digest; a default-instance directory that is itself too long is an error.
    /// </para>
    /// </summary>
    /// <param name="socketName">Socket filename without extension (e.g. "control", "session-server", or a session ID).</param>
    /// <exception cref="SocketPathTooLongException">
    /// No candidate fits. Thrown here, naming the limit, the offending path and the setting that
    /// fixes it, rather than surfacing later as an opaque bind failure.
    /// </exception>
    public static string Build(string socketName) => Build(socketName, PathSettings.Current);

    public static string Build(string socketName, PathSettings settings) => Build(socketName, CurrentInputs(settings));

    public static string Build(string socketName, SocketInputs inputs)
    {
        var baseDir = GetBaseDir(inputs);
        var natural = Path.Combine(baseDir, $"{socketName}.sock");
        if (Fits(natural)) return natural;

        var digestName = $"{ShortDigest(socketName)}.sock";
        foreach (var dir in CandidateDirectories(inputs))
        {
            var candidate = Path.Combine(dir, digestName);
            if (Fits(candidate)) return candidate;
        }

        throw new SocketPathTooLongException(baseDir, inputs.RuntimeRoot is not null);
    }

    private static bool Fits(string path) => Encoding.UTF8.GetByteCount(path) <= MaxSocketPathBytes;

    /// <summary>
    /// Where a CLIENT looks for a daemon's socket, in order: where a daemon starting now would bind
    /// (<see cref="Build(string, SocketInputs)"/>), then — when that used the XDG runtime directory —
    /// where it binds without one. A daemon decides once, at its start, and the runtime directory can
    /// appear after it: WSL exports <c>XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir</c> before WSLg has
    /// mounted it, so a daemon started on a freshly booted distro binds under the temp directory and
    /// a relay started seconds later, with the directory now there, looked only under it ("Socket
    /// not found"). The host prologue (<c>RemoteHostLayout</c>) falls back the same way.
    /// </summary>
    public static IReadOnlyList<string> ClientCandidates(string socketName, SocketInputs inputs)
    {
        var list = new List<string> { Build(socketName, inputs) };
        if (inputs.XdgRuntimeDir is not null && inputs.RuntimeRoot is null)
        {
            try { list.Add(Build(socketName, inputs with { XdgRuntimeDir = null })); }
            catch (SocketPathTooLongException) { /* no fallback that fits: the primary is all there is */ }
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The first of <see cref="ClientCandidates"/> that exists, else the first: a client's socket path
    /// for this process's settings.
    /// </summary>
    public static string ForClient(string socketName) => ForClient(socketName, CurrentInputs(PathSettings.Current));

    /// <summary><see cref="ForClient(string)"/> for given inputs.</summary>
    public static string ForClient(string socketName, SocketInputs inputs)
    {
        var candidates = ClientCandidates(socketName, inputs);
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    /// <summary>
    /// Every directory a socket can be in, in the order <see cref="Build"/> tries them: the natural
    /// one, a named instance's compact one, and — unless the runtime root is configured — the
    /// short-folder fallback. Discovery enumerates these rather than re-deriving the rules.
    /// A configured root is never second-guessed: falling back from it would put the daemon
    /// somewhere the user did not choose and other tools (bctl, host scripts) do not look.
    /// </summary>
    public static IReadOnlyList<string> CandidateDirectories(PathSettings settings) => CandidateDirectories(CurrentInputs(settings));

    public static IReadOnlyList<string> CandidateDirectories(SocketInputs inputs)
    {
        var dirs = new List<string> { GetBaseDir(inputs) };
        if (InstanceSuffixFor(inputs.Instance).Length > 0) dirs.Add(GetBaseDir(inputs, compactInstance: true));
        if (inputs.RuntimeRoot is null)
        {
            var parent = inputs.XdgRuntimeDir ?? inputs.TempDir;
            dirs.Add(Path.Combine(parent, ShortFolderName(inputs.UserTag, InstanceSuffixFor(inputs.Instance))));
        }
        return dirs.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 16 hex chars of SHA-256 over the name. Short enough to fit, wide enough that a collision
    /// between two live socket names on one machine is not a practical concern.
    /// </summary>
    private static string ShortDigest(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}

/// <summary>
/// No socket path for this process fits in <c>sun_path</c>. Its own type so the crash screen can
/// say what to do (set <c>BEAGLE_RUNTIME_DIR</c>, or <c>runtime</c> in <c>paths.conf</c>) instead of
/// showing an I/O error.
/// </summary>
public sealed class SocketPathTooLongException(string directory, bool configured) : IOException(
    configured
        ? $"The configured runtime directory '{directory}' is too long to hold a Unix domain socket path " +
          $"(limit {SocketPathBuilder.MaxSocketPathBytes} bytes including the name). Choose a shorter " +
          $"'runtime' in {PathSettings.FileName} or {PathSettings.InfoFor(PathSetting.Runtime).Variable}."
        : $"Socket directory '{directory}' is too long to hold a Unix domain socket path " +
          $"(limit {SocketPathBuilder.MaxSocketPathBytes} bytes including the name). Set " +
          $"{PathSettings.InfoFor(PathSetting.Runtime).Variable}, or 'runtime' in " +
          $"~/.config/beagleterm/{PathSettings.FileName}, to a short directory such as C:\\bt or /tmp/bt.")
{
    /// <summary>The directory that was too long.</summary>
    public string Directory { get; } = directory;

    /// <summary>True when the directory came from the user's own runtime setting.</summary>
    public bool Configured { get; } = configured;
}
