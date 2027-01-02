using System.Text;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Resolves a <see cref="RepoIdentity"/> for a directory by READING FILES ONLY — no <c>git</c>
/// process. It runs after every command a session completes, so spawning git there would put a
/// process start (and a lock on the repository's index) behind every <c>ls</c>.
///
/// <para>
/// The walk: from the directory up, the first <c>.git</c> found is either the git directory or a
/// file whose <c>gitdir:</c> line names it (a linked worktree, a submodule). A git directory with a
/// <c>commondir</c> file is a linked worktree's: <c>HEAD</c> is read from the worktree's own git
/// directory, <c>config</c> from the common one. Every file read is capped
/// (<see cref="MaxSmallFileBytes"/>, <see cref="MaxConfigBytes"/>), because a <c>.git</c> file is
/// anything anyone wrote there.
/// </para>
/// </summary>
internal static class RepoIdentityResolver
{
    internal const int MaxSmallFileBytes = 4 * 1024;
    internal const int MaxConfigBytes = 256 * 1024;
    /// <summary>Directories walked up before giving up — a cycle guard, far above any real depth.</summary>
    private const int MaxDepth = 256;

    /// <summary>
    /// The identity of <paramref name="cwd"/>. Never throws: an unreadable or malformed repository
    /// is <c>error</c>, a directory that is not a filesystem path (a PowerShell provider path such
    /// as <c>HKLM:\</c>) or that has no <c>.git</c> above it is <c>none</c>.
    /// </summary>
    public static RepoIdentity Resolve(string? cwd) => Resolve(cwd, out _);

    /// <summary><see cref="Resolve(string?)"/>, and for an <c>error</c> what could not be read, for the daemon's log.</summary>
    /// <param name="files">Told of everything the identity depends on, each before it is read.</param>
    internal static RepoIdentity Resolve(string? cwd, out string? why, RepoFiles? files = null)
    {
        why = null;
        try
        {
            if (Locate(cwd, files) is not { } found) return RepoIdentity.NoRepo;
            if (found.GitDir is { } gitDir) return FromGitDir(found.Root, gitDir, files, out why);
            why = "the .git file names no git directory";
        }
        catch (Exception ex)
        {
            why = $"{ex.GetType().Name}: {ex.Message}";
        }
        return RepoIdentity.Failed;
    }

    /// <summary>
    /// The checkout holding <paramref name="cwd"/> and its git directory — its own, for a linked worktree
    /// or a submodule, where <c>.git</c> is a file. Null when there is no <c>.git</c> above it; a null
    /// <c>GitDir</c> when the <c>.git</c> file found names none. An unreadable one throws.
    /// </summary>
    internal static (string Root, string? GitDir)? Locate(string? cwd, RepoFiles? files = null)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var start = RepoPaths.StripProviderPrefix(cwd);
        if (!Path.IsPathFullyQualified(start)) return null;
        files?.Note(start);
        if (!Directory.Exists(start)) return null;

        var dir = start;
        for (var depth = 0; dir is not null && depth < MaxDepth; depth++)
        {
            var dotGit = Path.Combine(dir, ".git");
            files?.Note(dotGit);
            if (Directory.Exists(dotGit)) return (dir, dotGit);
            if (File.Exists(dotGit)) return (dir, GitDirNamedBy(dotGit));
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>The directory a <c>.git</c> FILE names: <c>gitdir: &lt;path&gt;</c>, relative to the file's directory. Null when it names none that exists.</summary>
    internal static string? GitDirNamedBy(string dotGitFile)
    {
        var text = ReadCapped(dotGitFile, MaxSmallFileBytes);
        if (text is null) return null;
        string? target = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                target = line["gitdir:".Length..].Trim();
                break;
            }
        }
        if (string.IsNullOrEmpty(target)) return null;
        var gitDir = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(dotGitFile)!, target));
        return Directory.Exists(gitDir) ? gitDir : null;
    }

    /// <summary>The git directory that all worktrees of a repository share, from one of theirs. Null when the one it names is not there.</summary>
    internal static string? CommonDirOf(string gitDir)
    {
        var commonFile = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commonFile)) return gitDir;
        var rel = ReadCapped(commonFile, MaxSmallFileBytes)?.Trim();
        if (string.IsNullOrEmpty(rel)) return null;
        var commonDir = Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(gitDir, rel));
        return Directory.Exists(commonDir) ? commonDir : null;
    }

    /// <summary>What the checkout holding a folder stands on, as its HEAD says: a branch's full name, or a commit. Null: neither, or it can't be read.</summary>
    internal static string? HeadOf(string folder)
    {
        try
        {
            if (Locate(folder) is not { GitDir: { } own } || ReadCapped(Path.Combine(own, "HEAD"), MaxSmallFileBytes)?.Trim() is not { } head) return null;
            return !head.StartsWith("ref:", StringComparison.Ordinal) ? IsObjectId(head) ? head : null
                : head["ref:".Length..].Trim() is var name && name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static RepoIdentity FromGitDir(string root, string gitDir, RepoFiles? files, out string? why)
    {
        why = null;
        files?.Note(Path.Combine(gitDir, "commondir"));
        files?.Note(Path.Combine(gitDir, "HEAD"));
        // A linked worktree's git directory names the repository's common directory.
        if (CommonDirOf(gitDir) is not { } commonDir) return Unreadable("its common directory is not there", out why);
        var linked = File.Exists(Path.Combine(gitDir, "commondir"));

        var head = ReadCapped(Path.Combine(gitDir, "HEAD"), MaxSmallFileBytes, out var unread)?.Trim();
        if (string.IsNullOrEmpty(head)) return Unreadable($"HEAD: {unread ?? "empty"}", out why);
        string? branch = null;
        var detached = false;
        if (head.StartsWith("ref:", StringComparison.Ordinal))
        {
            var reference = head["ref:".Length..].Trim();
            branch = reference.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? reference["refs/heads/".Length..]
                : reference;
            if (branch.Length == 0) return Unreadable("HEAD names no branch", out why);
        }
        else if (IsObjectId(head))
        {
            detached = true;
        }
        else
        {
            return Unreadable("HEAD is neither a reference nor a commit", out why);
        }

        files?.Note(Path.Combine(commonDir, "config"));
        var config = ReadCapped(Path.Combine(commonDir, "config"), MaxConfigBytes);
        var origin = config is null ? null : ReadOriginUrl(config);

        // The main checkout holds the common directory as its `.git`; a bare repository IS the
        // common directory.
        var mainRoot = linked
            ? (string.Equals(Path.GetFileName(commonDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    ".git", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(commonDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!
                : commonDir)
            : root;

        return new RepoIdentity(
            RepoIdentityStates.Repo,
            // A shell names its folder as it was typed, the system by where it really is: one repository, whichever it was.
            Root: RepoPaths.Canonicalize(RepoPaths.RealPath(root)),
            MainRoot: RepoPaths.Canonicalize(RepoPaths.RealPath(mainRoot)),
            Branch: branch,
            IsLinkedWorktree: linked,
            OriginUrl: origin is null ? null : RepoUrlNormalizer.Normalize(origin),
            Detached: detached);
    }

    private static RepoIdentity Unreadable(string reason, out string? why)
    {
        why = reason;
        return RepoIdentity.Failed;
    }

    private static bool IsObjectId(string s)
    {
        if (s.Length is not (40 or 64)) return false;
        foreach (var c in s)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    /// <summary>
    /// The <c>url</c> of <c>[remote "origin"]</c> in a git config file. Section names are
    /// case-insensitive, the subsection (<c>"origin"</c>) is not; keys are case-insensitive. The
    /// first <c>url</c> wins, as for git's own fetch url.
    /// </summary>
    internal static string? ReadOriginUrl(string config)
    {
        var inOrigin = false;
        foreach (var raw in config.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                var end = line.IndexOf(']');
                if (end < 0) { inOrigin = false; continue; }
                var header = line[1..end].Trim();
                inOrigin = IsOriginHeader(header);
                // `[remote "origin"] url = x` on one line is legal git config.
                line = line[(end + 1)..].Trim();
                if (line.Length == 0) continue;
            }
            if (!inOrigin) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            if (!string.Equals(line[..eq].Trim(), "url", StringComparison.OrdinalIgnoreCase)) continue;
            var value = StripComment(line[(eq + 1)..].Trim());
            return value.Length == 0 ? null : value;
        }
        return null;
    }

    private static bool IsOriginHeader(string header)
    {
        var space = header.IndexOfAny([' ', '\t']);
        if (space < 0) return false;
        if (!string.Equals(header[..space], "remote", StringComparison.OrdinalIgnoreCase)) return false;
        var sub = header[space..].Trim();
        return sub == "\"origin\"";
    }

    /// <summary>A value's unquoted text, with a trailing <c>#</c>/<c>;</c> comment outside quotes removed.</summary>
    private static string StripComment(string value)
    {
        var sb = new StringBuilder(value.Length);
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"') { quoted = !quoted; continue; }
            if (!quoted && c is '#' or ';') break;
            if (c == '\\' && i + 1 < value.Length) { sb.Append(value[++i]); continue; }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>The file's text, at most <paramref name="maxBytes"/> of it; null when it cannot be read.</summary>
    private static string? ReadCapped(string path, int maxBytes) => ReadCapped(path, maxBytes, out _);

    private static string? ReadCapped(string path, int maxBytes, out string? why)
    {
        why = null;
        try
        {
            if (!File.Exists(path)) { why = "not there"; return null; }
            // Never blocks: a `.git` that is a FIFO would hold the caller (the backlog's one tick) for good.
            using var handle = RegularFileOpen.Open(path, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 0);
            var buffer = new byte[Math.Min(maxBytes, Math.Max(0, (int)Math.Min(stream.Length, maxBytes)))];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}

/// <summary>
/// What one read of a repository's identity looked at: the folder, where a <c>.git</c> is or could appear above it, and the
/// files read. While none of it changed, the identity is what a new read would give (tests/Statewalk/models/repo-identity-kept.kdl).
/// </summary>
/// <param name="readAt">When the read began.</param>
internal sealed class RepoFiles(DateTimeOffset readAt)
{
    /// <summary>A file written this shortly before it was read can be written again at what looks like the same time.</summary>
    internal static readonly TimeSpan Young = TimeSpan.FromSeconds(2);

    /// <summary>Of a directory only that it is one: what is made or removed in it changes its time and not the identity.</summary>
    private readonly record struct Seen(bool Exists, bool IsDirectory, DateTime WrittenAt, long Length);

    private readonly List<(string Path, Seen Seen)> _noted = [];
    private bool _isUncertain;

    /// <summary>Call it before the path is read: what is written from here on is then a change.</summary>
    public void Note(string path)
    {
        if (Look(path) is not { } seen || seen is { Exists: true, IsDirectory: false } && readAt.UtcDateTime - seen.WrittenAt < Young) _isUncertain = true;
        else _noted.Add((path, seen));
    }

    /// <summary>Whether everything is as it was. Reads the disk; false where that can't be told.</summary>
    public bool AreUnchanged() => !_isUncertain && _noted.TrueForAll(n => Look(n.Path) == n.Seen);

    /// <summary>Null where it can't be told: not ours to look at, or a file behind a link, whose own time says nothing of the file's.</summary>
    private static Seen? Look(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var attributes = info.Attributes;
            if ((int)attributes == -1) return default(Seen);
            if (attributes.HasFlag(FileAttributes.Directory)) return new Seen(true, true, default, 0);
            return attributes.HasFlag(FileAttributes.ReparsePoint) ? null : new Seen(true, false, info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Path canonicalisation for repository identities, for Windows and POSIX paths alike.</summary>
internal static class RepoPaths
{
    private const string ProviderMarker = "FileSystem::";

    /// <summary>
    /// <c>Microsoft.PowerShell.Core\FileSystem::C:\x</c> → <c>C:\x</c>: the form a PowerShell
    /// location takes when it was reached through a provider-qualified path.
    /// </summary>
    public static string StripProviderPrefix(string path)
    {
        var i = path.IndexOf(ProviderMarker, StringComparison.OrdinalIgnoreCase);
        return i >= 0 ? path[(i + ProviderMarker.Length)..] : path;
    }

    /// <summary>
    /// A lexical canonical form, decided by the path's own shape rather than by the OS this
    /// process runs on (a test, or a GUI comparing two hosts' answers, sees both kinds):
    /// <list type="bullet">
    /// <item>Windows (<c>C:\</c>, <c>c:/</c>, <c>\\server\share</c>): backslashes, an upper-case
    /// drive letter, no <c>.</c>/<c>..</c> segments, no doubled or trailing separator.</item>
    /// <item>POSIX (<c>/…</c>): the same rules with forward slashes; <c>/</c> stays <c>/</c>.</item>
    /// </list>
    /// Anything else is returned trimmed of a trailing separator. Symlinks are not resolved (<see cref="RealPath"/> does).
    /// </summary>
    public static string Canonicalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        path = StripProviderPrefix(path);

        if (IsWindowsDrivePath(path))
        {
            var drive = char.ToUpperInvariant(path[0]) + ":";
            return drive + "\\" + string.Join('\\', Segments(path[2..], '\\', '/'));
        }
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) && path.Contains('\\'))
        {
            return @"\\" + string.Join('\\', Segments(path[2..], '\\', '/'));
        }
        if (path.StartsWith('/'))
        {
            return "/" + string.Join('/', Segments(path, '/'));
        }
        return path.Length > 1 ? path.TrimEnd('/', '\\') : path;
    }

    /// <summary>
    /// The folder a path leads to, with every link on the way followed: a folder is one folder whatever it is
    /// called, so two names for it must not count as two. Reads the disk; a path that can't be followed stays as it is.
    /// </summary>
    internal static string RealPath(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            for (var hops = 0; hops < 40; hops++)
            {
                var at = Path.GetPathRoot(full) ?? "";
                string? moved = null;
                foreach (var part in full[at.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    at = Path.Combine(at, part);
                    if (new DirectoryInfo(at).ResolveLinkTarget(returnFinalTarget: false) is not { } target) continue;
                    moved = Path.GetFullPath(target.FullName + full[at.Length..]);
                    break;
                }
                if (moved is null) return full;
                full = Path.TrimEndingDirectorySeparator(moved);
            }
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return path; }
    }

    internal static bool IsWindowsDrivePath(string path)
        => path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'
           && (path.Length == 2 || path[2] is '\\' or '/');

    private static List<string> Segments(string rest, params char[] separators)
    {
        var parts = new List<string>();
        foreach (var segment in rest.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(segment);
        }
        return parts;
    }
}

/// <summary>
/// One canonical form for a remote url, so the clones of one repository compare equal however
/// they were made: <c>https://user:token@GitHub.com/Acme/Repo.git</c>,
/// <c>git@github.com:Acme/Repo.git</c> and <c>ssh://git@github.com:22/Acme/Repo</c> are all
/// <c>github.com/Acme/Repo</c>.
///
/// <para>
/// The rules: the scheme and any userinfo (user, password, token) are dropped — a credential must
/// never leave the daemon in an identity; the host is lower-cased; a port is kept only when it is
/// not its scheme's default; the path keeps its case (hosts differ on whether it matters) but
/// loses a trailing <c>/</c> and <c>.git</c>, and any query or fragment. A local remote (a path or
/// <c>file://</c>) normalises to its canonical path, likewise without <c>.git</c>.
/// </para>
/// </summary>
internal static class RepoUrlNormalizer
{
    public static string Normalize(string url)
    {
        var u = url.Trim();
        if (u.Length == 0) return u;

        // file:// — a local path.
        if (u.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            var path = Uri.UnescapeDataString(u["file://".Length..]);
            // file:///C:/x → /C:/x → C:/x
            if (path.Length >= 3 && path[0] == '/' && RepoPaths.IsWindowsDrivePath(path[1..])) path = path[1..];
            return StripGitSuffix(RepoPaths.Canonicalize(path));
        }

        var schemeEnd = u.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0)
        {
            var scheme = u[..schemeEnd].ToLowerInvariant();
            var rest = u[(schemeEnd + 3)..];
            var cut = rest.IndexOfAny(['?', '#']);
            if (cut >= 0) rest = rest[..cut];
            var slash = rest.IndexOf('/');
            var authority = slash >= 0 ? rest[..slash] : rest;
            var path = slash >= 0 ? rest[slash..] : "";
            var at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority[(at + 1)..];
            var (host, port) = SplitPort(authority);
            var hostPart = host.ToLowerInvariant();
            if (port is not null && !IsDefaultPort(scheme, port)) hostPart += ":" + port;
            return hostPart + NormalizeRepoPath(path);
        }

        // scp-like: [user@]host:path — a colon before any slash, and not a drive letter.
        var colon = u.IndexOf(':');
        var firstSlash = u.IndexOfAny(['/', '\\']);
        if (colon > 0 && (firstSlash < 0 || colon < firstSlash) && !RepoPaths.IsWindowsDrivePath(u))
        {
            var authority = u[..colon];
            var at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority[(at + 1)..];
            var path = u[(colon + 1)..];
            if (!path.StartsWith('/')) path = "/" + path;
            return authority.ToLowerInvariant() + NormalizeRepoPath(path);
        }

        // A local path.
        return StripGitSuffix(RepoPaths.Canonicalize(u));
    }

    private static (string Host, string? Port) SplitPort(string authority)
    {
        // [::1]:22
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close > 0)
            {
                var host = authority[..(close + 1)];
                var tail = authority[(close + 1)..];
                return tail.StartsWith(':') && tail.Length > 1 ? (host, tail[1..]) : (host, null);
            }
        }
        var colon = authority.LastIndexOf(':');
        if (colon > 0 && colon < authority.Length - 1 && authority[(colon + 1)..].All(char.IsAsciiDigit))
            return (authority[..colon], authority[(colon + 1)..]);
        return (colon == authority.Length - 1 ? authority[..colon] : authority, null);
    }

    private static bool IsDefaultPort(string scheme, string port) => (scheme, port) switch
    {
        ("ssh", "22") or ("git+ssh", "22") or ("ssh+git", "22") => true,
        ("https", "443") => true,
        ("http", "80") => true,
        ("git", "9418") => true,
        _ => false,
    };

    /// <summary><c>/Acme//Repo.git/</c> → <c>/Acme/Repo</c>; empty stays empty.</summary>
    private static string NormalizeRepoPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return "";
        var joined = "/" + string.Join('/', segments);
        return StripGitSuffix(joined);
    }

    private static string StripGitSuffix(string s)
    {
        s = s.TrimEnd('/');
        return s.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && s.Length > 4 ? s[..^4] : s;
    }
}

/// <summary>
/// A small daemon-wide cache of <see cref="RepoIdentityResolver.Resolve"/>, keyed by the
/// directory asked about. An entry lives <see cref="Ttl"/> (60s): a repository's branch and
/// origin change under it, so nothing is cached forever, and a command whose first word is
/// <c>git</c>, or one that changed the folder, re-reads regardless (<see cref="Get"/> with <c>refresh</c>).
/// Whoever asks often and needs it as it is now has <see cref="GetCurrent"/>. An <c>error</c> is not kept. Bounded; when full it
/// forgets everything rather than tracking recency, which costs one re-read per directory.
/// </summary>
internal sealed class RepoIdentityCache(TimeProvider? time = null, Func<string?, RepoIdentity>? resolve = null)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    internal const int MaxEntries = 512;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (RepoIdentity Identity, DateTimeOffset ReadAt, RepoFiles Files)> _entries = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private string? _lastUnreadable;

    /// <summary>
    /// Every identity read from disk (not a cache hit), with the directory it was read for: the
    /// daemon's project registry records the repositories it sees from here.
    /// </summary>
    public Action<string, RepoIdentity>? Observed { get; set; }

    /// <summary>The identity of <paramref name="cwd"/>; read from disk when absent, stale, or <paramref name="refresh"/>.</summary>
    public RepoIdentity Get(string? cwd, bool refresh = false)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return RepoIdentity.NoRepo;
        var now = _time.GetUtcNow();
        if (!refresh)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(cwd, out var hit) && now - hit.ReadAt < Ttl) return hit.Identity;
            }
        }

        // The read is file I/O: never under the lock.
        var files = new RepoFiles(now);
        var identity = resolve is null ? Read(cwd, files) : resolve(cwd);
        try { Observed?.Invoke(cwd, identity); }
        catch (Exception) { /* bookkeeping only: never fails the read it describes */ }
        lock (_lock)
        {
            // An unreadable repository is not an answer to keep: `git init` in a terminal stands in the folder it makes,
            // so a look at that program's place can find a .git without its HEAD.
            if (identity.State == RepoIdentityStates.Error)
            {
                _entries.Remove(cwd);
                return identity;
            }
            if (_entries.Count >= MaxEntries && !_entries.ContainsKey(cwd)) _entries.Clear();
            _entries[cwd] = (identity, now, files);
        }
        return identity;
    }

    /// <summary>
    /// The identity of <paramref name="cwd"/> as it is now: the kept one while nothing it was read from changed, for at most <see cref="Ttl"/>,
    /// else read again. Looking whether something changed is file I/O too, a fraction of a read, and the project registry hears nothing of it.
    /// </summary>
    public RepoIdentity GetCurrent(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return RepoIdentity.NoRepo;
        bool isKept;
        (RepoIdentity Identity, DateTimeOffset ReadAt, RepoFiles Files) kept;
        lock (_lock) isKept = _entries.TryGetValue(cwd, out kept);
        return isKept && _time.GetUtcNow() - kept.ReadAt < Ttl && kept.Files.AreUnchanged() ? kept.Identity : Get(cwd, refresh: true);
    }

    /// <summary>Reads it, and logs why a repository could not be read: once, not for every look at the same one.</summary>
    private RepoIdentity Read(string cwd, RepoFiles files)
    {
        var identity = RepoIdentityResolver.Resolve(cwd, out var why, files);
        if (why is null) return identity;
        var said = $"repository of {cwd} not read: {why}";
        if (Interlocked.Exchange(ref _lastUnreadable, said) != said) ServerLog.Log(said);
        return identity;
    }

    /// <summary>
    /// Whether a command line may have changed what repository state looks like: its first word
    /// is <c>git</c> (or <c>git.exe</c>, or a path ending in either), after any leading <c>&amp;</c>
    /// call operator.
    /// </summary>
    public static bool IsGitCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var s = command.TrimStart();
        if (s.StartsWith('&')) s = s[1..].TrimStart();
        var end = 0;
        if (s.Length > 0 && s[0] is '"' or '\'')
        {
            var close = s.IndexOf(s[0], 1);
            var quoted = close > 0 ? s[1..close] : s[1..];
            return IsGitWord(quoted);
        }
        while (end < s.Length && !char.IsWhiteSpace(s[end]) && s[end] is not (';' or '|')) end++;
        return IsGitWord(s[..end]);
    }

    private static bool IsGitWord(string word)
    {
        var name = word;
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        return name.Equals("git", StringComparison.OrdinalIgnoreCase)
               || name.Equals("git.exe", StringComparison.OrdinalIgnoreCase);
    }
}
