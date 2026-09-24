using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Regression cover for the file probe/preview path behind <c>view:open</c> and
/// <c>view:readFile</c>.
///
/// Both used to route through <c>file.read</c>. That handler answers a missing file with empty
/// content and <c>isNew = true</c> rather than an error, and the probe discarded <c>isNew</c> — so
/// every nonexistent path came back as "exists, 0 bytes" and the viewer opened an empty pane
/// instead of reporting not-found. It also pulled the entire file across the bridge just to
/// measure it, and reported UTF-16 character count where callers expect bytes.
/// </summary>
public sealed class BridgeFileContextProbeTests
{
    [Fact]
    public async Task Probe_MissingFile_ReportsNotExisting()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { exists = false, isDirectory = false, size = 0 });

        var (exists, size, error) = await context.ProbeFileAsync("/no/such/file");

        Assert.False(exists);
        Assert.Equal(0, size);
        Assert.Null(error);
    }

    [Fact]
    public async Task Probe_UsesStatRatherThanReadingTheFile()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { exists = true, isDirectory = false, size = 4096 });

        var (exists, size, _) = await context.ProbeFileAsync("/tmp/big.log");

        Assert.True(exists);
        Assert.Equal(4096, size);
        Assert.Equal("file.stat", Assert.Single(bridge.SentRequests).Method);
    }

    [Fact]
    public async Task Probe_BridgeError_ReportsNotExistingWithMessage()
    {
        var (context, bridge) = Build();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.InternalError, "Internal error")));

        var (exists, _, error) = await context.ProbeFileAsync("/tmp/x");

        Assert.False(exists);
        Assert.Equal("Internal error", error);
    }

    [Fact]
    public async Task ReadFileContent_PushesTheCeilingToTheHostAndReportsRealSize()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { content = "prefix", isNew = false, size = 999_999, truncated = true });

        var (content, truncated, totalSize, error) = await context.ReadFileContentAsync("/tmp/big.log", 6);

        Assert.Null(error);
        Assert.Equal("prefix", content);
        Assert.True(truncated);
        // The file's real length, not the length of the prefix that came back.
        Assert.Equal(999_999, totalSize);

        var (method, @params) = Assert.Single(bridge.SentRequests);
        Assert.Equal("file.read", method);
        Assert.Contains("\"maxBytes\":6", JsonSerializer.Serialize(@params));
    }

    private static (BridgeSessionContext Context, FakeBridge Bridge) Build()
    {
        var manager = new FakeBridgeManager();
        var context = new BridgeSessionContext(manager,
            new WslTransportConfig { Distro = "Ubuntu" }, "probe-session");
        return (context, manager.Bridge);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task Serve_PreservesBinaryAndEmptyContent(int length)
    {
        var (context, bridge) = Build();
        var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        Enqueue(bridge, new { content = Convert.ToBase64String(bytes), mimeType = "application/octet-stream" });
        var (content, _, error) = await ((ISessionContext)context).ServeFileAsync("binary.bin");
        Assert.Null(error);
        Assert.Equal(bytes, content);
        Assert.Equal("file.serve", Assert.Single(bridge.SentRequests).Method);
    }

    [Fact]
    public async Task WriteBytes_UsesBase64ThroughTheBridge()
    {
        var (context, bridge) = Build();
        byte[] bytes = [0, 255, 128, 192, 175];
        Enqueue(bridge, new { success = true, path = "/tmp/renamed.bin" });
        var (success, _, error) = await ((ISessionContext)context).WriteFileBytesAsync("renamed.bin", "/tmp", bytes);
        Assert.True(success);
        Assert.Null(error);
        var (method, parameters) = Assert.Single(bridge.SentRequests);
        Assert.Equal("file.write", method);
        var payload = JsonSerializer.SerializeToElement(parameters);
        Assert.Equal("base64", payload.GetProperty("encoding").GetString());
        Assert.Equal(bytes, Convert.FromBase64String(payload.GetProperty("content").GetString()!));
        Assert.Equal("renamed.bin", payload.GetProperty("path").GetString());
        Assert.Equal("/tmp", payload.GetProperty("cwd").GetString());
    }

    private static void Enqueue(FakeBridge bridge, object result)
    {
        var json = JsonSerializer.Serialize(result);
        bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(json).RootElement, null));
    }
}
