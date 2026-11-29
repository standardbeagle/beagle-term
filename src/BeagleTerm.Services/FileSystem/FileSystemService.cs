using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.FileSystem;

/// <summary>
/// Provides file system operations: listing, searching, and disk usage measurement.
/// All async methods accept CancellationToken and avoid throwing on I/O errors where possible.
/// </summary>
public sealed class FileSystemService
{
    private const int MaxSearchResults = 1000;
    private const int ContentContextLines = 2;

    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "application/javascript",
        [".mjs"] = "application/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".csv"] = "text/csv",
        [".md"] = "text/markdown",
        [".yaml"] = "text/yaml",
        [".yml"] = "text/yaml",
        [".toml"] = "application/toml",
        [".ini"] = "text/plain",
        [".cfg"] = "text/plain",
        [".conf"] = "text/plain",
        [".log"] = "text/plain",
        [".sh"] = "application/x-sh",
        [".bash"] = "application/x-sh",
        [".ps1"] = "application/x-powershell",
        [".py"] = "text/x-python",
        [".rb"] = "text/x-ruby",
        [".rs"] = "text/x-rust",
        [".go"] = "text/x-go",
        [".java"] = "text/x-java",
        [".cs"] = "text/x-csharp",
        [".ts"] = "text/typescript",
        [".tsx"] = "text/typescript",
        [".jsx"] = "text/javascript",
        [".svelte"] = "text/x-svelte",
        [".vue"] = "text/x-vue",
        [".sql"] = "application/sql",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".bmp"] = "image/bmp",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".7z"] = "application/x-7z-compressed",
        [".rar"] = "application/x-rar-compressed",
        [".exe"] = "application/x-executable",
        [".dll"] = "application/x-msdownload",
        [".so"] = "application/x-sharedlib",
        [".wasm"] = "application/wasm",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    /// <summary>
    /// Formats a byte count as a human-readable string (e.g. "1.2 KB", "3.4 MB").
    /// </summary>
    public static string FormatSize(long bytes)
    {
        if (bytes == 0)
            return "0 B";

        var absBytes = Math.Abs(bytes);
        var unitIndex = 0;
        var size = (double)absBytes;

        while (size >= 1024 && unitIndex < SizeUnits.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        var prefix = bytes < 0 ? "-" : "";
        return unitIndex == 0
            ? $"{prefix}{absBytes} B"
            : $"{prefix}{size:F1} {SizeUnits[unitIndex]}";
    }

    /// <summary>
    /// Returns the MIME type for a file extension, or "application/octet-stream" if unknown.
    /// </summary>
    public static string GetMimeType(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return "application/octet-stream";

        var ext = extension.StartsWith('.') ? extension : $".{extension}";
        return MimeTypes.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";
    }

    /// <summary>
    /// Lists file system entries in a directory with filtering, sorting, and optional recursion.
    /// </summary>
    public async Task<FileEntry[]> GetFilesAsync(
        string path,
        bool recurse = false,
        int? depth = null,
        string? filter = null,
        string[]? include = null,
        string[]? exclude = null,
        bool hidden = false,
        FileSortField sort = FileSortField.Name,
        bool descending = false,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath))
                return [];

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recurse,
                MaxRecursionDepth = depth ?? (recurse ? int.MaxValue : 0),
                IgnoreInaccessible = true,
                AttributesToSkip = hidden ? 0 : FileAttributes.Hidden,
            };

            var entries = new DirectoryInfo(fullPath)
                .EnumerateFileSystemInfos(filter ?? "*", options)
                .Where(info => MatchesPatterns(info.Name, include, exclude))
                .Where(info => hidden || !info.Name.StartsWith('.'));

            ct.ThrowIfCancellationRequested();

            var results = entries.Select(BuildFileEntry).ToList();
            return SortEntries(results, sort, descending).ToArray();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches for files recursively with multiple filter predicates.
    /// When content is specified, searches file contents line-by-line with surrounding context.
    /// Results are capped at 1000 to prevent memory issues.
    /// </summary>
    public async Task<FileSearchResult[]> FindFilesAsync(
        string path,
        string? namePattern = null,
        string? regex = null,
        string? extension = null,
        string? content = null,
        long? minSize = null,
        long? maxSize = null,
        DateTime? modifiedAfter = null,
        DateTime? modifiedBefore = null,
        FileSearchType type = FileSearchType.Any,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath))
                return [];

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
            };

            Regex? nameRegex = null;
            if (regex is not null)
                nameRegex = new Regex(regex, RegexOptions.Compiled | RegexOptions.IgnoreCase);

            var results = new List<FileSearchResult>();

            foreach (var info in new DirectoryInfo(fullPath).EnumerateFileSystemInfos("*", options))
            {
                ct.ThrowIfCancellationRequested();

                if (results.Count >= MaxSearchResults)
                    break;

                if (!MatchesSearchType(info, type))
                    continue;

                if (namePattern is not null && !MatchesWildcard(info.Name, namePattern))
                    continue;

                if (nameRegex is not null && !nameRegex.IsMatch(info.Name))
                    continue;

                if (extension is not null)
                {
                    var ext = extension.StartsWith('.') ? extension : $".{extension}";
                    if (!string.Equals(info.Extension, ext, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (info is FileInfo fileInfo)
                {
                    if (minSize.HasValue && fileInfo.Length < minSize.Value)
                        continue;
                    if (maxSize.HasValue && fileInfo.Length > maxSize.Value)
                        continue;
                }

                if (modifiedAfter.HasValue && info.LastWriteTimeUtc < modifiedAfter.Value)
                    continue;
                if (modifiedBefore.HasValue && info.LastWriteTimeUtc > modifiedBefore.Value)
                    continue;

                var entry = BuildFileEntry(info);

                if (content is not null && info is FileInfo fi)
                {
                    var contentMatches = SearchFileContent(fi.FullName, content, ct);
                    foreach (var match in contentMatches)
                    {
                        if (results.Count >= MaxSearchResults)
                            break;

                        results.Add(new FileSearchResult
                        {
                            Entry = entry,
                            MatchLine = match.Line,
                            MatchLineNumber = match.LineNumber,
                            ContextBefore = match.Before,
                            ContextAfter = match.After,
                        });
                    }
                }
                else if (content is null)
                {
                    results.Add(new FileSearchResult { Entry = entry });
                }
            }

            return results.ToArray();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Measures disk usage recursively, building a tree of entries with size rollups.
    /// </summary>
    public async Task<DiskUsageEntry[]> MeasureDiskUsageAsync(
        string path,
        int depth = 3,
        long minSize = 0,
        string? excludePattern = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath))
                return [];

            var root = MeasureDirectory(new DirectoryInfo(fullPath), 0, depth, excludePattern, ct);
            if (root is null)
                return [];

            // Return children filtered by minSize, or the root if no children
            if (root.Children is not null)
            {
                var filtered = root.Children
                    .Where(c => c.Size >= minSize)
                    .ToArray();
                return filtered.Length > 0 ? filtered : [root];
            }

            return root.Size >= minSize ? [root] : [];
        }, ct).ConfigureAwait(false);
    }


    private static FileEntry BuildFileEntry(FileSystemInfo info)
    {
        var isDirectory = info is DirectoryInfo;
        var isSymlink = info.LinkTarget is not null;
        long size = 0;

        if (info is FileInfo fi)
        {
            try { size = fi.Length; }
            catch (IOException) { }
        }

        string? permissions = null;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var mode = info.UnixFileMode;
                permissions = FormatUnixPermissions(mode);
            }
            catch (PlatformNotSupportedException) { }
        }

        return new FileEntry
        {
            Name = info.Name,
            FullPath = info.FullName,
            Size = size,
            SizeHuman = FormatSize(size),
            Modified = info.LastWriteTimeUtc,
            Created = info.CreationTimeUtc,
            Accessed = info.LastAccessTimeUtc,
            Extension = isDirectory ? null : info.Extension,
            MimeType = isDirectory ? null : GetMimeType(info.Extension),
            IsDirectory = isDirectory,
            IsSymlink = isSymlink,
            LinkTarget = info.LinkTarget,
            IsHidden = IsHiddenEntry(info),
            Permissions = permissions,
        };
    }

    private static bool IsHiddenEntry(FileSystemInfo info)
    {
        // Unix: name starts with dot
        if (info.Name.StartsWith('.'))
            return true;

        // Windows: Hidden file attribute
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return (info.Attributes & FileAttributes.Hidden) != 0;

        return false;
    }

    private static string FormatUnixPermissions(UnixFileMode mode)
    {
        Span<char> chars = stackalloc char[9];
        chars[0] = (mode & UnixFileMode.UserRead) != 0 ? 'r' : '-';
        chars[1] = (mode & UnixFileMode.UserWrite) != 0 ? 'w' : '-';
        chars[2] = (mode & UnixFileMode.UserExecute) != 0 ? 'x' : '-';
        chars[3] = (mode & UnixFileMode.GroupRead) != 0 ? 'r' : '-';
        chars[4] = (mode & UnixFileMode.GroupWrite) != 0 ? 'w' : '-';
        chars[5] = (mode & UnixFileMode.GroupExecute) != 0 ? 'x' : '-';
        chars[6] = (mode & UnixFileMode.OtherRead) != 0 ? 'r' : '-';
        chars[7] = (mode & UnixFileMode.OtherWrite) != 0 ? 'w' : '-';
        chars[8] = (mode & UnixFileMode.OtherExecute) != 0 ? 'x' : '-';
        return new string(chars);
    }

    private static bool MatchesPatterns(string name, string[]? include, string[]? exclude)
    {
        if (include is not null && include.Length > 0)
        {
            if (!include.Any(p => MatchesWildcard(name, p)))
                return false;
        }

        if (exclude is not null && exclude.Length > 0)
        {
            if (exclude.Any(p => MatchesWildcard(name, p)))
                return false;
        }

        return true;
    }

    private static bool MatchesWildcard(string name, string pattern)
    {
        // Convert glob pattern to regex: * -> .*, ? -> ., escape the rest
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(name, regexPattern, RegexOptions.IgnoreCase);
    }

    private static bool MatchesSearchType(FileSystemInfo info, FileSearchType type)
    {
        return type switch
        {
            FileSearchType.File => info is FileInfo,
            FileSearchType.Directory => info is DirectoryInfo,
            FileSearchType.Symlink => info.LinkTarget is not null,
            FileSearchType.Any => true,
            _ => true,
        };
    }

    private static IEnumerable<FileEntry> SortEntries(List<FileEntry> entries, FileSortField sort, bool descending)
    {
        IOrderedEnumerable<FileEntry> ordered = sort switch
        {
            FileSortField.Name => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            FileSortField.Size => entries.OrderBy(e => e.Size),
            FileSortField.Modified => entries.OrderBy(e => e.Modified),
            FileSortField.Created => entries.OrderBy(e => e.Created),
            FileSortField.Extension => entries.OrderBy(e => e.Extension ?? "", StringComparer.OrdinalIgnoreCase),
            FileSortField.Type => entries.OrderBy(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };

        return descending ? ordered.Reverse() : ordered;
    }

    /// <summary>
    /// Files larger than this are not searched for content. A content search walks a whole tree,
    /// and it read each file whole (<c>File.ReadAllLines</c>) — one multi-gigabyte log or disk
    /// image under the search root was the whole file in memory, twice (bytes, then strings).
    /// </summary>
    internal const long MaxContentSearchFileBytes = 16L * 1024 * 1024;

    internal static List<ContentMatch> SearchFileContent(string filePath, string searchText, CancellationToken ct)
    {
        var matches = new List<ContentMatch>();

        try
        {
            if (new FileInfo(filePath).Length > MaxContentSearchFileBytes)
                return matches;

            // Streamed: a rolling window holds the lines before a match, and a match stays open
            // until the lines after it have been read.
            var before = new Queue<string>(ContentContextLines);
            var open = new List<(ContentMatch Match, List<string> After)>();
            var lineNumber = 0;
            foreach (var line in File.ReadLines(filePath))
            {
                ct.ThrowIfCancellationRequested();
                lineNumber++;

                for (var k = open.Count - 1; k >= 0; k--)
                {
                    open[k].After.Add(line);
                    if (open[k].After.Count == ContentContextLines)
                    {
                        matches.Add(open[k].Match with { After = [.. open[k].After] });
                        open.RemoveAt(k);
                    }
                }

                if (matches.Count + open.Count < MaxSearchResults
                    && line.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                {
                    var match = new ContentMatch { Line = line, LineNumber = lineNumber, Before = [.. before], After = [] };
                    if (ContentContextLines == 0) matches.Add(match);
                    else open.Add((match, new List<string>(ContentContextLines)));
                }

                if (ContentContextLines > 0)
                {
                    if (before.Count == ContentContextLines) before.Dequeue();
                    before.Enqueue(line);
                }
            }

            foreach (var (match, after) in open)
                matches.Add(match with { After = [.. after] });
            matches.Sort((a, b) => a.LineNumber.CompareTo(b.LineNumber));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Skip files that can't be read (binary, locked, encoding issues)
        }

        return matches;
    }

    private static DiskUsageEntry? MeasureDirectory(DirectoryInfo dir, int currentDepth, int maxDepth, string? excludePattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (excludePattern is not null && MatchesWildcard(dir.Name, excludePattern))
            return null;

        long totalSize = 0;
        var fileCount = 0;
        var directoryCount = 0;
        List<DiskUsageEntry>? children = null;

        try
        {
            // Sum file sizes in this directory
            foreach (var file in dir.EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    totalSize += file.Length;
                    fileCount++;
                }
                catch (IOException) { }
            }

            // Recurse into subdirectories if within depth
            if (currentDepth < maxDepth)
            {
                children = [];
                foreach (var subDir in dir.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    directoryCount++;

                    var child = MeasureDirectory(subDir, currentDepth + 1, maxDepth, excludePattern, ct);
                    if (child is not null)
                    {
                        totalSize += child.Size;
                        fileCount += child.FileCount;
                        directoryCount += child.DirectoryCount;
                        children.Add(child);
                    }
                }

                if (children.Count == 0)
                    children = null;
            }
            else
            {
                // Beyond max depth: just count without building children
                foreach (var subDir in dir.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    directoryCount++;

                    try
                    {
                        var subSize = MeasureDirectoryFlat(subDir, excludePattern, ct);
                        totalSize += subSize.Size;
                        fileCount += subSize.Files;
                        directoryCount += subSize.Dirs;
                    }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (UnauthorizedAccessException) { }

        return new DiskUsageEntry
        {
            Path = dir.FullName,
            Name = dir.Name,
            Size = totalSize,
            SizeHuman = FormatSize(totalSize),
            FileCount = fileCount,
            DirectoryCount = directoryCount,
            Depth = currentDepth,
            Children = children,
        };
    }

    private static (long Size, int Files, int Dirs) MeasureDirectoryFlat(DirectoryInfo dir, string? excludePattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (excludePattern is not null && MatchesWildcard(dir.Name, excludePattern))
            return (0, 0, 0);

        long size = 0;
        var files = 0;
        var dirs = 0;

        try
        {
            foreach (var file in dir.EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    size += file.Length;
                    files++;
                }
                catch (IOException) { }
            }

            foreach (var subDir in dir.EnumerateDirectories())
            {
                ct.ThrowIfCancellationRequested();
                dirs++;

                var sub = MeasureDirectoryFlat(subDir, excludePattern, ct);
                size += sub.Size;
                files += sub.Files;
                dirs += sub.Dirs;
            }
        }
        catch (UnauthorizedAccessException) { }

        return (size, files, dirs);
    }

    /// <summary>
    /// Internal record for content search matches
    /// </summary>
    internal readonly record struct ContentMatch
    {
        public required string Line { get; init; }
        public required int LineNumber { get; init; }
        public required string[] Before { get; init; }
        public required string[] After { get; init; }
    }
}
