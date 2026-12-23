using System.IO.Compression;
using BeagleTerm.Tests.Integration;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>A module package through a real daemon: sent in slices, installed, given up, and left by a client that went.</summary>
[Trait("Category", "Integration")]
public class ModulePackageDaemonTests : IAsyncLifetime
{
    private readonly TestTempDir _tmp = TestTempDir.Create("module-daemon");
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private string _sm = "";

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _server.Server.SmRuntime.ModulesFolder = () => _tmp.Path;
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "modules" });
        Assert.False(connect.IsError, connect.Error?.Message);
        _sm = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _tmp.Dispose();
    }

    private async Task SendAsync(string uploadId, byte[] data, long offset, long length)
    {
        var reply = await _bridge.SendRequestAsync("sm.modules.upload",
            new { sessionId = _sm, uploadId, offset, length, data = Convert.ToBase64String(data) });
        Assert.False(reply.IsError, reply.Error?.Message);
    }

    [Fact]
    public async Task SentInTwoSlices_ItIsInstalled()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("SliceMod.psd1").Open()))
            writer.Write("@{ ModuleVersion = '1.0.0' }");
        var package = ms.ToArray();
        var id = Guid.NewGuid().ToString("N");

        await SendAsync(id, package[..50], 0, package.Length);
        await SendAsync(id, package[50..], 50, package.Length);
        var reply = await _bridge.SendRequestAsync("sm.modules.install",
            new { sessionId = _sm, name = "SliceMod", version = "1.0.0", uploadId = id });

        Assert.False(reply.IsError, reply.Error?.Message);
        Assert.True(reply.Result!.Value.GetProperty("success").GetBoolean(), reply.Result.Value.ToString());
        Assert.True(File.Exists(Path.Combine(_tmp.Path, "SliceMod", "1.0.0", "SliceMod.psd1")));
        Assert.Equal(0, _server.Server.SmRuntime.UploadCount);
    }

    [Fact]
    public async Task GivingUp_WorksWhenTheSessionIsGone()
    {
        var id = Guid.NewGuid().ToString("N");
        await SendAsync(id, new byte[10], 0, 100);
        Assert.Equal(1, _server.Server.SmRuntime.UploadCount);

        var reply = await _bridge.SendRequestAsync("sm.modules.dropUpload", new { sessionId = "gone", uploadId = id });

        Assert.False(reply.IsError, reply.Error?.Message);
        Assert.Equal(0, _server.Server.SmRuntime.UploadCount);
    }

    [Fact]
    public async Task AClientThatLeaves_LeavesNoUpload()
    {
        await SendAsync(Guid.NewGuid().ToString("N"), new byte[10], 0, 100);
        await _server.FirstClientLeavesAsync();
        Assert.Equal(0, _server.Server.SmRuntime.UploadCount);
        Assert.Empty(Directory.GetFiles(_tmp.Path));
    }
}
