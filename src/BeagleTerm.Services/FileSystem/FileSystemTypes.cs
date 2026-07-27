namespace BeagleTerm.PowerShell.FileSystem;

/// <summary>
/// Type of file system entry to search for
/// </summary>
public enum FileSearchType
{
    File,
    Directory,
    Symlink,
    Any,
}

/// <summary>
/// Sort field for file listings
/// </summary>
public enum FileSortField
{
    Name,
    Size,
    Modified,
    Created,
    Extension,
    Type,
}

/// <summary>
/// Metadata for a file or directory entry
/// </summary>
public record FileEntry
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public long Size { get; init; }
    public string SizeHuman { get; init; } = "";
    public DateTime Modified { get; init; }
    public DateTime Created { get; init; }
    public DateTime Accessed { get; init; }
    public string? Extension { get; init; }
    public string? MimeType { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsSymlink { get; init; }
    public string? LinkTarget { get; init; }
    public bool IsHidden { get; init; }
    public string? Permissions { get; init; }
    public string? Owner { get; init; }
    public string? GitStatus { get; init; }
}

/// <summary>
/// A file entry with matching content context from a content search
/// </summary>
public record FileSearchResult
{
    public required FileEntry Entry { get; init; }
    public string? MatchLine { get; init; }
    public int MatchLineNumber { get; init; }
    public string[] ContextBefore { get; init; } = [];
    public string[] ContextAfter { get; init; } = [];
}

/// <summary>
/// Disk usage information for a directory or file
/// </summary>
public record DiskUsageEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public string SizeHuman { get; init; } = "";
    public int FileCount { get; init; }
    public int DirectoryCount { get; init; }
    public int Depth { get; init; }
    public List<DiskUsageEntry>? Children { get; init; }
}
