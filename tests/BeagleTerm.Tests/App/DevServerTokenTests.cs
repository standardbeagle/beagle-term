using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The dev backend's loopback port answered any local process: a browser page was held off by its Origin, but a
/// client with no Origin, which is any non-browser process of any user, got the whole WebSocket and the session
/// file server. Every upgrade and every HTTP route but the health answers now needs the per-launch token.
/// </summary>
public sealed class DevServerTokenTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("btdt").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void TheToken_IsWrittenOwnerOnly_AndMatchedExactly()
    {
        var file = Path.Combine(_dir, "dev", "devserver-1.token");
        using var token = DevServerToken.New(file);
        token.Publish();

        Assert.Equal(token.Value, File.ReadAllText(file));
        Assert.True(token.Value.Length >= 40);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(file)!));
        }
        Assert.True(token.Matches(token.Value));
        Assert.False(token.Matches(null));
        Assert.False(token.Matches(""));
        Assert.False(token.Matches(token.Value + "x"));
    }

    [Fact]
    public void Dispose_LeavesANewerBackendsToken()
    {
        var file = Path.Combine(_dir, "devserver-2.token");
        var token = DevServerToken.New(file);
        token.Publish();
        File.WriteAllText(file, "a newer backend's");
        token.Dispose();
        Assert.True(File.Exists(file));
    }

    /// <summary>
    /// A second backend on a port that is taken (a restart too soon, a forgotten one) must not cost the first its clients:
    /// it used to write its token before it tried to listen, fail, and remove the file, and every reconnect to the one
    /// still serving was then refused.
    /// </summary>
    [Fact]
    public async Task ABackendThatCannotListen_LeavesTheServingOnesToken()
    {
        var file = Path.Combine(_dir, "devserver-4.token");
        using var serving = DevServerToken.New(file);
        var (transport, port) = await StartOnFreePortAsync(serving);
        using var _ = transport;
        serving.Publish();

        using (var second = DevServerToken.New(file))
        using (var late = new WebSocketTransport(port) { RequiredToken = second })
            await Assert.ThrowsAnyAsync<HttpListenerException>(() => DevServer.ListenAsync(late, second, CancellationToken.None));

        Assert.Equal(serving.Value, File.ReadAllText(file));
    }

    /// <summary>The variable may name a file in a folder that is used for other things: that folder is not ours to close.</summary>
    [SkippableFact]
    public void AnExistingDirectoryTheVariableNames_KeepsItsMode_AndOneOthersCanWriteInIsRefused()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var shared = Directory.CreateDirectory(Path.Combine(_dir, "shared")).FullName;
        const UnixFileMode Readable = (UnixFileMode)0x1ED; // 0755
        File.SetUnixFileMode(shared, Readable);
        using (var token = DevServerToken.New(Path.Combine(shared, "t.token"), chosen: true))
        {
            token.Publish();
            Assert.Equal(Readable, File.GetUnixFileMode(shared));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(token.FilePath));
        }

        File.SetUnixFileMode(shared, (UnixFileMode)0x1FF); // 0777: anyone could put their own file there
        using var refused = DevServerToken.New(Path.Combine(shared, "t.token"), chosen: true);
        Assert.Throws<UnauthorizedAccessException>(refused.Publish);
    }

    [Fact]
    public void TheFile_IsTheVariables_ElseTheSourceTreesOne_ElseTheStateDirectorys()
    {
        var repo = Path.Combine(_dir, "repo");
        var bin = Directory.CreateDirectory(Path.Combine(repo, "src", "BeagleTerm", "bin")).FullName;
        File.WriteAllText(Path.Combine(repo, "BeagleTerm.sln"), "");
        var settings = BeagleTerm.Utilities.PathSettings.Resolve(
            name => name == "BEAGLE_STATE_DIR" ? Path.Combine(_dir, "state") : null, filePath: null, fileText: null, home: _dir);

        Assert.Equal(Path.GetFullPath(Path.Combine(_dir, "t.token")),
            DevServerToken.FileFor(5280, n => n == DevServerToken.FileVariable ? Path.Combine(_dir, "t.token") : null, settings, bin));
        Assert.Equal(Path.Combine(repo, ".beagle-dev", "devserver-5281.token"),
            DevServerToken.FileFor(5281, _ => null, settings, bin));
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "installed")).FullName;
        Assert.EndsWith("devserver-5282.token", DevServerToken.FileFor(5282, _ => null, settings, outside));
        Assert.DoesNotContain(".beagle-dev", DevServerToken.FileFor(5282, _ => null, settings, outside));
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/health", true)]
    [InlineData("/health/session-capacity", true)]
    [InlineData("/healthz", false)]
    [InlineData("/session-file", false)]
    [InlineData("/plugins/x/y.js", false)]
    public void OnlyTheHealthAnswers_AreOpen(string path, bool open)
    {
        Assert.Equal(open, DevServerToken.IsOpenPath(path));
    }

    [Fact]
    public async Task AClientWithoutTheToken_IsRefused_AtTheUpgradeAndOnTheFileServer()
    {
        using var token = DevServerToken.New(Path.Combine(_dir, "devserver-3.token"));
        var (transport, port) = await StartOnFreePortAsync(token);
        using var _ = transport;

        using (var anonymous = new ClientWebSocket())
        {
            await Assert.ThrowsAnyAsync<WebSocketException>(() =>
                anonymous.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        }

        using (var signed = new ClientWebSocket())
        {
            signed.Options.SetRequestHeader(DevServerToken.HeaderName, token.Value);
            await signed.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(WebSocketState.Open, signed.State);
        }

        using var http = new HttpClient();
        var file = await http.GetAsync($"http://127.0.0.1:{port}/session-file?path=/etc/hostname").WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HttpStatusCode.Unauthorized, file.StatusCode);
        var health = await http.GetAsync($"http://127.0.0.1:{port}/health").WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<(WebSocketTransport Transport, int Port)> StartOnFreePortAsync(DevServerToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = FreePort();
            var transport = new WebSocketTransport(port) { RequiredToken = token };
            try
            {
                await transport.StartAsync();
                return (transport, port);
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                transport.Dispose();
            }
        }
    }
}
