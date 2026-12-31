using BeagleTerm.PowerShell;
using BeagleTerm.Utilities;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

// Namespace follows this directory's convention (RequiredParamValidationTests, which already
// covers file.write parameter validation, lives here too). Note the directory name is not the
// namespace: nothing under tests/SessionServer/ is in `BeagleTerm.Tests.SessionServer`, so the
// fast gate's `FullyQualifiedName!~.SessionServer.` clause does not exclude these.
namespace BeagleTerm.Tests.RpcValidation;

/// <summary>
/// Covers the two bounds <c>file.*</c> is required to hold — a resolved relative path stays inside
/// the session cwd, and no call materializes an unbounded amount of a host file — plus
/// <c>file.stat</c>, which exists so callers stop inferring existence and size from a full read.
/// </summary>
public sealed class FileRpcHandlerTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("file-rpc");
    private string _root => _temp.File("root");

    public FileRpcHandlerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _temp.Dispose();
    }

    // --- path resolution ----------------------------------------------------

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData(@"a\..\..\escape.txt")]
    public void ResolveRemotePath_RejectsTraversalSegments(string path)
    {
        Assert.Throws<ArgumentException>(() => FileRpcHandler.ResolveRemotePath(path, _root));
    }

    [Fact]
    public void ResolveRemotePath_RelativePath_StaysUnderCwd()
    {
        var resolved = FileRpcHandler.ResolveRemotePath(Path.Combine("nested", "file.txt"), _root);

        Assert.StartsWith(_root + Path.DirectorySeparatorChar, resolved, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveRemotePath_NormalizesRatherThanReturningInputVerbatim()
    {
        // `./a/./b` and `a/b` name the same file; the resolver must answer with the normalized
        // form so downstream containment checks compare like with like.
        var viaDots = FileRpcHandler.ResolveRemotePath("./a/./b.txt", _root);
        var direct = FileRpcHandler.ResolveRemotePath("a/b.txt", _root);

        Assert.Equal(direct, viaDots);
    }

    [Fact]
    public void ResolveRemotePath_AbsolutePath_IsAllowedAndNormalized()
    {
        // file.* is deliberately an arbitrary-filesystem capability: the file tree and viewer
        // browse the whole host. Absolute paths are accepted, but still normalized.
        var target = Path.Combine(_root, "abs.txt");

        Assert.Equal(Path.GetFullPath(target), FileRpcHandler.ResolveRemotePath(target, null));
    }

    // --- file.stat ----------------------------------------------------------

    [Fact]
    public async Task FileStat_MissingFile_ReportsNotExisting()
    {
        var result = await ResultAsync("file.stat",
            new { path = Path.Combine(_root, "nope.txt") });

        Assert.False(result.GetProperty("exists").GetBoolean());
        Assert.Equal(0, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileStat_ExistingFile_ReportsByteLength()
    {
        // Multi-byte content: size must be bytes on disk, not UTF-16 character count.
        var path = Path.Combine(_root, "utf8.txt");
        await File.WriteAllTextAsync(path, "héllo", new UTF8Encoding(false));
        var expected = new FileInfo(path).Length;

        var result = await ResultAsync("file.stat", new { path });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.Equal(expected, result.GetProperty("size").GetInt64());
        Assert.Equal(6, expected); // 5 chars, 6 bytes — the distinction under test
    }

    [Fact]
    public async Task FileStat_Directory_IsFlagged()
    {
        var result = await ResultAsync("file.stat", new { path = _root });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.True(result.GetProperty("isDirectory").GetBoolean());
    }

    // --- file.complete --------------------------------------------------------

    private void Put(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    private async Task<string[]> CompleteAsync(string query, string? cwd = null) =>
        [.. (await ResultAsync("file.complete", new { cwd = cwd ?? _root, query })).GetProperty("files").EnumerateArray().Select(f => f.GetString()!)];

    [Fact]
    public async Task FileComplete_InARepository_NamesTrackedAndNewFiles_AndNotIgnoredOrDeletedOnes()
    {
        Assert.Equal(0, InstalledGit.Run(_root, ["init", "-q"]).Code);
        Put("src/app.ts", "src/app old.ts", "src/gone-app.ts", "build/app.js", ".gitignore");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "build/\n");
        Assert.Equal(0, InstalledGit.Run(_root, ["add", "-A"]).Code);
        File.Delete(Path.Combine(_root, "src/gone-app.ts"));
        Put("src/new-app.ts", "build/new-app.js");

        Assert.Equal(["src/app.ts", "src/app old.ts", "src/new-app.ts"], await CompleteAsync("app"));
        // From a folder of the project: what is in it, named from it.
        Assert.Equal(["app.ts", "app old.ts", "new-app.ts"], await CompleteAsync("app", Path.Combine(_root, "src")));
    }

    [Fact]
    public async Task FileComplete_InARepositoryGitCannotRead_SaysSo_InsteadOfNamingWhatItIgnores()
    {
        Assert.Equal(0, InstalledGit.Run(_root, ["init", "-q"]).Code);
        Put("build/secret-app.js");
        File.WriteAllText(Path.Combine(_root, ".git", "config"), "[core\n");

        var response = await DispatchAsync("file.complete", new { cwd = _root, query = "app" });

        Assert.Equal(FileRpcHandler.GitListMessage, response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task FileComplete_OutsideGit_WalksTheFolder_WithoutHiddenFoldersPackagesAndLinks()
    {
        Put("notes/app.md", ".cache/app.md", "node_modules/app/app.js");
        Directory.CreateDirectory(_temp.File("elsewhere"));
        File.WriteAllText(Path.Combine(_temp.File("elsewhere"), "app.txt"), "x");
        TryLink(Path.Combine(_root, "link"), _temp.File("elsewhere"), directory: true);

        Assert.Equal(["notes/app.md"], await CompleteAsync("app"));
    }

    [Fact]
    public async Task FileComplete_ReadsAFolderOnce_ForAllWhoAskMeanwhile_AndAgainAfterAFailure()
    {
        var gate = new TaskCompletionSource<FileRpcHandler.FileListing?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var handler = new FileRpcHandler();
        Task<FileRpcHandler.FileListing?> Ask() => handler.ListingOf(_root, () => { Interlocked.Increment(ref reads); return gate.Task; });

        var asked = new[] { Ask(), Ask(), Ask() };
        gate.SetResult(null);
        await Task.WhenAll(asked).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, reads);

        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult(new FileRpcHandler.FileListing(["a"], false));
        Assert.Equal(["a"], (await Ask().WaitAsync(TimeSpan.FromSeconds(30)))!.Files);
        await Ask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void FileComplete_StopsAWalkAtItsBound_NearestFirst_AndSaysSo()
    {
        Put("a/b/deep.txt", "one.txt", "two.txt");

        var cut = FileRpcHandler.Walk(_root, CancellationToken.None, maxEntries: 3);

        Assert.True(cut.Truncated);
        Assert.Equal(["one.txt", "two.txt"], cut.Files.Order(StringComparer.Ordinal));
        Assert.False(FileRpcHandler.Walk(_root, CancellationToken.None).Truncated);
    }

    [Theory]
    [InlineData("app", new[] { "lib/app.ts", "app/x.ts", "lib/my-app.ts", "lib/app/y/z.ts", "a/p/p.ts" })]
    [InlineData("LIB/APP", new[] { "lib/app.ts", "lib/app/y/z.ts", "lib/my-app.ts" })]
    [InlineData(@".\lib\app.", new[] { "lib/app.ts", "lib/my-app.ts", "lib/app/y/z.ts" })]
    [InlineData("zzz", new string[0])]
    public void FileComplete_PutsTheLikeliestFirst(string query, string[] want)
    {
        string[] files = ["lib/app/y/z.ts", "a/p/p.ts", "lib/my-app.ts", "app/x.ts", "lib/app.ts", "readme.md"];
        Assert.Equal(want, FileRpcHandler.Rank(files, query));
    }

    [Theory]
    [InlineData("relative/folder", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public async Task FileComplete_RefusesAFolderThatIsNotAbsolute(string? cwd, string query)
    {
        var response = await DispatchAsync("file.complete", new { cwd, query });
        Assert.True(response.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task FileComplete_OfAFolderThatIsGone_SaysThatAndNotWhere()
    {
        var response = await DispatchAsync("file.complete", new { cwd = Path.Combine(_root, "gone"), query = "" });
        Assert.Equal(FileRpcHandler.NoSuchFolderMessage, response.GetProperty("error").GetProperty("message").GetString());
    }

    // --- file.read bounds ---------------------------------------------------

    [Fact]
    public async Task FileRead_MissingFile_ReportsIsNew()
    {
        var result = await ResultAsync("file.read",
            new { path = Path.Combine(_root, "brand-new.txt") });

        Assert.True(result.GetProperty("isNew").GetBoolean());
        Assert.Equal("", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task FileRead_ExistingFile_ReturnsFullContentUntruncated()
    {
        var path = Path.Combine(_root, "small.txt");
        await File.WriteAllTextAsync(path, "hello world");

        var result = await ResultAsync("file.read", new { path });

        Assert.Equal("hello world", result.GetProperty("content").GetString());
        Assert.False(result.GetProperty("isNew").GetBoolean());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(11, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileRead_MaxBytes_TruncatesOnHostAndReportsRealSize()
    {
        var path = Path.Combine(_root, "long.txt");
        await File.WriteAllTextAsync(path, new string('x', 10_000));

        var result = await ResultAsync("file.read", new { path, maxBytes = 100 });

        Assert.Equal(100, result.GetProperty("content").GetString()!.Length);
        Assert.True(result.GetProperty("truncated").GetBoolean());
        // The caller learns how big the file actually is, not how much it was handed.
        Assert.Equal(10_000, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileRead_ATruncatedPreviewOfABinaryFile_SaysSo_AndOfTextDoesNot()
    {
        // A viewer that asked for a prefix still learns the file is not text: the daemon judges it, not the viewer.
        var binary = Path.Combine(_root, "blob.bin");
        await File.WriteAllBytesAsync(binary, [.. Enumerable.Range(0, 4096).Select(i => (byte)(i % 7))]);
        var text = Path.Combine(_root, "long2.txt");
        await File.WriteAllTextAsync(text, new string('x', 4096));

        var b = await ResultAsync("file.read", new { path = binary, maxBytes = 100 });
        var t = await ResultAsync("file.read", new { path = text, maxBytes = 100 });

        Assert.True(b.GetProperty("truncated").GetBoolean());
        Assert.Equal(FileTextCodec.BinaryReason, b.GetProperty("unsupportedReason").GetString());
        Assert.True(t.GetProperty("truncated").GetBoolean());
        Assert.False(t.TryGetProperty("unsupportedReason", out var reason) && reason.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task FileRead_MaxBytes_NeverWidensTheHandlerCap()
    {
        var path = Path.Combine(_root, "small2.txt");
        await File.WriteAllTextAsync(path, "abc");

        // A caller asking for more than the hard cap must not raise the ceiling.
        var result = await ResultAsync("file.read",
            new { path, maxBytes = FileRpcHandler.MaxFileBytes * 100 });

        Assert.Equal("abc", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task FileWrite_OverCap_IsRejectedBeforeTouchingDisk()
    {
        var path = Path.Combine(_root, "huge.txt");
        var oversized = new string('y', (int)FileRpcHandler.MaxFileBytes + 1);

        var response = await DispatchAsync("file.write", new { path, content = oversized });

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task FileWriteAndServe_BinaryRoundTrip(int length)
    {
        var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        var path = Path.Combine(_root, "nested", "bytes.bin");
        var written = await ResultAsync("file.write", new { path, content = Convert.ToBase64String(bytes), encoding = "base64" });
        Assert.True(written.GetProperty("success").GetBoolean());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        var served = await ResultAsync("file.serve", new { path });
        Assert.Equal(bytes, Convert.FromBase64String(served.GetProperty("content").GetString()!));
        Assert.Equal(length, served.GetProperty("size").GetInt64());
    }

    [Theory]
    [InlineData("base64", "not base64!")]
    [InlineData("unknown", "abc")]
    public async Task FileWrite_InvalidEncoding_DoesNotMutate(string encoding, string content)
    {
        var path = Path.Combine(_root, "invalid", "bytes.bin");
        var response = await DispatchAsync("file.write", new { path, content, encoding });
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public async Task FileServe_MetadataOverCap_IsRejected()
    {
        var path = Path.Combine(_root, "oversized.bin");
        using (var file = File.Create(path)) file.SetLength(FileRpcHandler.MaxFileBytes + 1);
        var response = await DispatchAsync("file.serve", new { path });
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task FileServe_Range_ReturnsTheSlice_AndTheWholeLength()
    {
        var path = Path.Combine(_root, "slice.bin");
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
        await File.WriteAllBytesAsync(path, bytes);

        var r = await ResultAsync("file.serve", new { path, offset = 100L, length = 50L });

        Assert.Equal(bytes[100..150], Convert.FromBase64String(r.GetProperty("content").GetString()!));
        Assert.Equal(50, r.GetProperty("size").GetInt64());
        Assert.Equal(100, r.GetProperty("offset").GetInt64());
        Assert.Equal(1000, r.GetProperty("totalSize").GetInt64());
    }

    [Fact]
    public async Task FileServe_Range_PastTheEndIsShortened_NotAnError()
    {
        var path = Path.Combine(_root, "tail.bin");
        await File.WriteAllBytesAsync(path, new byte[100]);

        var r = await ResultAsync("file.serve", new { path, offset = 90L, length = 1000L });

        Assert.Equal(10, r.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileServe_Range_StartingAtOrPastTheEnd_IsNotSatisfiable()
    {
        var path = Path.Combine(_root, "end.bin");
        await File.WriteAllBytesAsync(path, new byte[100]);

        var response = await DispatchAsync("file.serve", new { path, offset = 100L, length = 10L });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(FileRpcHandler.RangeNotSatisfiableMessage, response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task FileServe_Range_IsNotBoundByTheWholeFileCap_ButEachSliceIs()
    {
        var path = Path.Combine(_root, "huge.bin");
        using (var file = File.Create(path)) file.SetLength(FileRpcHandler.MaxFileBytes * 2);

        var r = await ResultAsync("file.serve",
            new { path, offset = FileRpcHandler.MaxFileBytes + 5, length = FileRpcHandler.MaxFileBytes });

        Assert.Equal(FileRpcHandler.MaxRangeBytes, r.GetProperty("size").GetInt64());
        Assert.Equal(FileRpcHandler.MaxFileBytes * 2, r.GetProperty("totalSize").GetInt64());
    }

    /// <summary>A sparse 5 GB file: offsets past 4 GB reach the right bytes, and only the slice is read.</summary>
    [Fact]
    public async Task FileServe_Range_ReachesPastFourGigabytes()
    {
        const long length = 5L << 30;
        var path = Path.Combine(_root, "sparse.bin");
        await using (var file = SparseFile.Create(path, length))
        {
            file.Seek(-3, SeekOrigin.End);
            await file.WriteAsync("end"u8.ToArray());
        }

        var r = await ResultAsync("file.serve", new { path, offset = length - 3, length = 1024L });

        Assert.Equal("end"u8.ToArray(), Convert.FromBase64String(r.GetProperty("content").GetString()!));
        Assert.Equal(length, r.GetProperty("totalSize").GetInt64());
    }

    /// <summary>An older window still sends <c>capped</c>; it no longer refuses a large file.</summary>
    [Fact]
    public async Task FileServe_Range_IgnoresTheOldCappedFlag()
    {
        var path = Path.Combine(_root, "huge.bin");
        await using (SparseFile.Create(path, FileRpcHandler.MaxFileBytes + 1)) { }

        var r = await ResultAsync("file.serve", new { path, offset = 0L, length = 10L, capped = true });

        Assert.Equal(FileRpcHandler.MaxFileBytes + 1, r.GetProperty("totalSize").GetInt64());
    }

    [Fact]
    public async Task FileServe_Range_VersionSaysWhichFileTheSliceIsOf()
    {
        var path = Path.Combine(_root, "v.bin");
        await File.WriteAllBytesAsync(path, new byte[100]);
        async Task<string> Version(long offset)
            => (await ResultAsync("file.serve", new { path, offset, length = 10L })).GetProperty("version").GetString()!;

        var first = await Version(0);
        Assert.Equal(first, await Version(50));

        await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)1, 100).ToArray());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(first, await Version(50));
    }

    [Fact]
    public async Task FileServe_Range_RefusalsCarryACode()
    {
        var path = Path.Combine(_root, "c.bin");
        await File.WriteAllBytesAsync(path, new byte[200]);
        static string? Code(JsonElement r) => r.GetProperty("error").GetProperty("data").GetProperty("code").GetString();

        Assert.Equal("range", Code(await DispatchAsync("file.serve", new { path, offset = 200L, length = 1L })));

        var budget = new ByteBudget(100);
        using var hog = await budget.AcquireAsync(100, TimeSpan.Zero, CancellationToken.None);
        var handler = new FileRpcHandler(budget, TimeSpan.FromMilliseconds(20));
        Assert.Equal("busy", Code(await DispatchAsync("file.serve", new { path, offset = 0L, length = 50L }, handler)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    public async Task BoundedBytes_OnlyRejectsContentBeyondLimit(int length)
    {
        var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream(bytes);
        var result = await FileRpcHandler.ReadBytesBoundedAsync(stream, 100, CancellationToken.None);
        if (length > 100) Assert.Null(result);
        else Assert.Equal(bytes, result);
    }

    [Fact]
    public async Task BoundedBytes_ZeroLengthInfiniteStream_StopsAfterLimitPlusOne()
    {
        using var stream = new ZeroDeviceStream();
        Assert.Equal(0, stream.Length);
        Assert.Null(await FileRpcHandler.ReadBytesBoundedAsync(stream, 100, CancellationToken.None));
        Assert.Equal(101, stream.BytesRead);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileServe_DevZero_IsRefusedAsNotARegularFile(bool slice)
    {
        // Was refused by the read cap after reading 50 MB of zeros; a device is now refused before
        // it is opened or charged (the FIFO case below is why).
        Skip.IfNot(OperatingSystem.IsLinux(), "/dev/zero requires Linux");
        var budget = new ByteBudget(FileRpcHandler.DefaultInFlightBudgetBytes);
        var response = await DispatchAsync("file.serve", slice ? new { path = "/dev/zero", offset = 0L, length = 1024L } : (object)new { path = "/dev/zero" },
            new FileRpcHandler(budget, null));
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(FileRpcHandler.NotRegularFileMessage, response.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, budget.InUse);
    }

    /// <summary>
    /// A FIFO: <c>File.Exists</c> is true, <c>open(2)</c> blocks until a writer appears, and its zero
    /// length was charged the whole cap. One <c>mkfifo</c>'d path therefore parked the call forever
    /// with its lease held, and every later file.read/serve from every client answered busy until
    /// the daemon restarted. Each method must answer at once, charge nothing, and leave the pipe be.
    /// </summary>
    [SkippableTheory]
    [InlineData("file.serve")]
    [InlineData("file.read")]
    [InlineData("file.write")]
    public async Task Fifo_IsRefusedWithoutOpeningOrCharging(string method)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Filesystem FIFOs are a Unix construct (mkfifo)");
        var fifo = Path.Combine(_root, "pipe");
        using (var mkfifo = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("mkfifo"), [fifo]) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false })!)
            await mkfifo.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        Assert.True(File.Exists(fifo), "mkfifo did not create the FIFO");

        var budget = new ByteBudget(FileRpcHandler.DefaultInFlightBudgetBytes);
        var handler = new FileRpcHandler(budget, TimeSpan.FromMilliseconds(200));
        object parameters = method == "file.write" ? new { path = fifo, content = "x" } : new { path = fifo };

        // Bounded: the bug is a call that never returns.
        var response = await DispatchAsync(method, parameters, handler).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(FileRpcHandler.NotRegularFileMessage, response.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, budget.InUse);
        Assert.Equal(HostFileKind.Other, HostFileClassifier.Classify(fifo)); // still a pipe: not replaced
    }

    /// <summary>
    /// The budget lease is released whatever ends the call — here an open that fails after the
    /// charge (a file another holder has locked exclusively). A lease that leaked on a failure path
    /// would starve every later file.read/serve the same way the FIFO did.
    /// </summary>
    [SkippableTheory]
    [InlineData("file.serve")]
    [InlineData("file.read")]
    public async Task FailedOpen_AfterTheCharge_ReleasesTheLease(string method)
    {
        var path = Path.Combine(_root, "locked.bin");
        await File.WriteAllBytesAsync(path, new byte[64]);
        var budget = new ByteBudget(1024);
        var handler = new FileRpcHandler(budget, TimeSpan.FromMilliseconds(200));

        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var failed = await DispatchAsync(method, new { path }, handler).WaitAsync(TestTimeouts.Hang);
            // Windows always refuses the open; Unix does when .NET's advisory flock is enabled.
            Skip.IfNot(failed.TryGetProperty("error", out _),
                "this platform did not refuse opening an exclusively held file");
            Assert.Equal(RpcErrorScrub.PublicInternalError,
                failed.GetProperty("error").GetProperty("message").GetString());
            Assert.Equal(0, budget.InUse);
        }

        // And the next call is served, not answered busy.
        var ok = await DispatchAsync(method, new { path }, handler).WaitAsync(TestTimeouts.Hang);
        Assert.False(ok.TryGetProperty("error", out _), ok.GetRawText());
        Assert.Equal(0, budget.InUse);
    }

    [Fact]
    public async Task Write_OverADirectory_IsRefusedAsNotARegularFile()
    {
        // It used to try to rename a file over it and fail as an internal error.
        var dir = Path.Combine(_root, "a-directory");
        Directory.CreateDirectory(dir);
        var budget = new ByteBudget(1024);
        var handler = new FileRpcHandler(budget, null);

        var write = await DispatchAsync("file.write", new { path = dir, content = "x" }, handler);
        Assert.Equal(FileRpcHandler.NotRegularFileMessage, write.GetProperty("error").GetProperty("message").GetString());
        Assert.True(Directory.Exists(dir));
        Assert.Equal(0, budget.InUse);
    }

    [Fact]
    public async Task BoundedBytes_HonorsCancellation()
    {
        using var stream = new ZeroDeviceStream();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileRpcHandler.ReadBytesBoundedAsync(stream, 100, cts.Token));
        Assert.Equal(0, stream.BytesRead);
    }

    private sealed class ZeroDeviceStream : MemoryStream
    {
        public int BytesRead { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Span.Clear();
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    // --- aggregate in-flight budget ------------------------------------------

    [Fact]
    public async Task FileServe_AnswersBusy_WhenTheInFlightBudgetNeverFrees()
    {
        // file.* is unordered, so the 50 MB per-call cap bounds one call, not memory: many
        // concurrent serves each held the bytes plus their base64. Past the aggregate budget a
        // call waits, and past the wait it is answered — with an allowlisted message and its id.
        var path = Path.Combine(_root, "small.bin");
        await File.WriteAllBytesAsync(path, new byte[10]);
        var budget = new ByteBudget(100);
        var handler = new FileRpcHandler(budget, TimeSpan.FromMilliseconds(200));

        using (var hog = await budget.AcquireAsync(100, TimeSpan.FromSeconds(1), CancellationToken.None))
        {
            Assert.NotNull(hog);
            var response = await DispatchAsync("file.serve", new { path }, handler);
            Assert.Equal(1, response.GetProperty("id").GetInt32());
            var error = response.GetProperty("error");
            Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
            Assert.Equal(FileRpcHandler.BusyMessage, error.GetProperty("message").GetString());
        }

        var ok = await DispatchAsync("file.serve", new { path }, handler);
        Assert.Equal(10, ok.GetProperty("result").GetProperty("size").GetInt64());
        Assert.Equal(0, budget.InUse);
    }

    [Fact]
    public async Task FileServe_WaitsForBudget_RatherThanFailing()
    {
        var path = Path.Combine(_root, "wait.bin");
        await File.WriteAllBytesAsync(path, new byte[10]);
        var budget = new ByteBudget(100);
        var handler = new FileRpcHandler(budget, TimeSpan.FromSeconds(10));

        var hog = await budget.AcquireAsync(100, TimeSpan.FromSeconds(1), CancellationToken.None);
        var serve = DispatchAsync("file.serve", new { path }, handler);
        await Task.Delay(100);
        Assert.False(serve.IsCompleted, "a call over budget must wait for room, not allocate past it");

        hog!.Dispose();
        var response = await serve.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(10, response.GetProperty("result").GetProperty("size").GetInt64());
        Assert.Equal(0, budget.InUse);
    }

    [Fact]
    public async Task ByteBudget_ClampsAnOversizedCost_AndGrantsInArrivalOrder()
    {
        var budget = new ByteBudget(100);

        // Larger than the whole budget: admissible alone, so a maximal file is never refused.
        var big = await budget.AcquireAsync(1_000, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(big);
        Assert.Equal(100, budget.InUse);
        big!.Dispose();
        Assert.Equal(0, budget.InUse);

        // 95 held: a queued 80 cannot fit, and a 5 that WOULD fit must still wait its turn.
        var hog = await budget.AcquireAsync(95, TimeSpan.FromSeconds(1), CancellationToken.None);
        var large = budget.AcquireAsync(80, TimeSpan.FromSeconds(10), CancellationToken.None);
        var small = budget.AcquireAsync(5, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.False(large.IsCompleted);
        Assert.False(small.IsCompleted, "a small request must not overtake a queued large one");

        hog!.Dispose();
        using var l = await large.WaitAsync(TestTimeouts.Hang);
        using var s = await small.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(85, budget.InUse);
    }

    [Fact]
    public async Task ByteBudget_CancellationThrows_AndFreesItsPlaceInLine()
    {
        var budget = new ByteBudget(100);
        var hog = await budget.AcquireAsync(100, TimeSpan.FromSeconds(1), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(50, TimeSpan.FromSeconds(10), cts.Token);
        var next = budget.AcquireAsync(50, TimeSpan.FromSeconds(10), CancellationToken.None);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        hog!.Dispose();
        using var granted = await next.WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(granted);
        Assert.Equal(50, budget.InUse);
    }

    // --- unsized files (/proc, /sys, devices) ------------------------------

    /// <summary>
    /// A Linux pseudo-file reports Length 0 and still has content. The buffer used to be sized
    /// from the reported length (min 1), so every /proc file read as its first byte.
    /// </summary>
    [Fact]
    public async Task ReadBounded_ReadsAnUnsizedFileWhole()
    {
        var content = string.Concat(Enumerable.Repeat("MemTotal: 16384 kB\n", 500)); // > one 4K buffer
        using var stream = new UnsizedStream(Encoding.UTF8.GetBytes(content));

        var (read, truncated) = await FileRpcHandler.ReadBoundedAsync(
            stream, FileRpcHandler.MaxFileBytes, CancellationToken.None);

        Assert.Equal(content, read);
        Assert.False(truncated);
    }

    [Fact]
    public async Task ReadBounded_StopsAnEndlessUnsizedFileAtItsCap()
    {
        var bytes = new byte[FileRpcHandler.UnsizedReadBytes + 10];
        using var stream = new UnsizedStream(bytes);

        var (read, truncated) = await FileRpcHandler.ReadBoundedAsync(
            stream, FileRpcHandler.MaxFileBytes, CancellationToken.None);

        Assert.Equal(FileRpcHandler.UnsizedReadBytes, read.Length);
        Assert.True(truncated);
    }

    /// <summary>A readable stream whose Length is 0 regardless of content, like a /proc file.</summary>
    private sealed class UnsizedStream(byte[] content) : MemoryStream(content)
    {
        public override long Length => 0;
    }

    // --- helpers ------------------------------------------------------------

    // --- resolution against a named session's live cwd ----------------------
    //
    // `file.*` is the one resolution point for a path a user typed: the request names its session
    // (`sessionManagerId`) and the daemon resolves a relative path against THAT manager's live cwd,
    // whatever transport the session rides. `/view README.md` used to resolve against $HOME.

    private FileRpcHandler HandlerWithSessions(params (string Id, string Cwd)[] sessions)
    {
        var map = sessions.ToDictionary(s => s.Id, s => s.Cwd);
        return new FileRpcHandler(id => map.TryGetValue(id, out var cwd) ? cwd : null);
    }

    [Fact]
    public async Task Stat_RelativePath_ResolvesAgainstTheNamedSessionsCwd_AndRepliesWithTheAbsolutePath()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "README.md"), "# hi");

        var response = await DispatchAsync("file.stat",
            new { path = "README.md", sessionManagerId = "sm-1" }, HandlerWithSessions(("sm-1", docs)));

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.Equal(Path.Combine(docs, "README.md"), result.GetProperty("path").GetString());
    }

    [Fact]
    public async Task ReadAndServe_RelativePath_ResolveAgainstTheNamedSessionsCwd()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "README.md"), "beside the user");
        var handler = HandlerWithSessions(("sm-1", docs));

        var read = await DispatchAsync("file.read", new { path = "README.md", sessionManagerId = "sm-1" }, handler);
        var serve = await DispatchAsync("file.serve", new { path = "README.md", sessionManagerId = "sm-1" }, handler);

        Assert.Equal("beside the user", read.GetProperty("result").GetProperty("content").GetString());
        Assert.Equal("beside the user", Encoding.UTF8.GetString(
            Convert.FromBase64String(serve.GetProperty("result").GetProperty("content").GetString()!)));
    }

    [Fact]
    public async Task Write_RelativePath_LandsInTheNamedSessionsCwd()
    {
        var docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;

        var response = await DispatchAsync("file.write",
            new { path = "new.txt", sessionManagerId = "sm-1", content = "x" }, HandlerWithSessions(("sm-1", docs)));

        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        Assert.Equal("x", File.ReadAllText(Path.Combine(docs, "new.txt")));
    }

    [Fact]
    public async Task ExplicitCwd_WinsOverTheNamedSession()
    {
        var pinned = Directory.CreateDirectory(Path.Combine(_root, "pinned")).FullName;
        var live = Directory.CreateDirectory(Path.Combine(_root, "live")).FullName;
        File.WriteAllText(Path.Combine(pinned, "f.txt"), "pinned");
        File.WriteAllText(Path.Combine(live, "f.txt"), "live");

        var result = (await DispatchAsync("file.stat",
            new { path = "f.txt", cwd = pinned, sessionManagerId = "sm-1" },
            HandlerWithSessions(("sm-1", live)))).GetProperty("result");

        Assert.Equal(Path.Combine(pinned, "f.txt"), result.GetProperty("path").GetString());
    }

    [Fact]
    public async Task AbsolutePath_NeverConsultsTheSession_SoItOutlivesIt()
    {
        var file = Path.Combine(_root, "abs.txt");
        File.WriteAllText(file, "x");
        var asked = 0;
        var handler = new FileRpcHandler(_ => { asked++; return null; });

        var result = (await DispatchAsync("file.stat",
            new { path = file, sessionManagerId = "gone" }, handler)).GetProperty("result");

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.Equal(file, result.GetProperty("path").GetString());
        Assert.Equal(0, asked);
    }

    [Theory]
    [InlineData("~/notes.md")]
    [InlineData(@"~\notes.md")]
    public void Tilde_ExpandsToTheHostsHome_EvenWithASessionNamed(string path)
    {
        var asked = 0;
        var resolved = FileRpcHandler.ResolveRequestPath(path, null, "sm-1", _ => { asked++; return _root; });

        Assert.Equal(Path.Combine(FileRpcHandler.HomeDirectory, "notes.md"), resolved);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task BareTilde_StatsTheHomeDirectory()
    {
        var result = (await DispatchAsync("file.stat", new { path = "~", sessionManagerId = "sm-1" },
            HandlerWithSessions(("sm-1", _root)))).GetProperty("result");

        Assert.True(result.GetProperty("isDirectory").GetBoolean());
        Assert.Equal(Path.GetFullPath(FileRpcHandler.HomeDirectory), result.GetProperty("path").GetString());
    }

    [Fact]
    public void Tilde_IsNotExpandedForAnotherUser()
    {
        // `~alice/x` names another user's home; it stays a relative name under the cwd rather than
        // being quietly read as ours.
        Assert.Equal(Path.Combine(_root, "~alice", "x"), FileRpcHandler.ResolveRemotePath("~alice/x", _root));
    }

    [Theory]
    [InlineData("file.stat")]
    [InlineData("file.read")]
    [InlineData("file.serve")]
    [InlineData("file.write")]
    public async Task UnknownSession_IsAnAllowlistedError_NeverAFallBackToHome(string method)
    {
        var response = await DispatchAsync(method,
            new { path = "README.md", sessionManagerId = "sm-gone", content = "x" }, HandlerWithSessions(("sm-1", _root)));

        Assert.False(response.TryGetProperty("result", out _), response.GetRawText());
        var error = response.GetProperty("error");
        Assert.Equal(FileRpcHandler.SessionGoneMessage, error.GetProperty("message").GetString());
        Assert.Equal("sm-gone", error.GetProperty("data").GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public void RelativePath_WithNoSessionAndNoCwd_StillResolvesAgainstHome()
    {
        // An older client names neither; it keeps the historical base.
        Assert.Equal(Path.Combine(FileRpcHandler.HomeDirectory, "notes.md"),
            FileRpcHandler.ResolveRequestPath("notes.md", null, null, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task Stat_AMiss_DoesNotSayWhereItLooked()
    {
        var result = (await DispatchAsync("file.stat", new { path = "absent.md", sessionManagerId = "sm-1" },
            HandlerWithSessions(("sm-1", _root)))).GetProperty("result");

        Assert.False(result.GetProperty("exists").GetBoolean());
        Assert.False(result.TryGetProperty("path", out _));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData(@"a\..\..\outside.txt")]
    public async Task EscapeAttempt_AgainstTheNamedSessionsCwd_IsRefused(string path)
    {
        var docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "secret");

        var response = await DispatchAsync("file.read",
            new { path, sessionManagerId = "sm-1" }, HandlerWithSessions(("sm-1", docs)));

        Assert.True(response.TryGetProperty("error", out var error), response.GetRawText());
        Assert.DoesNotContain("secret", response.GetRawText());
        Assert.DoesNotContain(_root, error.GetRawText());
    }

    // --- links are followed (file.* is an arbitrary-filesystem capability) ----

    /// <summary>
    /// Makes <paramref name="link"/> a symlink to <paramref name="target"/>; false where this
    /// machine refuses (Windows without the symlink privilege), so the test has nothing to check.
    /// </summary>
    private static bool TryLink(string link, string target, bool directory = false)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A target whose length differs from any link text's, so lstat's answer cannot pass.</summary>
    private byte[] WriteTarget(string name, int length = 4096)
    {
        var dir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(dir);
        var bytes = Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(dir, name), bytes);
        return bytes;
    }

    [Fact]
    public async Task FileStat_Symlink_ReportsTheTargetsSize_AndKeepsTheLinkPath()
    {
        WriteTarget("video.webm");
        var link = Path.Combine(_root, "video.webm");
        if (!TryLink(link, Path.Combine(_root, "elsewhere", "video.webm"))) return;

        var result = await ResultAsync("file.stat", new { path = link });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.False(result.GetProperty("isDirectory").GetBoolean());
        Assert.Equal(4096, result.GetProperty("size").GetInt64());
        Assert.True(result.GetProperty("isLink").GetBoolean());
        Assert.Equal(Path.GetFullPath(link), result.GetProperty("path").GetString());
    }

    [Fact]
    public async Task FileStat_RelativeSymlink_IsResolvedFromTheLinksDirectory()
    {
        WriteTarget("clip.mp4", 3000);
        var link = Path.Combine(_root, "clip.mp4");
        if (!TryLink(link, Path.Combine("elsewhere", "clip.mp4"))) return;

        var result = await ResultAsync("file.stat", new { path = link });

        Assert.Equal(3000, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileStat_BrokenSymlink_IsAMiss_FlaggedBroken()
    {
        var link = Path.Combine(_root, "gone.webm");
        if (!TryLink(link, Path.Combine(_root, "elsewhere", "never-was.webm"))) return;

        var result = await ResultAsync("file.stat", new { path = link });

        Assert.False(result.GetProperty("exists").GetBoolean());
        Assert.True(result.GetProperty("brokenLink").GetBoolean());
    }

    [Fact]
    public async Task FileStat_SymlinkToADirectory_IsADirectory()
    {
        var target = Path.Combine(_root, "real-dir");
        Directory.CreateDirectory(target);
        var link = Path.Combine(_root, "linked-dir");
        if (!TryLink(link, target, directory: true)) return;

        var result = await ResultAsync("file.stat", new { path = link });

        Assert.True(result.GetProperty("exists").GetBoolean());
        Assert.True(result.GetProperty("isDirectory").GetBoolean());
        Assert.True(result.GetProperty("isLink").GetBoolean());
    }

    [Fact]
    public async Task FileRead_Symlink_ReturnsTheTargetsWholeContent()
    {
        var dir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(dir);
        var text = new string('t', 5000);
        await File.WriteAllTextAsync(Path.Combine(dir, "notes.txt"), text);
        var link = Path.Combine(_root, "notes.txt");
        if (!TryLink(link, Path.Combine(dir, "notes.txt"))) return;

        var result = await ResultAsync("file.read", new { path = link });

        Assert.Equal(text, result.GetProperty("content").GetString());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(5000, result.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task FileServe_Symlink_ServesTheTarget_WholeAndRanged()
    {
        // The user-visible failure: a ranged serve sized the file from lstat (the link text's
        // length) and the viewer's <video> could not load it.
        var bytes = WriteTarget("agents.webm");
        var link = Path.Combine(_root, "agents.webm");
        if (!TryLink(link, Path.Combine(_root, "elsewhere", "agents.webm"))) return;

        var whole = await ResultAsync("file.serve", new { path = link });
        Assert.Equal(bytes, Convert.FromBase64String(whole.GetProperty("content").GetString()!));
        Assert.Equal("video/webm", whole.GetProperty("mimeType").GetString());

        var range = await ResultAsync("file.serve", new { path = link, offset = 1000L, length = 2000L });
        Assert.Equal(bytes[1000..3000], Convert.FromBase64String(range.GetProperty("content").GetString()!));
        Assert.Equal(4096, range.GetProperty("totalSize").GetInt64());
    }

    /// <summary>What a download goes by to keep a log that is still being written, and to refuse a file put in its place.</summary>
    [Theory]
    [InlineData("appended", true)]
    [InlineData("cut and written again", true)]
    [InlineData("renamed over", false)]
    [InlineData("deleted and made again", false)]
    [InlineData("rotated", false)]
    public async Task FileServe_ASlice_NamesItsFile_WhateverItsLength(string how, bool sameFile)
    {
        var path = Path.Combine(_root, "live.log");
        await File.WriteAllBytesAsync(path, new byte[4000]);
        var before = await ResultAsync("file.serve", new { path, offset = 0L, length = 1000L });

        if (how == "appended") await File.AppendAllTextAsync(path, "one more line");
        else if (how == "cut and written again") await File.WriteAllBytesAsync(path, new byte[6000]);
        else if (how == "deleted and made again")
        {
            File.Delete(path);
            // The number may be used again at once; the time it was made then tells them apart, as finely as this kernel's clock ticks.
            await Task.Delay(50);
            await File.WriteAllBytesAsync(path, new byte[6000]);
        }
        else
        {
            if (how == "rotated") File.Move(path, path + ".1");
            await File.WriteAllBytesAsync(path + ".new", new byte[6000]);
            File.Move(path + ".new", path, overwrite: true);
        }
        var after = await ResultAsync("file.serve", new { path, offset = 1000L, length = 1000L });

        var identity = before.GetProperty("identity").GetString();
        if (identity is null) return; // This file system records no creation time: any growth then fails a download.
        Assert.Equal(sameFile, identity == after.GetProperty("identity").GetString());
        Assert.NotEqual(before.GetProperty("version").GetString(), after.GetProperty("version").GetString());
        Assert.False(before.GetProperty("grew").GetBoolean());
    }

    [Theory]
    [InlineData("nothing", false, false, 4000)]
    [InlineData("grows", true, true, 5000)]
    [InlineData("is cut and grows again", true, false, 4000)]
    [InlineData("is cut", true, false, 4000)]
    public async Task FileServe_ASliceDuringWhichTheFile(string how, bool changed, bool grew, long totalSize)
    {
        var path = Path.Combine(_root, "live.log");
        await File.WriteAllBytesAsync(path, new byte[4000]);
        var handler = new FileRpcHandler
        {
            DuringSliceForTest = async (file, when) =>
            {
                if (how == "nothing") return;
                if (when == "opened" && how != "grows")
                {
                    await using var cut = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    cut.SetLength(1500);
                }
                if (when == "read" && how != "is cut")
                {
                    await using var grow = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    grow.SetLength(5000);
                }
            },
        };

        var response = await DispatchAsync("file.serve", new { path, offset = 1000L, length = 1000L }, handler);
        var reply = response.GetProperty("result");

        Assert.Equal(changed, reply.GetProperty("changed").GetBoolean());
        Assert.Equal(grew, reply.GetProperty("grew").GetBoolean());
        Assert.Equal(totalSize, reply.GetProperty("totalSize").GetInt64());
        // What the app makes of the same reply.
        var slice = HostFileSlice.From(new JsonRpcResponse(1, reply, null), 1000);
        Assert.Equal((changed, grew, totalSize), (slice.Changed, slice.Grew, slice.TotalSize));
        Assert.Equal(reply.GetProperty("identity").GetString(), slice.Identity);
        Assert.Equal(reply.GetProperty("version").GetString(), slice.Version);
    }

    [Fact]
    public async Task FileServe_BrokenSymlink_IsNotFound()
    {
        var link = Path.Combine(_root, "dangling.webm");
        if (!TryLink(link, Path.Combine(_root, "elsewhere", "nothing.webm"))) return;

        var response = await DispatchAsync("file.serve", new { path = link });

        Assert.True(response.TryGetProperty("error", out var error), response.GetRawText());
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task FileServe_SymlinkToAnOversizeFile_IsHeldToTheCap()
    {
        // The cap is measured on the TARGET: a small link must not be the way past it.
        var dir = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(dir);
        var big = Path.Combine(dir, "big.bin");
        using (var f = File.Create(big)) f.SetLength(FileRpcHandler.MaxFileBytes + 1);
        var link = Path.Combine(_root, "big.bin");
        if (!TryLink(link, big)) return;

        var response = await DispatchAsync("file.serve", new { path = link });

        Assert.True(response.TryGetProperty("error", out var error), response.GetRawText());
        Assert.Contains("MB limit", error.GetProperty("message").GetString());
    }

    [Fact]
    public void ResolveRemotePath_StillRejectsTraversal_ThroughALink()
    {
        // Following links changes what a resolved path DESCRIBES, never what a request may name.
        Assert.Throws<ArgumentException>(() => FileRpcHandler.ResolveRemotePath("link/../../x", _root));
    }

    [Fact]
    public async Task FileStat_WindowsJunction_IsTheTargetDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_root, "junction-target");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "inside.txt"), "12345678");
        var junction = Path.Combine(_root, "junction");
        if (!BeagleTerm.PowerShell.WindowsJunction.TryCreate(junction, target)) return;

        var dir = await ResultAsync("file.stat", new { path = junction });
        Assert.True(dir.GetProperty("isDirectory").GetBoolean());
        Assert.True(dir.GetProperty("isLink").GetBoolean());

        var file = await ResultAsync("file.stat", new { path = Path.Combine(junction, "inside.txt") });
        Assert.Equal(8, file.GetProperty("size").GetInt64());
    }

    private static async Task<JsonElement> ResultAsync(string method, object parameters)
    {
        var response = await DispatchAsync(method, parameters);
        Assert.False(response.TryGetProperty("error", out _), response.GetRawText());
        return response.GetProperty("result");
    }

    private static async Task<JsonElement> DispatchAsync(string method, object parameters,
        FileRpcHandler? handler = null)
    {
        handler ??= new FileRpcHandler();
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var requestJson = $$"""
            {"jsonrpc":"2.0","id":1,"method":{{JsonSerializer.Serialize(method)}},"params":{{JsonSerializer.Serialize(parameters)}}}
            """;
        var request = JsonRpcProtocol.TryParseRequest(requestJson)!;

        await handler.HandleAsync(method, client, request, CancellationToken.None);

        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
