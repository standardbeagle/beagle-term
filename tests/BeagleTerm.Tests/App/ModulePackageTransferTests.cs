using System.Net;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>A module package of any size: from the gallery to a file, and from there to the host in slices.</summary>
public class ModulePackageTransferTests : IDisposable
{
    private const long Large = 5L * 1024 * 1024 * 1024;
    private readonly TestTempDir _tmp = TestTempDir.Create("module-transfer");
    private string _dir => _tmp.Path;

    public void Dispose()
    {
        _tmp.Dispose();
    }

    [Fact]
    public async Task ALargePackage_GoesInSlices_AndIsNeverHeldWhole()
    {
        var bridge = new Bridge();
        await using var package = new ZeroStream(3 * SessionRuntimeProxy.PackageSliceBytes + 5);
        var result = await new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", package);

        Assert.Null(result.Error);
        Assert.Equal(["sm.modules.upload", "sm.modules.upload", "sm.modules.upload", "sm.modules.upload", "sm.modules.install"], bridge.Methods);
        Assert.Equal([0L, 1048576, 2097152, 3145728], bridge.Offsets);
        Assert.True(package.LargestRead <= SessionRuntimeProxy.PackageSliceBytes);
    }

    [Fact]
    public async Task ARefusedSlice_StopsTheSending_AndTheHostIsToldToDropIt()
    {
        var bridge = new Bridge { Refuse = (_, n) => n == 2 ? new JsonRpcError(JsonRpcProtocol.InvalidParams, "Not enough disk space") : null };
        await using var package = new ZeroStream(Large);
        var result = await new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", package);

        Assert.Contains("Not enough disk space", result.Error);
        Assert.Equal(["sm.modules.upload", "sm.modules.upload", "sm.modules.dropUpload"], bridge.Methods);
    }

    [Fact]
    public async Task ACancel_DropsTheUpload()
    {
        using var cancel = new CancellationTokenSource();
        var bridge = new Bridge { Refuse = (_, n) => { if (n == 2) cancel.Cancel(); return null; } };
        await using var package = new ZeroStream(Large);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", package, cancel.Token));
        Assert.Equal("sm.modules.dropUpload", bridge.Methods[^1]);
        Assert.DoesNotContain("sm.modules.install", bridge.Methods);
    }

    [Fact]
    public async Task AnOlderHost_StillGetsAPackageItCanTake_AndIsNamedAsTooOldForALargerOne()
    {
        static JsonRpcError? Old(string method, int _)
            => method == "sm.modules.upload" ? new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found") : null;

        var bridge = new Bridge { Refuse = Old };
        await using (var small = new ZeroStream(2_000_000))
            Assert.Null((await new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", small)).Error);
        Assert.Equal(["sm.modules.upload", "sm.modules.install"], bridge.Methods);
        Assert.Equal(2_000_000, bridge.WholePackageBytes);

        bridge = new Bridge { Refuse = Old };
        await using var large = new ZeroStream(SessionRuntimeProxy.WholePackageBytes + 1);
        Assert.Contains("too old", (await new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", large)).Error);
        Assert.DoesNotContain("sm.modules.install", bridge.Methods);
    }

    [Fact]
    public async Task CancellingTheRequest_StopsItsDownload()
    {
        var requests = new GuiRequestCancellation();
        using var request = requests.Begin("panel");
        var body = new ZeroStream(Large) { OnRead = total => { if (total > 1_000_000) requests.Cancel("panel"); } };
        using var gallery = Serving(body);
        var bridge = new Bridge();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModuleMessageHandler.InstallWithDependenciesAsync(
            new SessionRuntimeProxy(bridge, "sm"), "Mod", "1.0", [], gallery, _dir));

        Assert.Empty(bridge.Methods);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task AConnectionLostMidWay_IsSaidInWords()
    {
        var bridge = new Bridge { Refuse = (_, n) => n == 2 ? throw new IOException("pipe 0x1234 broke") : null };
        await using var package = new ZeroStream(Large);
        var result = await new SessionRuntimeProxy(bridge, "sm").InstallModuleAsync("M", "1.0", package);
        Assert.Contains("connection to this host was lost", result.Error);
        Assert.DoesNotContain("0x1234", result.Error);

        using var http = Serving(new ZeroStream(Large) { OnRead = total => { if (total > 1_000_000) throw new IOException("reset"); } });
        var lost = await Assert.ThrowsAsync<HttpRequestException>(
            () => ModulePackageInstaller.DownloadAsync(http, "http://gallery/", _dir, room: Room(long.MaxValue)));
        Assert.Null(lost.StatusCode);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ADownload_IsAFileThatGoesWhenClosed()
    {
        using var http = Serving(new ZeroStream(3_000_000));
        await using (var package = await ModulePackageInstaller.DownloadAsync(http, "http://gallery/", _dir, room: Room(long.MaxValue)))
        {
            Assert.Equal(3_000_000, package.Length);
            Assert.Equal(0, package.Position);
        }
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ADownloadLargerThanTheDisk_IsRefusedBeforeItsFirstByte()
    {
        var body = new ZeroStream(Large);
        using var http = Serving(body);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => ModulePackageInstaller.DownloadAsync(http, "http://gallery/", _dir, room: Room(1L << 30)));
        Assert.Contains("5 GB", ex.Message);
        Assert.Equal(0, body.LargestRead);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ADownloadThatFillsTheDisk_LeavesNothing()
    {
        long free = long.MaxValue;
        using var http = Serving(new ZeroStream(Large) { OnRead = total => { if (total > 1_000_000) free = 0; } });
        await Assert.ThrowsAsync<InvalidDataException>(
            () => ModulePackageInstaller.DownloadAsync(http, "http://gallery/", _dir, room: new DiskRoom(_dir, () => free)));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ACancelledDownload_LeavesNothing()
    {
        using var cancel = new CancellationTokenSource();
        using var http = Serving(new ZeroStream(Large) { OnRead = total => { if (total > 1_000_000) cancel.Cancel(); } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ModulePackageInstaller.DownloadAsync(http, "http://gallery/", _dir, cancel.Token, room: Room(long.MaxValue)));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    private DiskRoom Room(long free) => new(_dir, () => free);

    private static HttpClient Serving(ZeroStream body) => new(new Handler(body));

    private sealed class Handler(ZeroStream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(body);
            content.Headers.ContentLength = body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>A body of any length that takes no memory or disk, and knows the most that was asked of it at once.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        public int LargestRead { get; private set; }
        public Action<long>? OnRead { get; init; }
        public override long Position { get; set; }
        public override long Length => length;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;

        public override int Read(Span<byte> buffer)
        {
            LargestRead = Math.Max(LargestRead, buffer.Length);
            var read = (int)Math.Min(buffer.Length, length - Position);
            buffer[..read].Clear();
            Position += read;
            OnRead?.Invoke(Position);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return new(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => length + offset,
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Bridge : ISessionBridge
    {
        public List<string> Methods { get; } = [];
        public List<long> Offsets { get; } = [];
        public long WholePackageBytes { get; private set; }
        public Func<string, int, JsonRpcError?>? Refuse { get; init; }
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Methods.Add(method);
            var sent = JsonSerializer.SerializeToElement(@params);
            if (sent.TryGetProperty("offset", out var offset)) Offsets.Add(offset.GetInt64());
            if (sent.TryGetProperty("package", out var package)) WholePackageBytes = package.GetBytesFromBase64().Length;
            return Task.FromResult(Refuse?.Invoke(method, Methods.Count) is { } error
                ? new JsonRpcResponse(1, null, error)
                : new JsonRpcResponse(1, JsonDocument.Parse("{\"success\":true}").RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
