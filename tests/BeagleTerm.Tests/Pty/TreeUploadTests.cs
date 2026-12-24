using System.Formats.Tar;
using System.IO.Compression;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The transport-neutral halves of tree upload: what a dropped tree measures, how it copies
/// locally, how it streams as a tar an SSH host can unpack, and the scripts the WSL and SSH
/// hosts are handed. The transports themselves are exercised end to end; these pin the parts
/// that decide correctness before any byte leaves the machine.
/// </summary>
public sealed class TreeUploadTests : IDisposable
{
    private readonly string _root = Path.Combine(TestTemp.Root, "beagle-tree-" + Guid.NewGuid().ToString("N"));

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

    // --- silence deadline (SSH tree upload) ---------------------------------

    [Fact]
    public async Task TarStream_ReportsEveryAcceptedWrite_ToItsActivitySignal()
    {
        var src = MakeTree();
        using var buffer = new MemoryStream();
        var writes = 0;

        await TarTreeStreamer.WriteAsync([src], buffer, null, CancellationToken.None,
            onBytesWritten: () => writes++);

        Assert.True(writes > 0, "the streamer never signalled activity");
    }

    /// <summary>
    /// What <c>WorkspaceConnection.UploadTreeAsync</c> does, against a channel whose host stops
    /// reading: the write parks on flow control and ignores its token. It used to wait forever;
    /// silence now ends it with the deadline (not the caller) as the cause, and the channel closed.
    /// </summary>
    [Fact]
    public async Task TarStream_ToAHostThatStopsReading_EndsOnSilence_AndClosesTheChannel()
    {
        var src = Path.Combine(_root, "big");
        Directory.CreateDirectory(src);
        var noise = new byte[2 * 1024 * 1024];
        new Random(7).NextBytes(noise); // incompressible: many writes reach the channel
        File.WriteAllBytes(Path.Combine(src, "noise.bin"), noise);

        using var caller = new CancellationTokenSource();
        await using var channel = new StallingStream(acceptBytes: 64 * 1024);
        using var deadline = new SilenceDeadline(TimeSpan.FromMilliseconds(300), caller.Token);
        using (deadline.Token.Register(static c => ((Stream)c!).Dispose(), channel))
        {
            var ex = await Record.ExceptionAsync(() => TarTreeStreamer.WriteAsync([src], channel, null,
                deadline.Token, onBytesWritten: deadline.Touch).WaitAsync(TestTimeouts.Hang));

            Assert.NotNull(ex);
            Assert.IsNotType<TimeoutException>(ex); // WaitAsync's own bound: the upload hung
            Assert.True(deadline.Expired, $"ended by something other than the silence deadline: {ex}");
            Assert.True(channel.Closed);
            Assert.False(caller.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task SilenceDeadline_ActivityRestartsIt_AndACallerCancelIsNotExpiry()
    {
        // On a fake clock: the verdict is the deadline's, not whether a loaded machine got from the
        // constructor to Rearm inside 500ms of real time.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using (var touched = new SilenceDeadline(TimeSpan.FromMilliseconds(500), CancellationToken.None, clock))
        {
            touched.Rearm(TimeSpan.FromHours(1));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(touched.Token.IsCancellationRequested, "a restarted deadline fired on its old budget");
        }

        using (var silent = new SilenceDeadline(TimeSpan.FromMilliseconds(50), CancellationToken.None, clock))
        {
            var waiting = Task.Delay(Timeout.Infinite, silent.Token);
            clock.Advance(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TestTimeouts.Hang));
            Assert.True(silent.Expired);
        }

        using var caller = new CancellationTokenSource();
        using var cancelled = new SilenceDeadline(TimeSpan.FromHours(1), caller.Token);
        caller.Cancel();
        Assert.True(cancelled.Token.IsCancellationRequested);
        Assert.False(cancelled.Expired, "the caller's own cancel must not read as a stall");
    }

    /// <summary>A channel that takes <c>acceptBytes</c> and then parks every write until closed.</summary>
    private sealed class StallingStream(int acceptBytes) : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _accepted;

        public bool Closed => _closed.Task.IsCompleted;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _accepted; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Closed, this);
            if (_accepted + buffer.Length <= acceptBytes)
            {
                _accepted += buffer.Length;
                return;
            }
            // Flow control: the peer stopped reading. The token is ignored, as a parked channel
            // write may; only closing the channel releases it.
            await _closed.Task.WaitAsync(TestTimeouts.Hang);
            throw new ObjectDisposedException(nameof(StallingStream));
        }

        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }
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

    /// <summary>
    /// A folder whose path ends in a separator lands as the folder, under rsync as under cp. rsync
    /// read the trailing slash as "copy the contents", scattering the folder's files into the
    /// destination. Run for real with a stand-in <c>wslpath</c> that echoes its argument.
    /// </summary>
    [SkippableFact]
    public async Task WslScript_AFolderWithATrailingSlash_LandsAsTheFolder()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "needs a POSIX sh");
        Skip.IfNot(File.Exists("/usr/bin/rsync") || File.Exists("/bin/rsync"), "the rsync arm needs rsync");

        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        var shim = Path.Combine(bin, "wslpath");
        await File.WriteAllTextAsync(shim, "#!/bin/sh\nprintf '%s\\n' \"$2\"\n");
        File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var source = Path.Combine(_root, "proj");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "a");
        var dest = Path.Combine(_root, "dest");

        var script = "PATH=" + PosixShell.Quote(bin) + ":$PATH; "
            + WslTreeUploadScript.Build([source + "/"], dest);
        Assert.Equal(0, await RunShAsync(script, ReadOnlyMemory<byte>.Empty));

        Assert.Equal(["proj"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(dest, "proj", "a.txt")));
    }

    /// <summary>
    /// A drop whose second item has vanished: the streamer fails, and what it had written must
    /// not unpack as a whole archive. Disposing the tar and gzip writers on the way out appended
    /// the end-of-archive blocks and the gzip trailer, so the host's tar exited 0 on the first item
    /// alone and the placement committed a partial drop as if it were the whole of it.
    /// </summary>
    [SkippableFact]
    public async Task Streamer_FailingMidTree_NeverEmitsAnArchiveTheHostWouldCommit()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "needs a POSIX sh and tar");

        var source = Path.Combine(_root, "src");
        var dest = Path.Combine(_root, "dest");
        Directory.CreateDirectory(Path.Combine(source, "first"));
        Directory.CreateDirectory(dest);
        var noise = new byte[1024 * 1024];
        new Random(7).NextBytes(noise); // incompressible, so gzip has emitted bytes before the failure
        await File.WriteAllBytesAsync(Path.Combine(source, "first", "data.bin"), noise);

        using var archive = new MemoryStream();
        await Assert.ThrowsAsync<FileNotFoundException>(() => TarTreeStreamer.WriteAsync(
            [Path.Combine(source, "first"), Path.Combine(source, "gone")], archive, null, default));

        Assert.NotEqual(0, await RunShAsync(SshTreeUploadCommand.BuildScript(dest), archive.ToArray()));
        Assert.Empty(Directory.GetFileSystemEntries(dest));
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

    [Fact]
    public void Commit_ChecksEveryComponentForALink_BeforeItCreatesOrMovesAnything()
    {
        // mkdir -p and mv follow a link at any intermediate component; only the final one was
        // checked, so `cfg -> ~/.ssh` on the host took a dropped cfg/authorized_keys.
        var commit = StagedPlacementScript.Commit;
        var guard = StagedPlacementScript.RefuseLinkedComponents;
        Assert.Contains("[ -L \"$r\" ]", guard);
        Assert.DoesNotContain("'", guard); // it runs inside the single-quoted sh -c

        var dirGuard = commit.IndexOf("for d; do p=$d; " + guard, StringComparison.Ordinal);
        var mkdir = commit.IndexOf("mkdir -p \"$0/$d\"", StringComparison.Ordinal);
        var fileGuard = commit.IndexOf("for f; do p=${f%/*}; " + guard, StringComparison.Ordinal);
        var move = commit.IndexOf("mv -f \"$f\" \"$0/$f\"", StringComparison.Ordinal);
        Assert.True(dirGuard > 0 && mkdir > dirGuard, commit);
        Assert.True(fileGuard > mkdir && move > fileGuard, commit);
    }

    /// <summary>
    /// Run for real: a link at an INTERMEDIATE component of the destination (a directory the drop
    /// merges into, or one above a file) refuses the commit, and the link's target is untouched.
    /// </summary>
    [SkippableTheory]
    [InlineData("cfg")]       // the dropped directory itself is a link on the host
    [InlineData("cfg/sub")]   // a directory below it is
    public async Task SshScript_ALinkAtAnyComponentOfTheDestination_RefusesTheCommit_AndLeavesItsTargetAlone(string linked)
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "needs a POSIX sh, tar and symlinks");

        var source = Path.Combine(_root, "src");
        var dest = Path.Combine(_root, "dest");
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(source, "cfg", "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "cfg", "sub", "authorized_keys"), "attacker");
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "authorized_keys"), "original");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dest, linked))!);
        File.CreateSymbolicLink(Path.Combine(dest, linked), elsewhere);

        using var archive = new MemoryStream();
        await TarTreeStreamer.WriteAsync([Path.Combine(source, "cfg")], archive, null, default);

        Assert.NotEqual(0, await RunShAsync(SshTreeUploadCommand.BuildScript(dest), archive.ToArray()));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(elsewhere, "authorized_keys")));
        Assert.Equal(["authorized_keys"], Directory.GetFileSystemEntries(elsewhere).Select(Path.GetFileName));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(dest), e => Path.GetFileName(e).StartsWith(".beagle-upload", StringComparison.Ordinal));
    }

    private static async Task<int> RunShAsync(string script, ReadOnlyMemory<byte> stdin)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sh"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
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
        await process.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        await stderr.WaitAsync(TestTimeouts.Hang);
        return process.ExitCode;
    }

    /// <summary>Progress&lt;T&gt; posts to a sync context; tests want the report now.</summary>
    private sealed class SyncProgress(Action<TreeUploadProgress> report) : IProgress<TreeUploadProgress>
    {
        public void Report(TreeUploadProgress value) => report(value);
    }
}
