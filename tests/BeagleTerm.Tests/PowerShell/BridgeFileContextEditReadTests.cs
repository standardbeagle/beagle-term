using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// <c>ReadFileAsync</c> feeds the editor, and the editor saves what it was given back over the
/// file. The daemon reports <c>truncated</c> when it read a prefix — the file grew between stat
/// and read, or it has no fixed size — and that flag used to be dropped here, so saving wrote the
/// prefix over the original.
/// </summary>
public class BridgeFileContextEditReadTests
{
    [Fact]
    public async Task TruncatedRead_IsRefused()
    {
        var (_, _, error) = await ReadAsync(new { content = "prefix", isNew = false, size = 999, truncated = true });
        Assert.Equal(BridgeFileContext.TruncatedForEditMessage, error);
    }

    [Fact]
    public async Task CompleteRead_IsReturned()
    {
        var (content, isNew, error) = await ReadAsync(new { content = "whole", isNew = false, size = 5, truncated = false });
        Assert.Null(error);
        Assert.Equal("whole", content);
        Assert.False(isNew);
    }

    [Fact]
    public async Task CompleteRead_CarriesIdentityVersionAndRepresentation()
    {
        var read = await ReadAsync(new
        {
            content = "a\r\nb", isNew = false, size = 4, truncated = false,
            path = "/home/u/a/same.txt", version = "sha256:00", textEncoding = "utf-16be",
            newline = "crlf", mixedNewlines = false, editable = true,
        });

        Assert.Equal("/home/u/a/same.txt", read.ResolvedPath);
        Assert.Equal("sha256:00", read.Version);
        Assert.Equal("utf-16be", read.TextEncoding);
        Assert.Equal("crlf", read.Newline);
        Assert.True(read.Editable);
    }

    [Fact]
    public async Task UnsupportedRead_KeepsThePreviewButIsNotEditable()
    {
        var read = await ReadAsync(new
        {
            content = "�", isNew = false, size = 3, truncated = false, path = "/bin/x",
            version = "sha256:01", editable = false, unsupportedReason = "binary",
        });

        Assert.Null(read.Error);
        Assert.False(read.Editable);
        Assert.Equal("binary", read.UnsupportedReason);
        Assert.Equal("�", read.Content);
    }

    [Fact]
    public async Task ReadFromAnOlderDaemon_WithoutTheNewFields_IsEditableAndUnversioned()
    {
        var read = await ReadAsync(new { content = "old", isNew = false, size = 3, truncated = false });

        Assert.True(read.Editable);
        Assert.Null(read.Version);
        Assert.Null(read.ResolvedPath);
    }

    [Fact]
    public async Task Write_SendsThePreconditionAndRepresentation_AndParsesAConflict()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new
        {
            success = false, path = "/abs/f",
            conflict = new { reason = "deleted", currentVersion = "absent" },
        }), null));
        var context = Context(bridge);

        var write = await context.WriteFileAsync("/abs/f", null,
            new FileEditWriteRequest("x") { ExpectedVersion = "sha256:base", TextEncoding = "utf-8-bom", Newline = "crlf" });

        Assert.False(write.Success);
        Assert.Null(write.Error);
        Assert.Equal("deleted", write.Conflict!.Reason);
        Assert.Equal("absent", write.Conflict.CurrentVersion);
        var sent = JsonSerializer.SerializeToElement(bridge.SentRequests.Single().Params);
        Assert.Equal("sha256:base", sent.GetProperty("expectedVersion").GetString());
        Assert.Equal("utf-8-bom", sent.GetProperty("textEncoding").GetString());
        Assert.Equal("crlf", sent.GetProperty("newline").GetString());
    }

    [Fact]
    public async Task Write_Success_CarriesTheNewVersion()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new
        {
            success = true, path = "/abs/f", version = "sha256:new",
        }), null));

        var write = await Context(bridge).WriteFileAsync("/abs/f", null, new FileEditWriteRequest("x"));

        Assert.True(write.Success);
        Assert.Null(write.Conflict);
        Assert.Equal("sha256:new", write.Version);
    }

    private static BridgeFileContext Context(FakeBridge bridge)
        => new(_ => Task.FromResult<ISessionBridge>(bridge), () => "owner", new JsonSerializerOptions());

    private static Task<FileEditRead> ReadAsync(object reply)
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(reply), null));
        return Context(bridge).ReadFileAsync("growing.log", null);
    }
}
