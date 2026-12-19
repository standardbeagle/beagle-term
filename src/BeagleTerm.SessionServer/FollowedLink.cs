namespace BeagleTerm.SessionServer;

/// <summary>
/// What a path is once its links are followed: a symbolic link on Unix, a symbolic link or a
/// junction on Windows. <c>file.*</c> and <c>filetree.*</c> describe the file a user is looking at,
/// and that is the link's TARGET: its size, its type and its modification time.
///
/// <para>
/// .NET does not follow links for metadata. On Unix <see cref="FileInfo.Length"/> and
/// <see cref="FileSystemInfo.LastWriteTimeUtc"/> come from <c>lstat</c>, so a link to a 40 MB video
/// reported the length of the link text (64 bytes) and the link's own mtime; on Windows a link's
/// reparse point reports a length of 0. A ranged <c>file.serve</c> then told the viewer the video
/// was 64 bytes long, and it could not load. Opening and reading (<c>open(2)</c>, <c>CreateFile</c>)
/// already follow links; only the metadata did not.
/// </para>
///
/// <para>
/// Following links is right for <c>file.*</c> because it is an arbitrary-filesystem capability
/// bounded by the daemon's uid, not by a path prefix (AGENTS.md, security requirement 1): a link
/// reaches nothing the absolute path of its target would not. Anything that needs containment
/// resolves through <c>GitRpcHandler.ResolveContainedChild</c>, which refuses reparse points and
/// must keep doing so; never use this there.
/// </para>
/// </summary>
internal readonly record struct FollowedLink
{
    /// <summary>The path as asked for.</summary>
    public required string Path { get; init; }

    /// <summary>The path is itself a link (symlink or junction).</summary>
    public bool IsLink { get; init; }

    /// <summary>The link's target text as stored in the link; null when the path is not a link.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>
    /// The link leads nowhere: its target does not exist, or the chain loops. Always false for a
    /// path that is not a link.
    /// </summary>
    public bool Broken { get; init; }

    /// <summary>
    /// The file system entry metadata should be read from: the final target for a working link, the
    /// path itself otherwise (including a broken link, so its own mtime can still be shown).
    /// </summary>
    public required FileSystemInfo Info { get; init; }

    /// <summary>The followed entry is a directory.</summary>
    public bool IsDirectory => !Broken && Info is DirectoryInfo;

    /// <summary>Byte length of the followed file; 0 for a directory or a broken link.</summary>
    public long Length => !Broken && Info is FileInfo { Exists: true } file ? file.Length : 0;

    /// <summary>
    /// Describes <paramref name="path"/>. Never throws for a missing path or a broken link; the caller
    /// asks <see cref="Exists"/>.
    /// </summary>
    public static FollowedLink Inspect(string path)
    {
        // Directory.Exists / File.Exists follow links, so a link to a directory is a DirectoryInfo here.
        FileSystemInfo self = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);

        string? linkTarget;
        try { linkTarget = self.LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { linkTarget = null; }

        if (linkTarget is null)
            return new FollowedLink { Path = path, Info = self };

        FileSystemInfo? final;
        try { final = self.ResolveLinkTarget(returnFinalTarget: true); }
        // A loop (ELOOP / too many levels) or an unreadable hop: the link leads nowhere usable.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { final = null; }

        if (final is null)
            return new FollowedLink { Path = path, IsLink = true, LinkTarget = linkTarget, Broken = true, Info = self };

        // ResolveLinkTarget answers with the same Info type as the link it started from; classify the
        // target by what is actually there.
        var finalPath = final.FullName;
        if (Directory.Exists(finalPath))
            return new FollowedLink { Path = path, IsLink = true, LinkTarget = linkTarget, Info = new DirectoryInfo(finalPath) };
        if (File.Exists(finalPath))
            return new FollowedLink { Path = path, IsLink = true, LinkTarget = linkTarget, Info = new FileInfo(finalPath) };
        return new FollowedLink { Path = path, IsLink = true, LinkTarget = linkTarget, Broken = true, Info = self };
    }

    /// <summary>Something is there: a followed file or directory, or a broken link.</summary>
    public bool Exists => IsLink || Info.Exists;

    /// <summary>
    /// Byte length of the file <paramref name="path"/> names, following links. Used where a length
    /// bounds or describes a transfer (caps, budgets, Content-Range), which must be the bytes a read
    /// of the path will actually return.
    /// </summary>
    public static long LengthOf(string path) => Inspect(path).Length;

    /// <summary>Last write time (UTC) of what <paramref name="path"/> names, following links.</summary>
    public DateTime LastWriteTimeUtc
    {
        get
        {
            try { return Info.LastWriteTimeUtc; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.UnixEpoch; }
        }
    }
}
