using System.Formats.Tar;
using System.IO.Compression;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The transport-neutral halves of tree upload: what a dropped tree measures, how it copies
/// locally, how it streams as a tar an SSH host can unpack, and the scripts the WSL and SSH
/// hosts are handed. The transports themselves are exercised end to end; these pin the parts
/// that decide correctness before any byte leaves the machine.
/// </summary>
public sealed class TreeUploadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-tree-" + Guid.NewGuid().ToString("N"));

    public TreeUploadTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string MakeTree()
    {
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(Path.Combine(src, "nested", "deeper"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(src, "nested", "b.txt"), "bravo-bravo");
        File.WriteAllBytes(Path.Combine(src, "nested", "deeper", "c.bin"), new byte[3000]);
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        return src;
    }

    [Fact]
    public void Inventory_CountsFilesAndBytesAcrossFilesAndDirectories()
    {
        var src = MakeTree();
        var lone = Path.Combine(_root, "lone.txt");
        File.WriteAllText(lone, "12345");

        var (files, bytes) = LocalTreeInventory.Measure([src, lone]);

        Assert.Equal(4, files);
        Assert.Equal(5 + 11 + 3000 + 5, bytes);
    }

    [Fact]
    public async Task LocalCopy_PlacesEachItemUnderItsOwnName_AndReportsProgress()
    {
        var src = MakeTree();
        var lone = Path.Combine(_root, "lone.txt");
        File.WriteAllText(lone, "12345");
        var dst = Path.Combine(_root, "dst");
        var reports = new List<TreeUploadProgress>();

        var result = await LocalTreeCopy.CopyAsync([src, lone], dst,
            new SyncProgress(reports.Add), CancellationToken.None);

        Assert.Equal("copy", result.Method);
        Assert.Equal(4, result.FilesTransferred);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dst, "src", "a.txt")));
        Assert.Equal("bravo-bravo", File.ReadAllText(Path.Combine(dst, "src", "nested", "b.txt")));
        Assert.Equal(3000, new FileInfo(Path.Combine(dst, "src", "nested", "deeper", "c.bin")).Length);
        Assert.True(Directory.Exists(Path.Combine(dst, "src", "empty")), "empty directories travel too");
        Assert.Equal("12345", File.ReadAllText(Path.Combine(dst, "lone.txt")));
        Assert.Equal(result.TotalBytes, reports[^1].BytesTransferred);
        Assert.Equal(reports[^1].TotalBytes, reports[^1].BytesTransferred);
    }

    [Fact]
    public async Task LocalCopy_MissingSource_Throws()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            LocalTreeCopy.CopyAsync([Path.Combine(_root, "nope")], Path.Combine(_root, "dst"), null, CancellationToken.None));
    }

    [Fact]
    public async Task TarStream_UnpacksToTheSameTree_WithForwardSlashEntryNames()
    {
        var src = MakeTree();
        var lone = Path.Combine(_root, "lone.txt");
        File.WriteAllText(lone, "12345");
        using var buffer = new MemoryStream();

        var result = await TarTreeStreamer.WriteAsync([src, lone], buffer, null, CancellationToken.None);

        Assert.Equal("tar-ssh", result.Method);
        Assert.Equal(4, result.FilesTransferred);

        // Read it back the way the host would: gunzip, then walk entries.
        buffer.Position = 0;
        var names = new List<string>();
        var contents = new Dictionary<string, string>();
        await using (var gunzip = new GZipStream(buffer, CompressionMode.Decompress))
        await using (var reader = new TarReader(gunzip))
        {
            while (await reader.GetNextEntryAsync() is { } entry)
            {
                names.Add(entry.Name);
                if (entry.EntryType == TarEntryType.RegularFile && entry.DataStream is { } data)
                    contents[entry.Name] = await new StreamReader(data).ReadToEndAsync();
            }
        }

        Assert.Contains("src/", names);
        Assert.Contains("src/nested/", names);
        Assert.Contains("src/empty/", names);
        Assert.Contains("src/a.txt", names);
        Assert.Contains("src/nested/deeper/c.bin", names);
        Assert.Contains("lone.txt", names);
        Assert.DoesNotContain(names, n => n.Contains('\\'));
        Assert.Equal("alpha", contents["src/a.txt"]);
        Assert.Equal("12345", contents["lone.txt"]);
    }

    [Fact]
    public void WslScript_TranslatesWithWslpath_PrefersRsync_QuotesEverything()
    {
        var script = WslTreeUploadScript.Build([@"C:\Users\me\My Docs\proj", @"D:\it's.txt"], "/home/me/dest dir");

        Assert.Contains("wslpath -u 'C:\\Users\\me\\My Docs\\proj'", script);
        Assert.Contains("wslpath -u 'D:\\it'\\''s.txt'", script);
        Assert.Contains("DST='/home/me/dest dir'", script);
        Assert.Contains("command -v rsync", script);
        Assert.Contains("rsync -a \"$SRC\" \"$DST/\"", script);
        Assert.Contains("cp -a \"$SRC\" \"$DST/\"", script);
        Assert.StartsWith("set -e;", script);
        Assert.EndsWith("echo \"METHOD=$M\"", script);
    }

    [Fact]
    public void WslScript_TildeDestination_ExpandsThroughHome()
    {
        Assert.Contains("DST=\"$HOME\"/'proj'", WslTreeUploadScript.Build([@"C:\x"], "~/proj"));
        Assert.Contains("DST=\"$HOME\";", WslTreeUploadScript.Build([@"C:\x"], "~"));
    }

    [Theory]
    [InlineData("scan\nMETHOD=rsync\n", "rsync")]
    [InlineData("METHOD=cp", "cp")]
    [InlineData("", "wsl")]
    public void WslScript_ParsesTheMethodItReported(string stdout, string expected)
        => Assert.Equal(expected, WslTreeUploadScript.ParseMethod(stdout));

    [Fact]
    public void SshCommand_MakesTheDirectoryAndUnpacksIntoIt()
    {
        Assert.Equal("mkdir -p '/srv/app' && tar xzf - -C '/srv/app'", SshTreeUploadCommand.Build("/srv/app"));
        Assert.Equal("mkdir -p \"$HOME\"/'in' && tar xzf - -C \"$HOME\"/'in'", SshTreeUploadCommand.Build("~/in"));
        Assert.Equal("mkdir -p '/a'\\''b' && tar xzf - -C '/a'\\''b'", SshTreeUploadCommand.Build("/a'b"));
    }

    /// <summary>Progress&lt;T&gt; posts to a sync context; tests want the report now.</summary>
    private sealed class SyncProgress(Action<TreeUploadProgress> report) : IProgress<TreeUploadProgress>
    {
        public void Report(TreeUploadProgress value) => report(value);
    }
}
