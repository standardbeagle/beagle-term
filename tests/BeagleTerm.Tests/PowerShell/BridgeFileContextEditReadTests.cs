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

    private static Task<(string? Content, bool IsNew, string? Error)> ReadAsync(object reply)
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(reply), null));
        var context = new BridgeFileContext(
            _ => Task.FromResult<ISessionBridge>(bridge), () => "owner", new JsonSerializerOptions());
        return context.ReadFileAsync("growing.log", null);
    }
}
