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

        var (files, bytes, skippedLinks) = LocalTreeInventory.Measure([src, lone]);

        Assert.Equal(4, files);
        Assert.Equal(5 + 11 + 3000 + 5, bytes);
        Assert.Empty(skippedLinks);
    }

    [SkippableFact]
    public void Inventory_SkipsSymlinkedEntries_WithoutFollowingThem_AndReportsThem()
    {
        var src = MakeTree();
        var linkedFile = Path.Combine(src, "shortcut.txt");
        var outsideTarget = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outsideTarget, "should never travel");
        try { File.CreateSymbolicLink(linkedFile, outsideTarget); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Symbolic link creation is unavailable"); }

        try
        {
            var (files, bytes, skippedLinks) = LocalTreeInventory.Measure([src]);

            // The three real files from MakeTree(), never the symlink or what it points to.
            Assert.Equal(3, files);
            Assert.Equal(5 + 11 + 3000, bytes);
            Assert.Contains(linkedFile, skippedLinks);
        }
        finally { File.Delete(linkedFile); }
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

    [Theory]
    [InlineData("src")]
    [InlineData("src/child/new")]
    [InlineData(".")]
    public async Task LocalCopy_OverlapRejectsWholeBatchBeforeMutation(string destination)
    {
        var src = MakeTree();
        var first = Path.Combine(_root, "first.txt");
        File.WriteAllText(first, "unchanged");
        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray();

        await Assert.ThrowsAsync<IOException>(() => LocalTreeCopy.CopyAsync([first, src],
            Path.Combine(_root, destination), null, CancellationToken.None));

        Assert.Equal(before, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal("unchanged", File.ReadAllText(first));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(src, "a.txt")));
    }

    [Fact]
    public async Task LocalCopy_SiblingWithSamePrefix_IsAllowed()
    {
        var src = MakeTree();
        var dst = Path.Combine(_root, "src-other");
        await LocalTreeCopy.CopyAsync([src], dst, null, CancellationToken.None);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dst, "src", "a.txt")));
    }

    [Fact]
    public async Task LocalCopy_FilesystemRootSource_IsRejectedBeforeInventory()
    {
        var dst = Path.Combine(_root, "dst");
        await Assert.ThrowsAsync<IOException>(() => LocalTreeCopy.CopyAsync(
            [Path.GetPathRoot(_root)!], dst, null, CancellationToken.None));
        Assert.False(Directory.Exists(dst));
    }

    [SkippableFact]
    public async Task LocalCopy_DestinationAliasIntoSource_IsRejectedBeforeMutation()
    {
        var src = MakeTree();
        var alias = Path.Combine(_root, "alias");
        try { Directory.CreateSymbolicLink(alias, src); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Directory symbolic link creation is unavailable"); }
        try
        {
            await Assert.ThrowsAsync<IOException>(() => LocalTreeCopy.CopyAsync([src],
                Path.Combine(alias, "new"), null, CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(src, "new")));
        }
        finally { Directory.Delete(alias); }
    }

    [SkippableFact]
    public async Task LocalCopy_SourceDirectoryLoop_IsSkippedNeverFollowed()
    {
        // A repo with node_modules/.bin-style symlinks used to fail the WHOLE drop
        // (LocalTreeInventory.Measure threw on the first reparse point it saw). A
        // self-referential loop is the sharpest case: if it were followed instead of skipped,
        // this walks forever rather than merely copying too much.
        var src = MakeTree();
        var loop = Path.Combine(src, "loop");
        try { Directory.CreateSymbolicLink(loop, src); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Directory symbolic link creation is unavailable"); }
        var dst = Path.Combine(_root, "dst");
        try
        {
            var result = await LocalTreeCopy.CopyAsync([src], dst, null, CancellationToken.None);

            Assert.False(Directory.Exists(Path.Combine(dst, "src", "loop")),
                "a symlinked directory must never be followed or copied");
            Assert.Contains(loop, result.SkippedLinks);
            Assert.Equal(3, result.FilesTransferred);
            Assert.Equal("alpha", File.ReadAllText(Path.Combine(dst, "src", "a.txt")));
        }
        finally { Directory.Delete(loop); }
    }

    [SkippableFact]
    public async Task LocalCopy_DestinationDescendantLink_IsRefusedAndNothingEscapes()
    {
        // <dst>/src is a pre-existing link to a directory OUTSIDE dst: File.Create would follow it.
        var src = MakeTree();
        var dst = Path.Combine(_root, "dst");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(dst);
        Directory.CreateDirectory(outside);
        var link = Path.Combine(dst, "src");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Directory symbolic link creation is unavailable"); }
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                LocalTreeCopy.CopyAsync([src], dst, null, CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { Directory.Delete(link); }
    }

    [SkippableFact]
    public async Task LocalCopy_DestinationNestedFileLink_IsRefusedAndTargetUntouched()
    {
        var src = MakeTree();
        var dst = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(dst, "src"));
        var victim = Path.Combine(_root, "victim.txt");
        File.WriteAllText(victim, "original");
        var link = Path.Combine(dst, "src", "a.txt");
        try { File.CreateSymbolicLink(link, victim); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Symbolic link creation is unavailable"); }
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                LocalTreeCopy.CopyAsync([src], dst, null, CancellationToken.None));
            Assert.Equal("original", File.ReadAllText(victim));
        }
        finally { File.Delete(link); }
    }

    [SkippableFact]
    public async Task LocalCopy_LinkedSourceRoot_IsSkippedNotWalked()
    {
        var real = MakeTree();
        var rootLink = Path.Combine(_root, "rootlink");
        try { Directory.CreateSymbolicLink(rootLink, real); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Directory symbolic link creation is unavailable"); }
        var dst = Path.Combine(_root, "dst");
        try
        {
            var (files, _, skipped) = LocalTreeInventory.Measure([rootLink]);
            Assert.Equal(0, files);
            Assert.Contains(rootLink, skipped);

            var result = await LocalTreeCopy.CopyAsync([rootLink], dst, null, CancellationToken.None);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Contains(rootLink, result.SkippedLinks);
            Assert.False(Directory.Exists(Path.Combine(dst, "rootlink")));
        }
        finally { Directory.Delete(rootLink); }
    }

    /// <summary>
    /// The target was opened with File.Create before the first byte was copied, so an upload
    /// that failed or was cancelled part-way had already truncated the file it was replacing.
    /// </summary>
    [Fact]
    public async Task CopyFile_InterruptedCopy_LeavesTheExistingTargetIntact_AndNoTempFile()
    {
        var dir = Path.Combine(_root, "interrupted");
        Directory.CreateDirectory(dir);
        var source = Path.Combine(dir, "new.bin");
        var target = Path.Combine(dir, "existing.txt");
        await File.WriteAllBytesAsync(source, new byte[256 * 1024]);
        await File.WriteAllTextAsync(target, "original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LocalTreeCopy.CopyFileAsync(source, target, cts.Token));

        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Equal(["existing.txt", "new.bin"],
            Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public async Task CopyFile_ReplacesAnExistingTarget()
    {
        var dir = Path.Combine(_root, "replace");
        Directory.CreateDirectory(dir);
        var source = Path.Combine(dir, "new.txt");
        var target = Path.Combine(dir, "existing.txt");
        await File.WriteAllTextAsync(source, "replacement");
        await File.WriteAllTextAsync(target, "original");

        var copied = await LocalTreeCopy.CopyFileAsync(source, target, CancellationToken.None);

        Assert.Equal("replacement".Length, copied);
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task LocalCopy_CancelledDirectoryOnlyTree_DoesNotCreateDestination()
    {
        var src = Directory.CreateDirectory(Path.Combine(_root, "empty-tree", "nested")).Parent!.FullName;
        var dst = Path.Combine(_root, "dst");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalTreeCopy.CopyAsync([src], dst, null, cts.Token));
        Assert.False(Directory.Exists(dst));
        Assert.ThrowsAny<OperationCanceledException>(() => LocalTreeInventory.Measure([src], cts.Token));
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

    [SkippableFact]
    public async Task TarStream_SkipsSymlinkedEntries_NeverFollowingThem_AndReportsThem()
    {
        var src = MakeTree();
        var loop = Path.Combine(src, "loop");
        try { Directory.CreateSymbolicLink(loop, src); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Directory symbolic link creation is unavailable"); }
        using var buffer = new MemoryStream();

        try
        {
            var result = await TarTreeStreamer.WriteAsync([src], buffer, null, CancellationToken.None);

            Assert.Equal(3, result.FilesTransferred);
            Assert.Contains(loop, result.SkippedLinks);

            buffer.Position = 0;
            var names = new List<string>();
            await using (var gunzip = new GZipStream(buffer, CompressionMode.Decompress))
            await using (var reader = new TarReader(gunzip))
            {
                while (await reader.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
            }
            Assert.DoesNotContain(names, n => n.Contains("loop"));
        }
        finally { Directory.Delete(loop); }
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
        // cp writes its target in place, so it copies into staging and is committed at the end.
        Assert.Contains("cp -a \"$SRC\" \"$STG/\"", script);
        Assert.DoesNotContain("cp -a \"$SRC\" \"$DST/\"", script);
        Assert.Contains("if [ \"$M\" = cp ]; then " + StagedPlacementScript.Commit, script);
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
    public void SshCommand_UnpacksIntoStaging_NeverIntoTheDestination()
    {
        var script = SshTreeUploadCommand.BuildScript("/srv/app");

        Assert.StartsWith("set -e; DST='/srv/app'; mkdir -p \"$DST\"; ", script);
        Assert.Contains("tar xzf - -C \"$STG\"; ", script);
        Assert.DoesNotContain("-C \"$DST\"", script);
        Assert.EndsWith(StagedPlacementScript.Commit, script);
        Assert.StartsWith("DST=\"$HOME\"/'in'; ", SshTreeUploadCommand.BuildScript("~/in")["set -e; ".Length..]);
        Assert.Contains("DST='/a'\\''b'; ", SshTreeUploadCommand.BuildScript("/a'b"));
    }

    [Fact]
    public void SshCommand_IsHandedToShWhole()
        => Assert.Equal("sh -c " + PosixShell.Quote(SshTreeUploadCommand.BuildScript("/a'b")), SshTreeUploadCommand.Build("/a'b"));

    /// <summary>
    /// The staged script, run for real: a stream cut short must leave the file it would have
    /// replaced exactly as it was, and a complete one must replace it and merge into the tree.
    /// </summary>
    [SkippableFact]
    public async Task SshScript_ACutStreamLeavesTheExistingFileWhole_ACompleteOnePlacesEverything()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "needs a POSIX sh and tar");

        var source = Path.Combine(_root, "src");
        var dest = Path.Combine(_root, "dest dir");
        Directory.CreateDirectory(Path.Combine(source, "proj", "sub"));
        Directory.CreateDirectory(Path.Combine(source, "proj", "empty"));
        await File.WriteAllTextAsync(Path.Combine(source, "proj", "a.txt"), new string('n', 200_000));
        await File.WriteAllTextAsync(Path.Combine(source, "proj", "sub", "it's b.txt"), "b");
        Directory.CreateDirectory(Path.Combine(dest, "proj"));
        await File.WriteAllTextAsync(Path.Combine(dest, "proj", "a.txt"), "OLD");
        await File.WriteAllTextAsync(Path.Combine(dest, "proj", "keep.txt"), "keep");

        using var archive = new MemoryStream();
        await TarTreeStreamer.WriteAsync([Path.Combine(source, "proj")], archive, null, default);
        var bytes = archive.ToArray();

        var cut = await RunShAsync(SshTreeUploadCommand.BuildScript(dest), bytes.AsMemory(0, bytes.Length / 2));
        Assert.NotEqual(0, cut);
        Assert.Equal("OLD", await File.ReadAllTextAsync(Path.Combine(dest, "proj", "a.txt")));
        Assert.Equal(["proj"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));

        var whole = await RunShAsync(SshTreeUploadCommand.BuildScript(dest), bytes);
        Assert.Equal(0, whole);
        Assert.Equal(200_000, new FileInfo(Path.Combine(dest, "proj", "a.txt")).Length);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(dest, "proj", "keep.txt")));
        Assert.Equal("b", await File.ReadAllTextAsync(Path.Combine(dest, "proj", "sub", "it's b.txt")));
        Assert.True(Directory.Exists(Path.Combine(dest, "proj", "empty")));
        Assert.Equal(["proj"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));
    }

    [Fact]
    public void Commit_ReplacesALinkOfTheSameName_NeverMovesIntoItsTarget()
    {
        var unlink = StagedPlacementScript.Commit.IndexOf("if [ -L \"$0/$f\" ]; then rm -f \"$0/$f\"", StringComparison.Ordinal);
        var move = StagedPlacementScript.Commit.IndexOf("mv -f \"$f\" \"$0/$f\"", StringComparison.Ordinal);

        Assert.True(unlink > 0 && move > unlink, StagedPlacementScript.Commit);
    }

    /// <summary>
    /// A file uploaded over a symlink to a directory, run for real: the link is replaced by the
    /// file, and the directory it pointed at is untouched. Plain <c>mv -f</c> followed the link and
    /// dropped the file inside that directory, outside the destination.
    /// </summary>
    [SkippableFact]
    public async Task SshScript_AFileUploadedOverALinkToADirectory_ReplacesTheLink_AndLeavesItsTargetAlone()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "needs a POSIX sh, tar and symlinks");

        var source = Path.Combine(_root, "src");
        var dest = Path.Combine(_root, "dest");
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(source, "proj"));
        Directory.CreateDirectory(Path.Combine(dest, "proj"));
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(source, "proj", "notes"), "uploaded");
        File.CreateSymbolicLink(Path.Combine(dest, "proj", "notes"), elsewhere);

        using var archive = new MemoryStream();
        await TarTreeStreamer.WriteAsync([Path.Combine(source, "proj")], archive, null, default);

        Assert.Equal(0, await RunShAsync(SshTreeUploadCommand.BuildScript(dest), archive.ToArray()));
        var placed = new FileInfo(Path.Combine(dest, "proj", "notes"));
        Assert.Null(placed.LinkTarget);
        Assert.Equal("uploaded", await File.ReadAllTextAsync(placed.FullName));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    private static async Task<int> RunShAsync(string script, ReadOnlyMemory<byte> stdin)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("sh")
        {
            RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(stdin);
        }
        catch (IOException) { /* the script gave up on a cut stream before reading all of it */ }
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await stderr.WaitAsync(TimeSpan.FromSeconds(60));
        return process.ExitCode;
    }

    /// <summary>Progress&lt;T&gt; posts to a sync context; tests want the report now.</summary>
    private sealed class SyncProgress(Action<TreeUploadProgress> report) : IProgress<TreeUploadProgress>
    {
        public void Report(TreeUploadProgress value) => report(value);
    }
}
