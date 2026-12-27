using System.Formats.Tar;
using System.Text;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Transfers;

/// <summary>
/// <c>file.placeTree</c> against the session server's own handlers: what was dropped lands in the folder as it was, and an archive that
/// is anything else writes nothing at all.
/// </summary>
public sealed class PlaceTreeTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("place-tree");
    private readonly UploadHost _host;
    private readonly string _work;

    public PlaceTreeTests()
    {
        _work = Directory.CreateDirectory(_tmp.File("work")).FullName;
        _host = new UploadHost(_tmp.File("daemon"), _work);
    }

    public void Dispose() => _tmp.Dispose();

    private static TarEntry FileEntry(string name, string content) => new PaxTarEntry(TarEntryType.RegularFile, name)
    {
        DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
        ModificationTime = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero),
    };

    private static TarEntry FolderEntry(string name) => new PaxTarEntry(TarEntryType.Directory, name);

    private static TarEntry LinkEntry(TarEntryType type, string name, string to) => new PaxTarEntry(type, name) { LinkName = to };

    private static byte[] Tar(params TarEntry[] entries)
    {
        using var into = new MemoryStream();
        using (var writer = new TarWriter(into, leaveOpen: true))
            foreach (var entry in entries) writer.WriteEntry(entry);
        return into.ToArray();
    }

    private async Task<string> UploadAsync(byte[] bytes, bool toPlace = true)
    {
        var begun = await _host.SendRequestAsync(PasteFileMethods.Begin, new { name = "dropped.tar", size = bytes.Length, toPlace });
        var id = begun.Result!.Value.GetProperty("uploadId").GetString()!;
        PasteUploads.Finish(_host.Paste, id, bytes);
        return id;
    }

    private Task<JsonRpcResponse> PlaceAsync(string uploadId, string? path = null)
        => _host.SendRequestAsync("file.placeTree", new { path = path ?? _work, uploadId });

    private static string? Code(JsonRpcResponse reply) => BeagleTerm.App.Handlers.BridgeRefusals.DataString(reply.Error!, "code");

    private string[] There() => [.. Directory.GetFileSystemEntries(_work, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_work, f).Replace('\\', '/') + (Directory.Exists(f) ? "/" : "")).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task FilesAndFolders_LandAsTheyWere_EmptyFoldersToo()
    {
        var longName = string.Join('/', Enumerable.Repeat("a-folder-with-a-long-name", 6)) + "/größe 日本.txt";
        var id = await UploadAsync(Tar(FileEntry("lone.txt", "lone"), FolderEntry("proj/"), FolderEntry("proj/empty/"),
            FileEntry("proj/a b.txt", "alpha"), FileEntry("proj/none.txt", ""), FileEntry("proj/" + longName, "deep")));

        var reply = await PlaceAsync(id);

        Assert.Null(reply.Error);
        Assert.Equal(4, reply.Result!.Value.GetProperty("files").GetInt32());
        Assert.Equal(13, reply.Result!.Value.GetProperty("bytes").GetInt64());
        Assert.Equal("lone", await File.ReadAllTextAsync(Path.Combine(_work, "lone.txt")));
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(_work, "proj", "a b.txt")));
        Assert.Equal("", await File.ReadAllTextAsync(Path.Combine(_work, "proj", "none.txt")));
        Assert.Equal("deep", await File.ReadAllTextAsync(Path.Combine(_work, "proj", longName)));
        Assert.True(Directory.Exists(Path.Combine(_work, "proj", "empty")));
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), File.GetLastWriteTimeUtc(Path.Combine(_work, "lone.txt")));
    }

    [Fact]
    public async Task AFolderThatIsThere_IsJoined_AndItsOtherFilesStay()
    {
        Directory.CreateDirectory(Path.Combine(_work, "proj"));
        await File.WriteAllTextAsync(Path.Combine(_work, "proj", "mine.txt"), "mine");
        await File.WriteAllTextAsync(Path.Combine(_work, "proj", "a.txt"), "old");

        Assert.Null((await PlaceAsync(await UploadAsync(Tar(FolderEntry("proj/"), FileEntry("proj/a.txt", "new"))))).Error);

        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(_work, "proj", "a.txt")));
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(_work, "proj", "mine.txt")));
    }

    public static TheoryData<string, string> BadNames() => new()
    {
        { "../out.txt", "bad-archive" },
        { "proj/../../out.txt", "bad-archive" },
        { "/out.txt", "bad-archive" },
        { "./", "bad-archive" },
    };

    /// <summary>The good file before it is not written either.</summary>
    [Theory]
    [MemberData(nameof(BadNames))]
    public async Task ANameThatLeavesTheFolder_RefusesEverything(string name, string code)
    {
        var reply = await PlaceAsync(await UploadAsync(Tar(FileEntry("good.txt", "good"), FileEntry(name, "bad"))));

        Assert.Equal(code, Code(reply));
        Assert.Empty(There());
        Assert.False(File.Exists(Path.Combine(_tmp.File("work"), "..", "out.txt")));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    public async Task ALinkInTheArchive_RefusesEverything(TarEntryType type)
    {
        var reply = await PlaceAsync(await UploadAsync(Tar(FileEntry("good.txt", "good"), LinkEntry(type, "link", "/etc"))));
        Assert.Equal("bad-archive", Code(reply));
        Assert.Empty(There());
    }

    /// <summary>One name can't be two things, and the second must not silently take the first one's place.</summary>
    [Fact]
    public async Task TwoOfOneName_RefuseEverything()
    {
        foreach (var archive in new[]
        {
            Tar(FileEntry("a", "1"), FileEntry("a", "2")),
            Tar(FileEntry("a", "1"), FileEntry("a/b", "2")),
            Tar(FileEntry("a/b", "1"), FileEntry("a", "2")),
            Tar(FileEntry("a", "1"), FolderEntry("a/")),
        })
        {
            Assert.Equal("same-name", Code(await PlaceAsync(await UploadAsync(archive))));
            Assert.Empty(There());
        }
    }

    [SkippableFact]
    public async Task NamesThatDifferOnlyInCase_AreTwoFiles_OrRefused()
    {
        var reply = await PlaceAsync(await UploadAsync(Tar(FileEntry("a.txt", "1"), FileEntry("A.txt", "2"))));
        if (OperatingSystem.IsLinux()) Assert.Equal(["A.txt", "a.txt"], There());
        else
        {
            Assert.Equal("same-name", Code(reply));
            Assert.Empty(There());
        }
    }

    [SkippableTheory]
    [InlineData("nul.txt", "bad-name")]
    [InlineData("ab:c", "bad-name")]
    [InlineData("proj/a:b", "bad-name")]
    [InlineData("dot.", "bad-name")]
    [InlineData("a:b", "bad-archive")] // "b" on drive A: leaves the folder
    public async Task ANameWindowsCantHold_RefusesEverything(string name, string code)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows names");
        var reply = await PlaceAsync(await UploadAsync(Tar(FileEntry("good.txt", "good"), FileEntry(name, "bad"))));
        Assert.Equal(code, Code(reply));
        Assert.Empty(There());
    }

    /// <summary>A link somebody made in the folder leads out of it.</summary>
    [SkippableFact]
    public async Task ALinkInTheFolder_IsNotWrittenThrough()
    {
        Skip.If(OperatingSystem.IsWindows(), "making links needs a right on Windows");
        var outside = Directory.CreateDirectory(_tmp.File("outside")).FullName;
        var secret = Path.Combine(outside, "a.txt");
        await File.WriteAllTextAsync(secret, "theirs");
        Directory.CreateSymbolicLink(Path.Combine(_work, "proj"), outside);
        File.CreateSymbolicLink(Path.Combine(_work, "lone.txt"), secret);

        foreach (var name in new[] { "proj/a.txt", "proj/new.txt", "lone.txt" })
            Assert.Equal("link", Code(await PlaceAsync(await UploadAsync(Tar(FileEntry("good.txt", "good"), FileEntry(name, "mine"))))));

        Assert.Equal("theirs", await File.ReadAllTextAsync(secret));
        Assert.Equal(["a.txt"], Directory.GetFiles(outside).Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(_work, "good.txt")));
    }

    /// <summary>The folder can be shared: what was a folder when the archive was judged can be a link by the time it is written to.</summary>
    [SkippableFact]
    public async Task AFolderThatBecomesALinkMeanwhile_IsNotWrittenThrough()
    {
        Skip.If(OperatingSystem.IsWindows(), "making links needs a right on Windows");
        var outside = Directory.CreateDirectory(_tmp.File("outside")).FullName;
        var id = await UploadAsync(Tar(FileEntry("first.txt", "1"), FileEntry("proj/a.txt", "2")));
        _host.FileRpc.DuringPlaceForTest = () =>
        {
            if (!Path.Exists(Path.Combine(_work, "proj"))) Directory.CreateSymbolicLink(Path.Combine(_work, "proj"), outside);
            return Task.CompletedTask;
        };

        Assert.Equal("link", Code(await PlaceAsync(id)));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task SomethingElseUnderTheName_RefusesEverything()
    {
        Directory.CreateDirectory(Path.Combine(_work, "a.txt"));
        await File.WriteAllTextAsync(Path.Combine(_work, "proj"), "a file");
        foreach (var archive in new[] { Tar(FileEntry("good.txt", "g"), FileEntry("a.txt", "x")), Tar(FileEntry("good.txt", "g"), FileEntry("proj/x", "x")), Tar(FileEntry("good.txt", "g"), FolderEntry("proj/")) })
            Assert.Equal("in-the-way", Code(await PlaceAsync(await UploadAsync(archive))));
        Assert.Equal(["a.txt/", "proj"], There());
        Assert.Equal("a file", await File.ReadAllTextAsync(Path.Combine(_work, "proj")));
    }

    [Fact]
    public async Task WhatIsNoArchive_OrACutOne_WritesNothing()
    {
        var whole = Tar(FileEntry("a.txt", new string('x', 5000)), FileEntry("b.txt", new string('y', 5000)));
        foreach (var bytes in new[] { Enumerable.Repeat((byte)'x', 2000).ToArray(), whole[..^7000] })
        {
            Assert.NotNull((await PlaceAsync(await UploadAsync(bytes))).Error);
            Assert.Empty(There());
        }
    }

    /// <summary>The answer was lost, and somebody edited a file since: asked again, nothing is written again.</summary>
    [Fact]
    public async Task AskedAgain_ALaterEditStays()
    {
        var id = await UploadAsync(Tar(FileEntry("a.txt", "a"), FileEntry("b.txt", "b")));
        await PlaceAsync(id);
        await File.WriteAllTextAsync(Path.Combine(_work, "a.txt"), "edited");

        var again = await PlaceAsync(id);

        Assert.Equal(2, again.Result!.Value.GetProperty("files").GetInt32());
        Assert.Equal("edited", await File.ReadAllTextAsync(Path.Combine(_work, "a.txt")));
    }

    /// <summary>It stopped in the middle and is asked again: it goes on, and leaves alone what it had placed.</summary>
    [Fact]
    public async Task StoppedInTheMiddle_ItGoesOnThere()
    {
        var id = await UploadAsync(Tar(FileEntry("a.txt", "a"), FileEntry("b.txt", "b"), FileEntry("c.txt", "c")));
        var copied = 0;
        _host.FileRpc.DuringPlaceForTest = () => ++copied == 2 ? throw new IOException("the disk went away") : Task.CompletedTask;
        Assert.Equal(FileRpcHandler.StoppedMessage + " (1 of the files is in place)", (await PlaceAsync(id)).Error!.Message);
        Assert.Equal(["a.txt"], There());
        await File.WriteAllTextAsync(Path.Combine(_work, "a.txt"), "edited");
        _host.FileRpc.DuringPlaceForTest = null;

        var reply = await PlaceAsync(id);

        Assert.Equal(3, reply.Result!.Value.GetProperty("files").GetInt32());
        Assert.Equal(["a.txt", "b.txt", "c.txt"], There());
        Assert.Equal("edited", await File.ReadAllTextAsync(Path.Combine(_work, "a.txt")));
    }

    /// <summary>Two requests at once: the second waits for the first and writes nothing.</summary>
    [Fact]
    public async Task TwoRequestsAtOnce_PlaceOnce()
    {
        var id = await UploadAsync(Tar(FileEntry("a.txt", "a"), FileEntry("b.txt", "b")));
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = 0;
        _host.FileRpc.DuringPlaceForTest = () => { Interlocked.Increment(ref copies); return goOn.Task; };
        var both = new[] { PlaceAsync(id), PlaceAsync(id) };
        goOn.SetResult();
        foreach (var reply in await Task.WhenAll(both)) Assert.Equal(2, reply.Result!.Value.GetProperty("files").GetInt32());
        Assert.Equal(2, copies);
    }

    /// <summary>A cancel ends it: the file that was whole stays, the one under way leaves nothing.</summary>
    [Fact]
    public async Task GivenUpMeanwhile_NoHalfFileStays()
    {
        var id = await UploadAsync(Tar(FileEntry("a.txt", "a"), FileEntry("b.txt", "b"), FileEntry("c.txt", "c")));
        var copied = 0;
        _host.FileRpc.DuringPlaceForTest = async () =>
        {
            if (++copied == 2) await _host.SendRequestAsync(PasteFileMethods.Abort, new { uploadId = id });
        };

        Assert.Equal("unknown-upload", Code(await PlaceAsync(id)));
        Assert.Equal(["a.txt"], There());
        Assert.Equal("unknown-upload", Code(await PlaceAsync(id)));
        Assert.Empty(_host.Staged);
    }

    /// <summary>Two folders for one upload would be two copies, each a part of it.</summary>
    [Fact]
    public async Task AnUploadGoesIntoOneFolder()
    {
        var id = await UploadAsync(Tar(FileEntry("a.txt", "a")));
        await PlaceAsync(id);
        var other = Directory.CreateDirectory(_tmp.File("other")).FullName;
        Assert.Equal(FileRpcHandler.OtherFolderMessage + " (1 of the files is in place)", (await PlaceAsync(id, other)).Error!.Message);
        Assert.Empty(Directory.GetFiles(other));
    }

    /// <summary>Only an upload that was begun for a place gets one.</summary>
    [Fact]
    public async Task AnAttachedFile_IsNotUnpacked()
    {
        Assert.Equal("unknown-upload", Code(await PlaceAsync(await UploadAsync(Tar(FileEntry("a.txt", "a")), toPlace: false))));
        Assert.Empty(There());
    }

    [Fact]
    public async Task AskedFirst_ItSaysWhere_AndWritesNothing()
    {
        await File.WriteAllTextAsync(Path.Combine(_work, "a.txt"), "a");
        async Task<JsonRpcResponse> AskAsync(string path) => await _host.SendRequestAsync("file.placeTree", new { path, size = 10, sessionManagerId = "sm-1" });

        Assert.Equal(_work, (await AskAsync(".")).Result!.Value.GetProperty("path").GetString());
        Assert.Equal(FileRpcHandler.NoFolderMessage, (await AskAsync("gone")).Error!.Message);
        Assert.Equal(FileRpcHandler.NotAFolderMessage, (await AskAsync("a.txt")).Error!.Message);
        Assert.Equal(["a.txt"], There());
    }

    [Fact]
    public async Task TooLittleRoom_IsSaidFirst()
    {
        _host.FileRpc.Room = path => new BeagleTerm.Pty.Transport.DiskRoom(path, () => 300L * 1024 * 1024);
        var reply = await _host.SendRequestAsync("file.placeTree", new { path = _work, size = 100L * 1024 * 1024 });
        Assert.Equal("disk-full", Code(reply));
    }

    /// <summary>As long as the disk allows, which leaves no room for a temp file named after it.</summary>
    [Fact]
    public async Task TheLongestName_Arrives_AndALongerOneRefusesEverything()
    {
        var longest = new string('n', 255);
        Assert.Null((await PlaceAsync(await UploadAsync(Tar(FileEntry(longest, "n"))))).Error);
        Assert.Equal([longest], There());

        foreach (var name in new[] { longest + "n", string.Join('/', Enumerable.Repeat(new string('d', 200), 25)) })
            Assert.Equal("bad-name", Code(await PlaceAsync(await UploadAsync(Tar(FileEntry("good.txt", "good"), FileEntry(name, "x"))))));
        Assert.Equal([longest], There());
    }

    /// <summary>What a header announces is not believed, and never allocated.</summary>
    [Fact]
    public async Task AHeaderThatAnnouncesGigabytes_IsRefused()
    {
        var tar = Tar(FileEntry("a.txt", "a"));
        Assert.Equal((byte)'x', tar[156]);
        Encoding.ASCII.GetBytes("17777777777").CopyTo(tar, 124);
        var sum = tar.Take(512).Select((b, i) => i is >= 148 and < 156 ? 32 : b).Sum();
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0')).CopyTo(tar, 148);

        Assert.Equal("bad-archive", Code(await PlaceAsync(await UploadAsync(tar))));
        Assert.Empty(There());
    }

    /// <summary>The look at the headers and the reader have to agree on where each one is, or a header could hide in a file's bytes.</summary>
    [Fact]
    public async Task AHeaderHiddenBehindAFalseSize_IsFound()
    {
        var hidden = Tar(new PaxTarEntry(TarEntryType.RegularFile, "b.txt", new Dictionary<string, string> { ["note"] = new string('n', 100_000) }));
        var tar = Tar(new PaxTarEntry(TarEntryType.RegularFile, "a.txt", new Dictionary<string, string> { ["sizf"] = "0" }) { DataStream = new MemoryStream(hidden) });
        "size"u8.CopyTo(tar.AsSpan(tar.AsSpan().IndexOf("sizf=0"u8)));

        Assert.Equal("bad-archive", Code(await PlaceAsync(await UploadAsync(tar))));
        Assert.Empty(There());
    }

    [Fact]
    public async Task ALineBreakInsideARecord_IsRefused()
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, "a.txt", new Dictionary<string, string> { ["note"] = "n!9 size=3!" });
        var tar = Tar(entry);
        // .NET writes no such record: put in afterwards, at the same length.
        "n\n9 size=3\n"u8.CopyTo(tar.AsSpan(tar.AsSpan().IndexOf("n!9 size=3!"u8)));

        Assert.Equal("bad-archive", Code(await PlaceAsync(await UploadAsync(tar))));
        Assert.Empty(There());
    }

    /// <summary>.NET ends a number at its first NUL and an archive at a header without a sum: neither may hide or drop what follows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeaderReadersDisagreeOn_IsRefused(bool isSize)
    {
        var tar = Tar(FileEntry("a.txt", "a"), FileEntry("b.txt", "b"));
        // The second entry's own header: behind the first entry's three blocks and content, and its pax header and records.
        var at = 6 * 512;
        Assert.Equal((byte)'0', tar[at + 156]);
        if (isSize)
        {
            "\0002000\0"u8.CopyTo(tar.AsSpan(at + 124));
            SetSum(tar.AsSpan(at, 512));
        }
        else tar.AsSpan(at + 148, 8).Clear();

        Assert.Equal("bad-archive", Code(await PlaceAsync(await UploadAsync(tar))));
        Assert.Empty(There());
    }

    private static void SetSum(Span<byte> header)
    {
        var sum = 0;
        for (var i = 0; i < 512; i++) sum += i is >= 148 and < 156 ? 32 : header[i];
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header[148..]);
    }

    /// <summary>Somebody swaps a link in after the look and before the write: the file behind it stays as it is.</summary>
    [SkippableFact]
    public async Task AFileThatBecomesALinkMeanwhile_IsNotWrittenThrough()
    {
        Skip.If(OperatingSystem.IsWindows(), "making links needs a right on Windows");
        var theirs = _tmp.File("theirs.txt");
        await File.WriteAllTextAsync(theirs, "theirs");
        var place = Path.Combine(_work, "a.txt");
        _host.FileRpc.DuringPlaceForTest = () => { File.CreateSymbolicLink(place, theirs); return Task.CompletedTask; };

        Assert.Equal("link", Code(await PlaceAsync(await UploadAsync(Tar(FileEntry("a.txt", "mine"))))));
        Assert.Equal("theirs", await File.ReadAllTextAsync(theirs));
    }
}
