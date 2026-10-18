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
    /// falls back to <c>{TempPath}/beagle-term-{UID|UserName}</c>.
    /// <para>
    /// Note <c>UID</c> is a shell variable, not an exported one, so in practice this is almost
    /// always <c>UserName</c>. Both are per-user and stable, which is all the path needs; the
    /// name is kept for the case where a launcher does export it.
    /// </para>
    /// </summary>
    private static string GetBaseDir(bool compactInstance = false)
    {
        // A named instance gets its own socket namespace, so its daemon is not merely a different
        // process but an unreachable one: discovery cannot find the other instance's socket, so
        // there is no id by which one could attach to, or shut down, the other's sessions. The
        // default instance keeps the historical directory, or every existing daemon is orphaned.
        //
        // Computed once and applied to BOTH branches. It used to apply only to the temp fallback,
        // so on any host with XDG_RUNTIME_DIR set (every Linux desktop) two instances that were
        // supposed to be isolated shared one socket directory — and one daemon.
        var suffix = compactInstance ? CompactInstanceSuffix() : InstanceSuffix();

        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdgRuntime) && Directory.Exists(xdgRuntime))
        {
            return Path.Combine(xdgRuntime, $"beagle-term{suffix}");
        }

        var uid = Environment.GetEnvironmentVariable("UID")
            ?? Environment.UserName;

        return Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}{suffix}");
    }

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
    /// </summary>
    private static string CompactInstanceSuffix() => CompactInstanceSuffixFor(BeagleTermPaths.InstanceName);

    /// <summary><see cref="CompactInstanceSuffix"/> for a named instance (see <see cref="InstanceSuffixFor"/>).</summary>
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
    /// <exception cref="IOException">
    /// The base directory alone leaves no room for any name. Thrown here, naming the limit and the
    /// offending path, rather than surfacing later as an opaque bind failure.
    /// </exception>
    public static string Build(string socketName)
    {
        var baseDir = GetBaseDir();
        var natural = Path.Combine(baseDir, $"{socketName}.sock");
        if (Encoding.UTF8.GetByteCount(natural) <= MaxSocketPathBytes)
            return natural;

        var shortened = Path.Combine(baseDir, $"{ShortDigest(socketName)}.sock");
        if (Encoding.UTF8.GetByteCount(shortened) <= MaxSocketPathBytes)
            return shortened;

        if (!BeagleTermPaths.IsDefaultInstance)
        {
            var compact = Path.Combine(GetBaseDir(compactInstance: true), $"{ShortDigest(socketName)}.sock");
            if (Encoding.UTF8.GetByteCount(compact) <= MaxSocketPathBytes)
                return compact;
        }

        throw new IOException(
            $"Socket directory '{baseDir}' is too long to hold a Unix domain socket path " +
            $"(limit {MaxSocketPathBytes} bytes including the name). " +
            "Set XDG_RUNTIME_DIR, or TMPDIR/TEMP, to a shorter directory.");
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
