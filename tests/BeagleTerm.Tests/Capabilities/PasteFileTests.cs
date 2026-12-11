using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>paste.file*</c>: a file of any type attached to a terminal (dropped or pasted on the desktop, the phone's attach
/// button) is written on the daemon's host in chunks, under a safe name in a directory of its own, held to the file
/// cap, and answered with its path and the text to type for it.
/// </summary>
public sealed class PasteFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("beagle-paste-file-").FullName;
    private string Images => Path.Combine(_root, "pasted-images");
    private string Files => Path.Combine(_root, "pasted-files");

    public void Dispose() => Directory.Delete(_root, recursive: true);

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
    public async Task AFileOverTheCap_IsRefusedAtBegin_AndNothingIsMade()
    {
        var handler = new PasteRpcHandler(Images);
        var reply = await Dispatch(handler, PasteFileMethods.Begin, new { name = "big.iso", size = FileRpcHandler.MaxFileBytes + 1 });
        Assert.Equal("too-large", Code(reply));
        Assert.False(Directory.Exists(Files));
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
        var (handler, id) = await BeginAsync("a.bin", FileRpcHandler.MaxFileBytes);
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
        Assert.Equal(1, handler.OpenUploads);
        Assert.Single(Directory.GetDirectories(Files));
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
    [InlineData("Ünïcödé-名前.txt", "Ünïcödé-名前.txt")]
    public void TheName_IsOneSafeWord(string given, string expected) => Assert.Equal(expected, PasteRpcHandler.SafeName(given));

    [Fact]
    public void ALongName_KeepsItsExtension()
    {
        var name = PasteRpcHandler.SafeName(new string('a', 300) + ".tar.gz");
        Assert.Equal(PasteRpcHandler.MaxNameChars, name.Length);
        Assert.EndsWith(".gz", name);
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
        foreach (var method in new[] { PasteFileMethods.Begin, PasteFileMethods.Append, PasteFileMethods.End, PasteFileMethods.Abort })
            Assert.True(DispatchOrdering.HasPolicy(method), method);
    }
}
