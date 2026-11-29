using Xunit;
using BeagleTerm.PowerShell.FileSystem;

namespace BeagleTerm.Tests.PowerShell.FileSystem;

[Trait("Category", "FileSystem")]
public class FileSystemServiceTests : IDisposable
{
    private readonly FileSystemService _sut = new();
    private readonly string _testDir;

    public FileSystemServiceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"BeagleTermFsTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
    }

    /// <summary>
    /// Creates a file with the given content relative to _testDir.
    /// </summary>
    private string CreateFile(string relativePath, string content = "")
    {
        var fullPath = Path.Combine(_testDir, relativePath);
        var dir = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    /// <summary>
    /// Creates a subdirectory relative to _testDir.
    /// </summary>
    private string CreateSubDir(string relativePath)
    {
        var fullPath = Path.Combine(_testDir, relativePath);
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    // ---- FormatSize ----

    [Fact]
    public void FormatSize_Bytes()
    {
        Assert.Equal("123 B", FileSystemService.FormatSize(123));
    }

    [Fact]
    public void FormatSize_Kilobytes()
    {
        Assert.Equal("1.0 KB", FileSystemService.FormatSize(1024));
    }

    [Fact]
    public void FormatSize_Megabytes()
    {
        Assert.Equal("1.0 MB", FileSystemService.FormatSize(1024 * 1024));
    }

    [Fact]
    public void FormatSize_Gigabytes()
    {
        Assert.Equal("1.0 GB", FileSystemService.FormatSize(1024L * 1024 * 1024));
    }

    [Fact]
    public void FormatSize_Zero()
    {
        Assert.Equal("0 B", FileSystemService.FormatSize(0));
    }

    // ---- GetMimeType ----

    [Theory]
    [InlineData(".cs", "text/x-csharp")]
    [InlineData(".json", "application/json")]
    [InlineData(".txt", "text/plain")]
    [InlineData(".png", "image/png")]
    [InlineData(".pdf", "application/pdf")]
    public void GetMimeType_CommonExtensions(string ext, string expected)
    {
        Assert.Equal(expected, FileSystemService.GetMimeType(ext));
    }

    [Fact]
    public void GetMimeType_UnknownExtension()
    {
        Assert.Equal("application/octet-stream", FileSystemService.GetMimeType(".xyz123"));
    }

    [Fact]
    public void GetMimeType_CaseInsensitive()
    {
        Assert.Equal("application/json", FileSystemService.GetMimeType(".JSON"));
    }

    // ---- GetFilesAsync ----

    [Fact]
    public async Task GetFiles_ReturnsFilesInDirectory()
    {
        CreateFile("a.txt", "hello");
        CreateFile("b.cs", "code");

        var results = await _sut.GetFilesAsync(_testDir);

        Assert.Contains(results, r => r.Name == "a.txt");
        Assert.Contains(results, r => r.Name == "b.cs");
    }

    [Fact]
    public async Task GetFiles_ReturnsDirectories()
    {
        CreateSubDir("mydir");

        var results = await _sut.GetFilesAsync(_testDir);

        var dir = Assert.Single(results, r => r.Name == "mydir");
        Assert.True(dir.IsDirectory);
    }

    [Fact]
    public async Task GetFiles_Recurse_ReturnsNestedFiles()
    {
        CreateSubDir("sub");
        CreateFile("sub/nested.txt", "nested");

        var results = await _sut.GetFilesAsync(_testDir, recurse: true);

        Assert.Contains(results, r => r.Name == "nested.txt");
    }

    [Fact]
    public async Task GetFiles_DepthLimit()
    {
        CreateSubDir("level1/level2");
        CreateFile("level1/shallow.txt");
        CreateFile("level1/level2/deep.txt");

        var results = await _sut.GetFilesAsync(_testDir, recurse: true, depth: 1);

        Assert.Contains(results, r => r.Name == "shallow.txt");
        // depth=1 means we recurse into level1 but enumerate level2 entries
        // EnumerationOptions.MaxRecursionDepth=1 allows enumerating one level below root
        Assert.Contains(results, r => r.Name == "level2");
    }

    [Fact]
    public async Task GetFiles_FilterPattern()
    {
        CreateFile("data.txt");
        CreateFile("code.cs");

        var results = await _sut.GetFilesAsync(_testDir, filter: "*.txt");

        Assert.Single(results);
        Assert.Equal("data.txt", results[0].Name);
    }

    [Fact]
    public async Task GetFiles_IncludeExclude()
    {
        CreateFile("keep.txt");
        CreateFile("skip.log");
        CreateFile("also.txt");

        var results = await _sut.GetFilesAsync(_testDir,
            include: ["*.txt"],
            exclude: ["keep*"]);

        Assert.Single(results);
        Assert.Equal("also.txt", results[0].Name);
    }

    [Fact]
    public async Task GetFiles_HiddenFiles()
    {
        CreateFile(".hidden");
        CreateFile("visible.txt");

        // Without hidden flag, hidden files should be excluded
        var withoutHidden = await _sut.GetFilesAsync(_testDir, hidden: false);
        Assert.DoesNotContain(withoutHidden, r => r.Name == ".hidden");
        Assert.Contains(withoutHidden, r => r.Name == "visible.txt");

        // With hidden flag, all files should appear
        var withHidden = await _sut.GetFilesAsync(_testDir, hidden: true);
        Assert.Contains(withHidden, r => r.Name == ".hidden");
        Assert.Contains(withHidden, r => r.Name == "visible.txt");
    }

    [Fact]
    public async Task GetFiles_SortByName()
    {
        CreateFile("banana.txt");
        CreateFile("apple.txt");
        CreateFile("cherry.txt");

        var results = await _sut.GetFilesAsync(_testDir, sort: FileSortField.Name);

        Assert.Equal("apple.txt", results[0].Name);
        Assert.Equal("banana.txt", results[1].Name);
        Assert.Equal("cherry.txt", results[2].Name);
    }

    [Fact]
    public async Task GetFiles_SortBySize()
    {
        CreateFile("small.txt", "a");
        CreateFile("big.txt", new string('x', 1000));
        CreateFile("medium.txt", new string('y', 100));

        var results = await _sut.GetFilesAsync(_testDir, sort: FileSortField.Size);

        Assert.Equal("small.txt", results[0].Name);
        Assert.Equal("medium.txt", results[1].Name);
        Assert.Equal("big.txt", results[2].Name);
    }

    [Fact]
    public async Task GetFiles_SortByModified()
    {
        var path1 = CreateFile("first.txt");
        var path2 = CreateFile("second.txt");
        // Set explicit modified times
        File.SetLastWriteTimeUtc(path1, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(path2, new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var results = await _sut.GetFilesAsync(_testDir, sort: FileSortField.Modified);

        Assert.Equal("first.txt", results[0].Name);
        Assert.Equal("second.txt", results[1].Name);
    }

    [Fact]
    public async Task GetFiles_SortDescending()
    {
        CreateFile("a.txt");
        CreateFile("b.txt");
        CreateFile("c.txt");

        var results = await _sut.GetFilesAsync(_testDir, sort: FileSortField.Name, descending: true);

        Assert.Equal("c.txt", results[0].Name);
        Assert.Equal("b.txt", results[1].Name);
        Assert.Equal("a.txt", results[2].Name);
    }

    [Fact]
    public async Task GetFiles_EmptyDirectory()
    {
        var results = await _sut.GetFilesAsync(_testDir);

        Assert.Empty(results);
    }

    // ---- FindFilesAsync ----

    [Fact]
    public async Task FindFiles_ByNamePattern()
    {
        CreateFile("report.txt");
        CreateFile("data.csv");

        var results = await _sut.FindFilesAsync(_testDir, namePattern: "report*");

        Assert.Single(results);
        Assert.Equal("report.txt", results[0].Entry.Name);
    }

    [Fact]
    public async Task FindFiles_ByExtension()
    {
        CreateFile("code.cs");
        CreateFile("data.txt");
        CreateFile("more.cs");

        var results = await _sut.FindFilesAsync(_testDir, extension: ".cs");

        Assert.Equal(2, results.Length);
        Assert.All(results, r => Assert.Equal(".cs", r.Entry.Extension));
    }

    [Fact]
    public async Task FindFiles_ByContent()
    {
        CreateFile("haystack.txt", "line1\nthe needle is here\nline3");
        CreateFile("empty.txt", "nothing to see");

        var results = await _sut.FindFilesAsync(_testDir, content: "needle");

        Assert.Single(results);
        Assert.Equal("haystack.txt", results[0].Entry.Name);
        Assert.Contains("needle", results[0].MatchLine!);
        Assert.Equal(2, results[0].MatchLineNumber);
    }

    [Fact]
    public async Task FindFiles_ContentWithContext()
    {
        CreateFile("context.txt", "line1\nline2\nfound it\nline4\nline5");

        var results = await _sut.FindFilesAsync(_testDir, content: "found");

        Assert.Single(results);
        Assert.NotEmpty(results[0].ContextBefore);
        Assert.NotEmpty(results[0].ContextAfter);
        Assert.Contains("line2", results[0].ContextBefore);
        Assert.Contains("line4", results[0].ContextAfter);
    }

    /// <summary>Overlapping context and a match on the last line: what the whole-file read reported.</summary>
    [Fact]
    public void ContentSearch_Streamed_KeepsContextAroundAdjacentAndTrailingMatches()
    {
        var path = CreateFile("ctx.txt", "a\nhit1\nhit2\nb\nc\nd\nhit3");

        var m = FileSystemService.SearchFileContent(path, "hit", CancellationToken.None);

        Assert.Equal([2, 3, 7], m.Select(x => x.LineNumber));
        Assert.Equal(["a"], m[0].Before);
        Assert.Equal(["hit2", "b"], m[0].After);
        Assert.Equal(["a", "hit1"], m[1].Before);
        Assert.Equal(["b", "c"], m[1].After);
        Assert.Equal(["c", "d"], m[2].Before);
        Assert.Empty(m[2].After);
    }

    /// <summary>
    /// A file past the cap is not read at all. Sparse, so the test costs no disk; read whole, its
    /// zeros were one line of hundreds of megabytes of chars.
    /// </summary>
    [Fact]
    public void ContentSearch_SkipsAFileOverTheCap()
    {
        var path = CreateFile("huge.bin", "needle\n");
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
            fs.SetLength(FileSystemService.MaxContentSearchFileBytes + 1);

        Assert.Empty(FileSystemService.SearchFileContent(path, "needle", CancellationToken.None));
    }

    [Fact]
    public async Task FindFiles_BySizeRange()
    {
        CreateFile("tiny.txt", "a");
        CreateFile("big.txt", new string('x', 5000));

        var results = await _sut.FindFilesAsync(_testDir, minSize: 100, type: FileSearchType.File);

        Assert.Single(results);
        Assert.Equal("big.txt", results[0].Entry.Name);
    }

    [Fact]
    public async Task FindFiles_ByDateRange()
    {
        var oldPath = CreateFile("old.txt");
        var newPath = CreateFile("new.txt");
        File.SetLastWriteTimeUtc(oldPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newPath, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var results = await _sut.FindFilesAsync(_testDir,
            modifiedAfter: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            type: FileSearchType.File);

        Assert.Single(results);
        Assert.Equal("new.txt", results[0].Entry.Name);
    }

    [Fact]
    public async Task FindFiles_TypeFilter()
    {
        CreateFile("file.txt");
        CreateSubDir("adir");

        var fileResults = await _sut.FindFilesAsync(_testDir, type: FileSearchType.File);
        Assert.All(fileResults, r => Assert.False(r.Entry.IsDirectory));

        var dirResults = await _sut.FindFilesAsync(_testDir, type: FileSearchType.Directory);
        Assert.All(dirResults, r => Assert.True(r.Entry.IsDirectory));
    }

    [Fact]
    public async Task FindFiles_ResultLimit()
    {
        // Create more files than the max (1000)
        for (var i = 0; i < 1050; i++)
            CreateFile($"file{i:D4}.txt");

        var results = await _sut.FindFilesAsync(_testDir, type: FileSearchType.File);

        Assert.True(results.Length <= 1000);
    }

    // ---- MeasureDiskUsageAsync ----

    [Fact]
    public async Task MeasureDiskUsage_SingleDirectory()
    {
        CreateFile("a.bin", new string('x', 500));
        CreateFile("b.bin", new string('y', 300));

        var results = await _sut.MeasureDiskUsageAsync(_testDir);

        Assert.NotEmpty(results);
        // Root should report total size >= 800
        var root = results[0];
        Assert.True(root.Size >= 800);
        Assert.True(root.FileCount >= 2);
    }

    [Fact]
    public async Task MeasureDiskUsage_NestedDirectories()
    {
        CreateFile("root.txt", "root");
        CreateSubDir("child");
        CreateFile("child/nested.txt", "nested");

        var results = await _sut.MeasureDiskUsageAsync(_testDir);

        // Should have children (the "child" subdirectory)
        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task MeasureDiskUsage_DepthLimit()
    {
        CreateSubDir("a/b/c");
        CreateFile("a/b/c/deep.txt", "deep");

        var shallow = await _sut.MeasureDiskUsageAsync(_testDir, depth: 1);
        var deep = await _sut.MeasureDiskUsageAsync(_testDir, depth: 5);

        // Both should return results; deeper measurement traverses more
        Assert.NotEmpty(shallow);
        Assert.NotEmpty(deep);
    }

    [Fact]
    public async Task MeasureDiskUsage_ExcludePattern()
    {
        CreateSubDir("include_me");
        CreateFile("include_me/data.txt", "data");
        CreateSubDir("node_modules");
        CreateFile("node_modules/pkg.json", "pkg");

        var results = await _sut.MeasureDiskUsageAsync(_testDir, excludePattern: "node_modules");

        // The returned children should not contain node_modules
        if (results.Length > 0 && results[0].Children is not null)
        {
            Assert.DoesNotContain(results[0].Children!, c => c.Name == "node_modules");
        }
    }

    [Fact]
    public async Task MeasureDiskUsage_SizeRollup()
    {
        CreateFile("parent_file.txt", new string('a', 100));
        CreateSubDir("child");
        CreateFile("child/child_file.txt", new string('b', 200));

        // MeasureDiskUsageAsync returns children of root when children exist.
        // The "child" entry should roll up its own file sizes.
        var results = await _sut.MeasureDiskUsageAsync(_testDir, depth: 2);

        Assert.NotEmpty(results);
        var childEntry = results.FirstOrDefault(r => r.Name == "child");
        Assert.NotNull(childEntry);
        Assert.True(childEntry.Size >= 200, $"Child size was {childEntry.Size}, expected >= 200");
        Assert.True(childEntry.FileCount >= 1);
    }
}
