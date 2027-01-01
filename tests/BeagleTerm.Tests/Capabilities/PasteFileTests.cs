using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>paste.file*</c>: a file of any type attached to a terminal (dropped or pasted on the desktop, the phone's attach
/// button) is written on the daemon's host in chunks, under a safe name in a directory of its own, held to the room
/// on the disk, and answered with its path and the text to type for it.
/// </summary>
public sealed class PasteFileTests : IDisposable
{
    private readonly TestTempDir _rootTmp = TestTempDir.Create("paste-file");
    private string _root => _rootTmp.Path;
    private string Images => Path.Combine(_root, "pasted-images");
    private string Files => Path.Combine(_root, "pasted-files");

    public void Dispose() => _rootTmp.Dispose();

    private static async Task<JsonElement> Dispatch(PasteRpcHandler handler, string method, object parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    private static string Code(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("code").GetString()!;

    private static Task<JsonElement> Append(PasteRpcHandler handler, string id, long offset, params byte[] data)
        => Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset, data = Convert.ToBase64String(data) });

    private async Task<(PasteRpcHandler Handler, string UploadId)> BeginAsync(string name, long size, TimeProvider? time = null)
    {
        var handler = new PasteRpcHandler(Images, time);
        var begun = await Dispatch(handler, PasteFileMethods.Begin, new { name, size });
        return (handler, begun.GetProperty("result").GetProperty("uploadId").GetString()!);
    }

    [Fact]
    public async Task AFileInChunks_LandsOnTheHost_UnderItsOwnName_AndTheReplySaysWhatToType()
    {
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
        var (handler, id) = await BeginAsync("report.pdf", bytes.Length);

        for (var offset = 0; offset < bytes.Length; offset += 100_000)
        {
            var chunk = bytes.AsSpan(offset, Math.Min(100_000, bytes.Length - offset)).ToArray();
            var appended = await Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset, data = Convert.ToBase64String(chunk) });
            Assert.Equal(offset + chunk.Length, appended.GetProperty("result").GetProperty("received").GetInt64());
        }
        var ended = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result");

        var path = ended.GetProperty("path").GetString()!;
        Assert.True(Path.IsPathRooted(path));
        Assert.StartsWith(Path.GetFullPath(Files), path);
        Assert.Equal("report.pdf", Path.GetFileName(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(bytes.Length, ended.GetProperty("bytes").GetInt64());
        Assert.Equal(PasteRpcHandler.InsertText(path), ended.GetProperty("insert").GetString());
        Assert.Equal(0, handler.OpenUploads);
        // Only the finished file: no partial file left beside it.
        Assert.Equal(["report.pdf"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TwoFilesWithOneName_NeverMeet()
    {
        var handler = new PasteRpcHandler(Images, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var paths = new List<string>();
        foreach (var content in new byte[][] { [1], [2] })
        {
            var id = (await Dispatch(handler, PasteFileMethods.Begin, new { name = "a.txt", size = 1 })).GetProperty("result").GetProperty("uploadId").GetString();
            await Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset = 0, data = Convert.ToBase64String(content) });
            paths.Add((await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!);
        }
        Assert.NotEqual(paths[0], paths[1]);
        Assert.Equal([1], await File.ReadAllBytesAsync(paths[0]));
        Assert.Equal([2], await File.ReadAllBytesAsync(paths[1]));
    }

    [Fact]
    public async Task AnEmptyFile_IsFinishedWithoutAChunk()
    {
        var (handler, id) = await BeginAsync("empty.txt", 0);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        Assert.Empty(await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task AFileOfAnySize_IsTaken_WhenThereIsRoom()
    {
        var handler = new PasteRpcHandler(Images, room: dir => new DiskRoom(dir, () => long.MaxValue));
        var reply = await Dispatch(handler, PasteFileMethods.Begin, new { name = "big.iso", size = 100L * FileRpcHandler.MaxFileBytes });
        Assert.True(reply.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task RoomIsCountedForEveryUploadThatIsGoing_UntilItIsLeftIdle()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var handler = new PasteRpcHandler(Images, time, room: dir => new DiskRoom(dir, () => DiskRoom.Reserve + 10));
        Task<JsonElement> Begin() => Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 6 });
        var id = (await Begin()).GetProperty("result").GetProperty("uploadId").GetString()!;
        Assert.Equal("disk-full", Code(await Begin()));
        await Append(handler, id, 0, 1, 2);
        Assert.True((await Begin()).TryGetProperty("result", out _));
        Assert.Equal("disk-full", Code(await Begin()));
        time.Advance(PasteRpcHandler.PendingIdle + TimeSpan.FromMinutes(1));
        Assert.True((await Begin()).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task AFullDisk_RefusesTheBegin_AndEndsAnUploadThatIsGoing_LeavingNothing()
    {
        var free = DiskRoom.Reserve + 3;
        var handler = new PasteRpcHandler(Images, room: dir => new DiskRoom(dir, () => free));
        Assert.Equal("disk-full", Code(await Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 4 })));
        Assert.False(Directory.Exists(Files));

        var id = (await Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 3 })).GetProperty("result").GetProperty("uploadId").GetString()!;
        free = DiskRoom.Reserve;
        Assert.Equal("disk-full", Code(await Append(handler, id, 0, 1)));
        Assert.Equal(0, handler.OpenUploads);
        Assert.Empty(Directory.GetDirectories(Files));
    }

    [Fact]
    public async Task AfterALostConnection_TheUploadSaysHowFarItIs_AndGoesOn()
    {
        var (handler, id) = await BeginAsync("a.bin", 4);
        await Append(handler, id, 0, 1, 2);
        // A chunk whose write was cut off: its bytes are in the file and were never counted.
        var part = Directory.GetFiles(Files, "*", SearchOption.AllDirectories).Single();
        await File.AppendAllBytesAsync(part, [9]);

        var status = (await Dispatch(handler, PasteFileMethods.Status, new { uploadId = id })).GetProperty("result");
        Assert.Equal(2, status.GetProperty("received").GetInt64());
        Assert.Equal(4, status.GetProperty("size").GetInt64());
        await Append(handler, id, 2, 3, 4);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(path));
        Assert.Equal("unknown-upload", Code(await Dispatch(handler, PasteFileMethods.Status, new { uploadId = "nope" })));
    }

    [Fact]
    public async Task AnEndAskedAgain_AnswersWithTheSameFile_AndGivingItUpTakesTheFileAway()
    {
        var (handler, id) = await BeginAsync("a.bin", 1);
        await Append(handler, id, 0, 1);
        var first = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        Assert.Equal(first, (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString());
        Assert.Single(Directory.GetDirectories(Files));

        await Dispatch(handler, PasteFileMethods.Abort, new { uploadId = id });
        Assert.False(File.Exists(first));
        Assert.Equal("unknown-upload", Code(await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })));
    }

    [Fact]
    public async Task AttachedFiles_StayWhileTheyAreUsed_AndAnUnfinishedOneGoesAfterADay()
    {
        // Files get old by the handler's clock where they must go: a virus scanner's read of a new file makes a time set back now again.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (handler, id) = await BeginAsync("a.bin", 1, time);
        await Append(handler, id, 0, 1);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        var dir = Path.GetDirectoryName(path)!;
        var old = DateTime.UtcNow - PasteRpcHandler.FileRetention - TimeSpan.FromDays(1);
        File.SetLastWriteTimeUtc(path, old);
        Directory.SetLastWriteTimeUtc(dir, old);
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        handler.PruneFiles();
        Assert.True(File.Exists(path));
        File.SetLastAccessTimeUtc(path, old);
        // Unpacked beside it, and still worked in.
        var work = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "unpacked")).FullName, "notes.txt");
        await File.WriteAllTextAsync(work, "x");
        Directory.SetLastWriteTimeUtc(dir, old);
        handler.PruneFiles();
        Assert.True(File.Exists(work));
        // Nobody works there any more; that the folder itself was listed today is no use of it.
        time.Advance(PasteRpcHandler.FileRetention + TimeSpan.FromDays(1));
        Directory.SetLastAccessTimeUtc(Path.GetDirectoryName(work)!, time.GetUtcNow().UtcDateTime);
        handler.PruneFiles();
        Assert.False(Directory.Exists(dir));

        // Left by a session server that is gone.
        var left = Directory.CreateDirectory(Path.Combine(Files, "20260101-000000-abcdef01")).FullName;
        var part = Path.Combine(left, ".upload.part");
        await File.WriteAllBytesAsync(part, [1]);
        time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        handler = new PasteRpcHandler(Images, time);
        handler.PruneFiles();
        Assert.True(File.Exists(part));
        time.Advance(TimeSpan.FromDays(2));
        handler.PruneFiles();
        Assert.False(Directory.Exists(left));
    }

    /// <summary>A file that can never be removed is seen in the log, without the name the user gave it.</summary>
    [SkippableFact]
    public async Task AFolderThatCannotBeRemoved_IsLogged()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "an open file holds its folder on Windows only");
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (handler, id) = await BeginAsync("a.bin", 1, time);
        await Append(handler, id, 0, 1);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        time.Advance(PasteRpcHandler.FileRetention + TimeSpan.FromDays(1));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) handler.PruneFiles();
        Assert.True(File.Exists(path));
        Assert.Contains($"attached files: {Path.GetFileName(Path.GetDirectoryName(path))} could not be removed", ServerLog.ReadAllForTests());

        handler.PruneFiles();
        Assert.False(File.Exists(path));
    }

    /// <summary>The rest of the rule is tests/Statewalk/models/file-kept.kdl.</summary>
    [Fact]
    public async Task AFileIsHeldByAProgramThatRuns_AndFor30DaysMore_AndAnUnfinishedUploadIsNot()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (handler, id) = await BeginAsync("a.bin", 1, time);
        await Append(handler, id, 0, 1);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        var came = Directory.GetLastWriteTimeUtc(Path.GetDirectoryName(path)!);
        var left = Directory.CreateDirectory(Path.Combine(Files, "20260101-000000-abcdef01")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(left, ".upload.part"), [1]);

        // A session server that does not have its terminals yet knows of none, and says that it does not know.
        handler.OldestProgram = () => DateTime.MinValue;
        time.Advance(TimeSpan.FromDays(40));
        handler.PruneFiles();
        Assert.True(File.Exists(path));
        Assert.False(Directory.Exists(left));
        // Marked on the file only: the folder still says when it came.
        Assert.Equal(came, Directory.GetLastWriteTimeUtc(Path.GetDirectoryName(path)!));

        // Its agent was started again and goes on with the conversation: 30 days from when it was last held.
        handler.OldestProgram = () => time.GetUtcNow().UtcDateTime;
        time.Advance(TimeSpan.FromDays(29));
        handler.PruneFiles();
        Assert.True(File.Exists(path));
        time.Advance(TimeSpan.FromDays(2));
        handler.PruneFiles();
        Assert.False(File.Exists(path));
    }

    /// <summary>An agent that unpacks an attached archive there gives the folder the archive's time (<c>tar</c>, <c>cp -a</c>).</summary>
    [Fact]
    public async Task AFolderSetBackInTime_IsStillHeldByTheProgramItWasSentTo()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (handler, id) = await BeginAsync("a.tar", 1, time);
        await Append(handler, id, 0, 1);
        var path = (await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })).GetProperty("result").GetProperty("path").GetString()!;
        var began = time.GetUtcNow().UtcDateTime.AddDays(-2);
        handler.OldestProgram = () => began;
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(path)!, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        time.Advance(TimeSpan.FromDays(40));
        handler.PruneFiles();
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task MoreBytesThanDeclared_AChunkOutOfStep_AndAnEarlyEnd_AreRefused()
    {
        var (handler, id) = await BeginAsync("a.bin", 4);
        Assert.Equal("too-large", Code(await Dispatch(handler, PasteFileMethods.Append,
            new { uploadId = id, offset = 0, data = Convert.ToBase64String(new byte[5]) })));
        Assert.Equal("out-of-step", Code(await Dispatch(handler, PasteFileMethods.Append,
            new { uploadId = id, offset = 2, data = Convert.ToBase64String(new byte[2]) })));
        await Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset = 0, data = Convert.ToBase64String(new byte[2]) });
        Assert.Equal("incomplete", Code(await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })));
        Assert.Equal(1, handler.OpenUploads);
    }

    [Fact]
    public async Task AChunkOverTheChunkBound_IsRefusedBeforeDecoding()
    {
        var (handler, id) = await BeginAsync("a.bin", PasteRpcHandler.MaxChunkBytes * 2);
        var oversized = new string('!', (PasteRpcHandler.MaxChunkBytes / 3 + 2) * 4);
        var reply = await Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset = 0, data = oversized });
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Abort_RemovesWhatArrived_AndAnUnknownUploadIsSaidSo()
    {
        var (handler, id) = await BeginAsync("a.bin", 4);
        await Dispatch(handler, PasteFileMethods.Append, new { uploadId = id, offset = 0, data = Convert.ToBase64String(new byte[2]) });
        var aborted = await Dispatch(handler, PasteFileMethods.Abort, new { uploadId = id });
        Assert.True(aborted.GetProperty("result").GetProperty("aborted").GetBoolean());
        Assert.Empty(Directory.GetDirectories(Files));
        Assert.Equal("unknown-upload", Code(await Dispatch(handler, PasteFileMethods.End, new { uploadId = id })));
        Assert.Equal("unknown-upload", Code(await Dispatch(handler, PasteFileMethods.Append,
            new { uploadId = "nope", offset = 0, data = Convert.ToBase64String(new byte[1]) })));
    }

    [Fact]
    public async Task OpenUploads_AreBounded_AndAnIdleOneIsRemoved()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var handler = new PasteRpcHandler(Images, time);
        for (var i = 0; i < PasteRpcHandler.MaxPendingUploads; i++)
            Assert.True((await Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 1 })).TryGetProperty("result", out _));
        Assert.Equal("busy", Code(await Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 1 })));

        time.Advance(PasteRpcHandler.PendingIdle + TimeSpan.FromMinutes(1));
        Assert.True((await Dispatch(handler, PasteFileMethods.Begin, new { name = "a", size = 1 })).TryGetProperty("result", out _));
        // Only the place that was needed: the others can still go on.
        Assert.Equal(PasteRpcHandler.MaxPendingUploads, handler.OpenUploads);
        time.Advance(PasteRpcHandler.PendingKept + TimeSpan.FromMinutes(1));
        handler.PruneFiles();
        Assert.Equal(0, handler.OpenUploads);
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\me\\notes.txt", "notes.txt")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("..", "file")]
    [InlineData("my file (1).png", "my_file__1_.png")]
    [InlineData("$(rm -rf ~);`x`.sh", "__rm_-rf_____x_.sh")]
    [InlineData("", "file")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("Console.txt", "Console.txt")]
    [InlineData("notes.txt...", "notes.txt")]
    [InlineData("Ünïcödé-名前.txt", "Ünïcödé-名前.txt")]
    public void TheName_IsOneSafeWord(string given, string expected) => Assert.Equal(expected, PasteRpcHandler.SafeName(given));

    [Fact]
    public void ALongName_KeepsItsExtension()
    {
        var name = PasteRpcHandler.SafeName(new string('a', 300) + ".tar.gz");
        Assert.Equal(PasteRpcHandler.MaxNameChars, name.Length);
        Assert.EndsWith(".gz", name);
        Assert.EndsWith(".abcdefghijklmnop", PasteRpcHandler.SafeName(new string('a', 300) + ".abcdefghijklmnop"));
        var wide = PasteRpcHandler.SafeName(new string('名', 200) + ".txt");
        Assert.True(Encoding.UTF8.GetByteCount(wide) <= PasteRpcHandler.MaxNameBytes);
        Assert.EndsWith("名.txt", wide);
    }

    [Theory]
    [InlineData("/home/me/.config/beagleterm/pasted-files/x/a.txt", false, "/home/me/.config/beagleterm/pasted-files/x/a.txt")]
    [InlineData("/home/jo smith/a.txt", false, "'/home/jo smith/a.txt'")]
    [InlineData("/home/o'neil/a.txt", false, "'/home/o'\\''neil/a.txt'")]
    [InlineData("C:\\Users\\me\\a.txt", true, "C:\\Users\\me\\a.txt")]
    [InlineData("C:\\Users\\Jo Smith\\a.txt", true, "\"C:\\Users\\Jo Smith\\a.txt\"")]
    public void ThePath_IsTypedAsTheHostReadsIt(string path, bool windows, string expected)
        => Assert.Equal(expected, PasteRpcHandler.InsertText(path, windows));

    [Fact]
    public void EveryMethod_HasADispatchPolicy()
    {
        foreach (var method in new[] { PasteFileMethods.Begin, PasteFileMethods.Append, PasteFileMethods.Status, PasteFileMethods.End, PasteFileMethods.Abort })
            Assert.True(DispatchOrdering.HasPolicy(method), method);
    }
}
