using System.Text;

namespace BeagleTerm.Sessions;

/// <summary>
/// What a session reports about where it is and how its host writes paths. Every field comes
/// from the session itself (<c>sm.get-env</c>); nothing here may be inferred from the GUI
/// process, which is routinely a different OS than the session it is attached to.
/// </summary>
public sealed record SessionLocation
{
    /// <summary>Working directory as the session reports it, possibly aliased.</summary>
    public string? Cwd { get; init; }
    /// <summary>The session's home directory — the only correct expansion for <c>~</c>.</summary>
    public string? Home { get; init; }
    /// <summary><c>Environment.OSVersion.Platform</c> on the session's host.</summary>
    public string? Platform { get; init; }
    /// <summary>The session's login shell.</summary>
    public string? Shell { get; init; }

    /// <summary>Path rules for this session's host.</summary>
    public PathDialect Dialect => PathDialect.For(Platform, Shell, Home);

    /// <summary>
    /// The working directory as an absolute path in the session's own dialect, or null when it
    /// cannot be resolved — an alias with no reported home, or something that is not absolute
    /// on that host. Null means "ask again"; it must never be replaced with a local guess.
    /// </summary>
    public string? AbsoluteCwd
    {
        get
        {
            var dialect = Dialect;
            var expanded = dialect.Expand(Cwd);
            return dialect.IsAbsolute(expanded) ? expanded : null;
        }
    }
}

/// <summary>Shell families that differ in how they write paths and aliases.</summary>
public enum ShellFamily
{
    /// <summary>POSIX shells (bash, zsh, sh): <c>/</c>, <c>~</c>.</summary>
    Posix,
    /// <summary>PowerShell: host separator, accepts both, <c>~</c>.</summary>
    PowerShell,
    /// <summary>cmd.exe: <c>\</c>, and NO <c>~</c> — it expands nothing.</summary>
    Cmd,
}

/// <summary>
/// How one session's host writes and compares paths: separator, case sensitivity, what counts as
/// absolute, and how the home directory is aliased.
///
/// <para>
/// <b>Why not <see cref="System.IO.Path"/>.</b> Every member of it answers for the process that
/// calls it. In a GUI attached to a WSL or SSH session that is the wrong machine, and the answer
/// is wrong in ways that do not throw: <c>Path.DirectorySeparatorChar</c> builds a Windows path
/// for a Linux host, and the <c>OperatingSystem.IsWindows() ? OrdinalIgnoreCase : Ordinal</c>
/// idiom compares a REMOTE path with the LOCAL machine's case rules — so
/// <c>/srv/App</c> and <c>/srv/app</c> compare equal when the GUI is on Windows, and a
/// containment check silently passes for a directory that is not the one it names. It is the
/// bare minimum, and only correct when the path belongs to this process.
/// </para>
///
/// <para>
/// <b>Why not hardcode <c>~</c>.</b> It is not a path, it is a per-shell alias for a per-session
/// directory: cmd.exe does not expand it at all, and two sessions sitting in their own homes both
/// render as <c>~</c> while naming different directories on different machines. Comparing or
/// storing the aliased form is how a working directory ends up meaning the wrong place — build
/// with <see cref="Expand"/>, compare with <see cref="PathEquals"/>, and alias only at the point
/// of display with <see cref="Collapse"/>.
/// </para>
///
/// <para>
/// Construct one from what the session itself reports (<c>sm.get-env</c> returns platform,
/// loginShell and home together), never from ambient process state.
/// </para>
/// </summary>
public sealed class PathDialect
{
    private PathDialect(char separator, char altSeparator, bool caseSensitive,
        ShellFamily shell, string? home)
    {
        Separator = separator;
        AltSeparator = altSeparator;
        CaseSensitive = caseSensitive;
        Shell = shell;
        Home = string.IsNullOrWhiteSpace(home) ? null : TrimTrailingSeparators(home!, separator, altSeparator);
    }

    public char Separator { get; }
    public char AltSeparator { get; }
    public bool CaseSensitive { get; }
    public ShellFamily Shell { get; }

    /// <summary>The session's home directory, or null when it has not reported one.</summary>
    public string? Home { get; }

    /// <summary>Comparison to use for any path string in this dialect.</summary>
    public StringComparison Comparison =>
        CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>True when this shell writes the home directory as <c>~</c>.</summary>
    public bool SupportsHomeAlias => Shell != ShellFamily.Cmd;

    public static PathDialect Windows(ShellFamily shell = ShellFamily.PowerShell, string? home = null)
        => new('\\', '/', caseSensitive: false, shell, home);

    public static PathDialect Posix(ShellFamily shell = ShellFamily.Posix, string? home = null)
        => new('/', '/', caseSensitive: true, shell, home);

    /// <summary>
    /// Builds the dialect for a session from what it reports about itself.
    /// </summary>
    /// <param name="platform">
    /// <c>Environment.OSVersion.Platform</c> as the session reports it — <c>Win32NT</c> or
    /// <c>Unix</c>. Anything unrecognized is treated as POSIX, the case-SENSITIVE choice, so an
    /// unknown host errs toward refusing a match rather than inventing one.
    /// </param>
    /// <param name="shell">The session's login shell (a path or a name); null infers from platform.</param>
    /// <param name="home">The session's home directory, used for alias expansion/collapse.</param>
    public static PathDialect For(string? platform, string? shell = null, string? home = null)
    {
        var isWindows = platform is { Length: > 0 }
            && platform.StartsWith("Win", StringComparison.OrdinalIgnoreCase);

        var family = ClassifyShell(shell, isWindows);
        return isWindows ? Windows(family, home) : Posix(family, home);
    }

    private static ShellFamily ClassifyShell(string? shell, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(shell))
            return isWindows ? ShellFamily.PowerShell : ShellFamily.Posix;

        // Match on the leaf name so a full path (/usr/bin/zsh, C:\...\pwsh.exe) classifies.
        var name = shell!.AsSpan();
        var cut = name.LastIndexOfAny('/', '\\');
        if (cut >= 0) name = name[(cut + 1)..];
        var leaf = name.ToString();
        var dot = leaf.LastIndexOf('.');
        if (dot > 0) leaf = leaf[..dot];

        return leaf.ToLowerInvariant() switch
        {
            "cmd" => ShellFamily.Cmd,
            "pwsh" or "powershell" => ShellFamily.PowerShell,
            _ => isWindows ? ShellFamily.PowerShell : ShellFamily.Posix,
        };
    }

    public bool IsSeparator(char c) => c == Separator || c == AltSeparator;

    /// <summary>
    /// True for a rooted path in THIS dialect — a drive or UNC root on Windows, a leading
    /// separator on POSIX. Note a POSIX-absolute path is not absolute on Windows and vice versa,
    /// which is the whole reason this is not <c>Path.IsPathRooted</c>.
    /// </summary>
    public bool IsAbsolute(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;

        if (Separator == '/')
            return path[0] == '/';

        if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
            return true;

        return path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]); // UNC
    }

    /// <summary>True when the path is written as the home alias (<c>~</c>, <c>~/x</c>).</summary>
    public bool IsHomeAlias(string? path)
    {
        if (!SupportsHomeAlias || string.IsNullOrEmpty(path) || path![0] != '~') return false;
        return path.Length == 1 || IsSeparator(path[1]);
    }

    /// <summary>
    /// Resolves a home alias against this session's home. Returns the input unchanged when it is
    /// not an alias, and null when it is one but the session has reported no home — a caller must
    /// not guess, because the only correct home lives on that host.
    /// </summary>
    public string? Expand(string? path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (!IsHomeAlias(path)) return path;
        if (Home is null) return null;

        var rest = path!.Length == 1 ? string.Empty : path[2..];
        return rest.Length == 0 ? Home : Join(Home, rest);
    }

    /// <summary>
    /// Renders a path for display, aliasing the home directory when this shell uses one. Display
    /// only — never store or compare the result.
    /// </summary>
    public string Collapse(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        if (!SupportsHomeAlias || Home is null) return path!;

        var normalized = TrimTrailingSeparators(path!, Separator, AltSeparator);
        if (normalized.Equals(Home, Comparison)) return "~";

        // Case-correct prefix test, and only on a segment boundary: /home/andy2 must not
        // collapse against /home/andy.
        if (normalized.Length > Home.Length
            && normalized.StartsWith(Home, Comparison)
            && IsSeparator(normalized[Home.Length]))
        {
            return "~" + Separator + normalized[(Home.Length + 1)..];
        }

        return path!;
    }

    /// <summary>Joins with this dialect's separator, tolerating separators already present.</summary>
    public string Join(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left)) return right ?? string.Empty;
        if (string.IsNullOrEmpty(right)) return left!;

        var l = TrimTrailingSeparators(left!, Separator, AltSeparator);
        var r = right!;
        var start = 0;
        while (start < r.Length && IsSeparator(r[start])) start++;

        return l + Separator + r[start..];
    }

    /// <summary>
    /// Compares two paths under THIS session's case rules, after normalizing separators and
    /// trailing separators. Aliases are expanded first, so <c>~</c> and the home directory
    /// compare equal.
    /// </summary>
    public bool PathEquals(string? a, string? b)
    {
        var na = NormalizeForCompare(a);
        var nb = NormalizeForCompare(b);
        if (na is null || nb is null) return na is null && nb is null;
        return na.Equals(nb, Comparison);
    }

    /// <summary>
    /// True when <paramref name="child"/> is <paramref name="root"/> or sits beneath it. The
    /// boundary check is on a separator, so <c>/srv/apps</c> is not under <c>/srv/app</c>.
    /// </summary>
    public bool IsUnder(string? child, string? root)
    {
        var c = NormalizeForCompare(child);
        var r = NormalizeForCompare(root);
        if (c is null || r is null) return false;
        if (c.Equals(r, Comparison)) return true;

        return c.Length > r.Length
            && c.StartsWith(r, Comparison)
            && c[r.Length] == Separator;
    }

    /// <summary>Rewrites separators to this dialect's and drops trailing ones.</summary>
    public string Normalize(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var ch in path) sb.Append(IsSeparator(ch) ? Separator : ch);
        return TrimTrailingSeparators(sb.ToString(), Separator, Separator);
    }

    private string? NormalizeForCompare(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var expanded = Expand(path);
        return expanded is null ? null : Normalize(expanded);
    }

    private static string TrimTrailingSeparators(string path, char sep, char alt)
    {
        var end = path.Length;
        // Keep a bare root ("/" or "C:\") intact rather than trimming it away to nothing.
        while (end > 1 && (path[end - 1] == sep || path[end - 1] == alt))
        {
            if (end == 3 && path[1] == ':') break;
            end--;
        }
        return end == path.Length ? path : path[..end];
    }
}
