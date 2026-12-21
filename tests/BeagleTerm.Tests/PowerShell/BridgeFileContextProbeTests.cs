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

        var (exists, size, error, _, _) = await context.Files.ProbeFileAsync("/no/such/file");

        Assert.False(exists);
        Assert.Equal(0, size);
        Assert.Null(error);
    }

    [Fact]
    public async Task Probe_UsesStatRatherThanReadingTheFile()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { exists = true, isDirectory = false, size = 4096 });

        var (exists, size, _, _, _) = await context.Files.ProbeFileAsync("/work/big.log");

        Assert.True(exists);
        Assert.Equal(4096, size);
        Assert.Equal("file.stat", Assert.Single(bridge.SentRequests).Method);
    }

    [Fact]
    public async Task Probe_CarriesTheHostsWordThatItIsAFolder()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { exists = true, isDirectory = true, size = 0L, path = "/srv/app/scripts" });

        var (exists, _, _, resolved, isDirectory) = await context.Files.ProbeFileAsync("scripts");

        Assert.True(exists);
        Assert.True(isDirectory);
        Assert.Equal("/srv/app/scripts", resolved);
    }

    [Fact]
    public async Task Probe_BridgeError_ReportsNotExistingWithMessage()
    {
        var (context, bridge) = Build();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.InternalError, "Internal error")));

        var (exists, _, error, _, _) = await context.Files.ProbeFileAsync("/work/x");

        Assert.False(exists);
        Assert.Equal("Internal error", error);
    }

    [Fact]
    public async Task ReadFileContent_PushesTheCeilingToTheHostAndReportsRealSize()
    {
        var (context, bridge) = Build();
        Enqueue(bridge, new { content = "prefix", isNew = false, size = 999_999, truncated = true });

        var (content, truncated, totalSize, error) = await context.Files.ReadFileContentAsync("/work/big.log", 6);

        Assert.Null(error);
        Assert.Equal("prefix", content);
        Assert.True(truncated);
        // The file's real length, not the length of the prefix that came back.
        Assert.Equal(999_999, totalSize);

        var (method, @params) = Assert.Single(bridge.SentRequests);
        Assert.Equal("file.read", method);
        Assert.Contains("\"maxBytes\":6", JsonSerializer.Serialize(@params));
    }

    private static (BridgeSessionContext Context, FakeBridge Bridge) Build(string? sessionManagerId = null)
    {
        var manager = new FakeBridgeManager();
        var context = new BridgeSessionContext(manager,
            new WslTransportConfig { Distro = "Ubuntu" }, "probe-session");
        if (sessionManagerId is not null)
            context.SessionManagerId = sessionManagerId;
        return (context, manager.Bridge);
    }

    // The host resolves a relative path against the live cwd of the session the request names, so
    // every file.* request carries the context's session manager id — whatever the transport — and
    // the probe hands back the absolute path the host resolved it to.
    [Fact]
    public async Task EveryRequest_NamesTheSessionManager_AndTheProbeReturnsTheResolvedPath()
    {
        var (context, bridge) = Build("sm-42");
        var files = context.Files;
        Enqueue(bridge, new { exists = true, isDirectory = false, size = 3, path = "/home/u/docs/README.md" });
        Enqueue(bridge, new { content = "abc", isNew = false, size = 3, truncated = false });
        Enqueue(bridge, new { content = Convert.ToBase64String([1]), mimeType = "text/plain" });
        Enqueue(bridge, new { content = "abc", isNew = false });
        Enqueue(bridge, new { success = true, path = "/home/u/docs/README.md" });

        var (exists, _, _, resolved, _) = await files.ProbeFileAsync("README.md");
        await files.ReadFileContentAsync("README.md", 10);
        await files.ServeFileAsync("README.md");
        await files.ReadFileAsync("README.md", null);
        await files.WriteFileAsync("README.md", null, new FileEditWriteRequest("abc"));

        Assert.True(exists);
        Assert.Equal("/home/u/docs/README.md", resolved);
        Assert.Equal(5, bridge.SentRequests.Count);
        Assert.All(bridge.SentRequests, sent =>
        {
            var payload = JsonSerializer.SerializeToElement(sent.Params);
            Assert.Equal("README.md", payload.GetProperty("path").GetString());
            Assert.Equal("sm-42", payload.GetProperty("sessionManagerId").GetString());
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    public async Task Serve_PreservesBinaryAndEmptyContent(int length)
    {
        var (context, bridge) = Build();
        var bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
        Enqueue(bridge, new { content = Convert.ToBase64String(bytes), mimeType = "application/octet-stream" });
        var (content, _, error) = await context.Files.ServeFileAsync("binary.bin");
        Assert.Null(error);
        Assert.Equal(bytes, content);
        Assert.Equal("file.serve", Assert.Single(bridge.SentRequests).Method);
    }

    [Fact]
    public async Task WriteBytes_UsesBase64ThroughTheBridge()
    {
        var (context, bridge) = Build();
        byte[] bytes = [0, 255, 128, 192, 175];
        Enqueue(bridge, new { success = true, path = "/work/renamed.bin" });
        var (success, _, error) = await context.Files.WriteFileBytesAsync("renamed.bin", "/work", bytes);
        Assert.True(success);
        Assert.Null(error);
        var (method, parameters) = Assert.Single(bridge.SentRequests);
        Assert.Equal("file.write", method);
        var payload = JsonSerializer.SerializeToElement(parameters);
        Assert.Equal("base64", payload.GetProperty("encoding").GetString());
        Assert.Equal(bytes, Convert.FromBase64String(payload.GetProperty("content").GetString()!));
        Assert.Equal("renamed.bin", payload.GetProperty("path").GetString());
        Assert.Equal("/work", payload.GetProperty("cwd").GetString());
    }

    // A caught exception can name host paths and sockets; these results reach the frontend
    // (view:info, view:fileContent, file:read:result), so its text must never be the error.
    [Fact]
    public async Task EveryOperation_ReportsACaughtExceptionWithoutItsMessage()
    {
        const string secret = "/home/alice/.ssh/id_ed25519";
        var (context, bridge) = Build();
        var gate = new TaskCompletionSource();
        gate.SetException(new IOException($"Session bridge disconnected ({secret})"));
        bridge.RequestGate = gate;
        var files = context.Files;

        var errors = new List<string?>
        {
            (await files.ServeRangeAsync("f", 0, 10)).Error,
            (await files.ServeFileAsync("f")).Error,
            (await files.ReadFileAsync("f", null)).Error,
            (await files.WriteFileAsync("f", null, new FileEditWriteRequest("x"))).Error,
            (await files.WriteFileBytesAsync("f", null, [1])).Error,
            (await files.ProbeFileAsync("f")).Error,
            (await files.ReadFileContentAsync("f", 10)).Error,
        };

        Assert.All(errors, error =>
        {
            Assert.False(string.IsNullOrEmpty(error));
            Assert.DoesNotContain(secret, error);
        });
    }

    [Fact]
    public async Task ABridgeDeadline_IsAFailedResult_ButTheCallersCancelPropagates()
    {
        var (context, bridge) = Build();
        var deadline = new TaskCompletionSource();
        deadline.SetCanceled();
        bridge.RequestGate = deadline;
        var (_, _, error, _, _) = await context.Files.ProbeFileAsync("f");
        Assert.False(string.IsNullOrEmpty(error));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = new TaskCompletionSource();
        cancelled.SetCanceled(cts.Token);
        bridge.RequestGate = cancelled;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => context.Files.ReadFileAsync("f", null, cts.Token));
    }

    private static void Enqueue(FakeBridge bridge, object result)
    {
        var json = JsonSerializer.Serialize(result);
        bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(json).RootElement, null));
    }
}
