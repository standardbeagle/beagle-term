namespace BeagleTerm.SessionServer.Capabilities.CodeIntel;

/// <summary>
/// A request's caller-named mistake, answered as InvalidParams with <see cref="Exception.Message"/>.
/// Every message is a constant written here, never text derived from the host.
/// </summary>
public sealed class CodeIntelRequestException(string message) : ArgumentException(message);

/// <summary>
/// The provider was reached and failed. <see cref="Exception.Message"/> is the PUBLIC message
/// (allowlisted, written by the adapter); <see cref="Exception.InnerException"/> carries the detail
/// that goes to the daemon log only.
/// </summary>
public sealed class CodeIntelProviderException : Exception
{
    public const string CouldNotAnswer = "The code index could not answer";
    public const string Malformed = "The code index returned a malformed answer";
    public const string TimedOut = "The code index did not answer in time";

    public CodeIntelProviderException(string publicMessage, Exception? inner = null) : base(publicMessage, inner) { }
}

/// <summary>
/// A project root on the daemon's host, resolved once per request: provider prefix stripped
/// (<c>Microsoft.PowerShell.Core\FileSystem::</c>, as a PowerShell cwd carries it), fully qualified,
/// an existing directory, every symbolic link on the way resolved — the same canonical form an
/// indexer computes, so "is this the server for my root" compares like with like.
///
/// <para>
/// Every path a request names is held to it (<see cref="Contain"/>), in the shape of
/// <c>GitRpcHandler.ResolveContainedChild</c> (Security requirement 1): no escape through
/// <c>..</c> or an absolute path elsewhere, and no symbolic link or reparse point between the root
/// and the target. Nothing here opens the target — the provider reads its own index, not the file —
/// so there is no handle to re-check; the containment is what bounds what a provider is ASKED about.
/// </para>
/// </summary>
public sealed class CodeRoot
{
    internal const string RootRequired = "'root' must be an absolute path to a directory";
    internal const string RootIsFilesystemRoot = "'root' must be a project directory, not a filesystem root";
    internal const string PathEscapes = "must be a path inside the project root";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private CodeRoot(string path) => Path = path;

    /// <summary>Canonical absolute path in the host's own dialect, no trailing separator.</summary>
    public string Path { get; }

    public override string ToString() => Path;

    /// <summary>Resolves <paramref name="root"/>, or throws <see cref="CodeIntelRequestException"/>.</summary>
    public static CodeRoot Resolve(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || root.Contains('\0')) throw new CodeIntelRequestException(RootRequired);
        var start = StripProviderPrefix(root.Trim());
        if (!System.IO.Path.IsPathFullyQualified(start)) throw new CodeIntelRequestException(RootRequired);

        string full;
        try
        {
            full = Canonicalize(System.IO.Path.GetFullPath(start));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            throw new CodeIntelRequestException(RootRequired);
        }

        if (!Directory.Exists(full)) throw new CodeIntelRequestException(RootRequired);
        if (string.Equals(System.IO.Path.GetPathRoot(full)?.TrimEnd('/', '\\'), full.TrimEnd('/', '\\'), PathComparison))
            throw new CodeIntelRequestException(RootIsFilesystemRoot);
        return new CodeRoot(full);
    }

    /// <summary>
    /// <paramref name="path"/> (root-relative, or absolute inside the root) as a root-relative,
    /// '/'-separated path — "" for the root itself, null when <paramref name="path"/> is empty.
    /// Throws <see cref="CodeIntelRequestException"/> naming <paramref name="name"/> on any escape.
    /// </summary>
    public string? Contain(string? path, string name)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var refusal = $"'{name}' {PathEscapes}";
        if (path.Contains('\0')) throw new CodeIntelRequestException(refusal);

        string full;
        try
        {
            var candidate = StripProviderPrefix(path.Trim());
            full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.IsPathRooted(candidate)
                ? System.IO.Path.GetFullPath(candidate)
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, candidate)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CodeIntelRequestException(refusal);
        }

        if (string.Equals(full, Path, PathComparison)) return "";
        if (!full.StartsWith(Path + System.IO.Path.DirectorySeparatorChar, PathComparison))
            throw new CodeIntelRequestException(refusal);

        var relative = System.IO.Path.GetRelativePath(Path, full);
        var current = Path;
        foreach (var segment in relative.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))
        {
            current = System.IO.Path.Combine(current, segment);
            try
            {
                if (!File.Exists(current) && !Directory.Exists(current)) continue;
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new CodeIntelRequestException(refusal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CodeIntelRequestException(refusal);
            }
        }
        return relative.Replace('\\', '/');
    }

    /// <summary>
    /// A provider's path (absolute, or already root-relative) as a root-relative '/'-path, or null
    /// when it lies outside the root — such a hit is dropped, never passed on as somewhere else.
    /// Pure string work: the provider's paths are the index's, not the caller's.
    /// </summary>
    public string? Relativize(string? providerPath)
    {
        if (string.IsNullOrEmpty(providerPath)) return null;
        var p = providerPath.Replace('\\', '/');
        var root = Path.Replace('\\', '/').TrimEnd('/');
        if (IsAbsoluteAnyDialect(p))
        {
            if (string.Equals(p.TrimEnd('/'), root, PathComparison)) return "";
            return p.StartsWith(root + "/", PathComparison) ? p[(root.Length + 1)..] : null;
        }
        // Already relative ("." is lci's name for the root itself): refuse an escape rather than resolve it.
        if (p is "." or "./") return "";
        foreach (var segment in p.Split('/'))
            if (segment == "..") return null;
        return p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p;
    }

    private static bool IsAbsoluteAnyDialect(string p)
        => p.StartsWith('/') || (p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '/');

    internal static string StripProviderPrefix(string path)
    {
        var i = path.IndexOf("::", StringComparison.Ordinal);
        return i >= 0 && path[..i].EndsWith("FileSystem", StringComparison.OrdinalIgnoreCase) ? path[(i + 2)..] : path;
    }

    /// <summary>Resolves every symbolic link along <paramref name="full"/>, segment by segment.</summary>
    private static string Canonicalize(string full)
    {
        var root = System.IO.Path.GetPathRoot(full) ?? "";
        var current = root;
        var rest = full[root.Length..].Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in rest)
        {
            current = System.IO.Path.Combine(current, segment);
            var info = new DirectoryInfo(current);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                current = System.IO.Path.TrimEndingDirectorySeparator(target.FullName);
        }
        return System.IO.Path.TrimEndingDirectorySeparator(current.Length == 0 ? full : current);
    }
}
