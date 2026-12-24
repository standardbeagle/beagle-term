using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// The daemon's half: a request that names a session on another host is not served from this disk, whoever sent it.
/// </summary>
public sealed class HostWorkGuardTests : IDisposable
{
    private const string Refusal = "srv01 only runs commands";
    private readonly TestTempDir _tmp = TestTempDir.Create("host-work-guard");

    public void Dispose() => _tmp.Dispose();

    private static string? RefusalOf(string id) => id == "sm-far" ? Refusal : null;

    private static JsonRpcRequest Request(string method, object parameters)
        => JsonRpcProtocol.TryParseRequest(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }))!;

    [Theory]
    [InlineData("file.write")]
    [InlineData("filetree.list")]
    [InlineData("paste.fileBegin")]
    [InlineData("git.status")]
    [InlineData("process.run")]
    [InlineData("process.resolvePath")]
    [InlineData("acp.create")]
    [InlineData("project.identify")]
    [InlineData("project.pin")]
    [InlineData("sm.modules.install")]
    [InlineData("sm.modules.upload")]
    [InlineData("sm.modules.remove")]
    public void HostWork_ForASessionElsewhere_IsRefused_UnderEitherName(string method)
    {
        Assert.Equal(Refusal, HostWorkGuard.RefusalFor(Request(method, new { sessionManagerId = "sm-far" }), RefusalOf));
        Assert.Equal(Refusal, HostWorkGuard.RefusalFor(Request(method, new { throughSessionManagerId = "sm-far" }), RefusalOf));
        Assert.Null(HostWorkGuard.RefusalFor(Request(method, new { sessionManagerId = "sm-here" }), RefusalOf));
        Assert.Null(HostWorkGuard.RefusalFor(Request(method, new { }), RefusalOf));
    }

    [Theory]
    [InlineData("sm.exec")]
    [InlineData("sm.getCompletions")]
    [InlineData("sm.disconnect")]
    [InlineData("sm.modules.list")]
    [InlineData("sm.modules.import")]
    [InlineData("project.list")]
    [InlineData("process.transcript")]
    [InlineData("acp.list")]
    [InlineData("acp.attach")]
    public void CommandsAndRunningChats_AreNotHostWork(string method)
        => Assert.Null(HostWorkGuard.RefusalFor(Request(method, new { sessionManagerId = "sm-far" }), RefusalOf));

    [Fact]
    public void TheWindowAndTheDaemon_NameTheSessionAlike()
        => Assert.Equal(HostWorkGuard.ThroughParam, BeagleTerm.App.Handlers.BridgeRequestPipeline.ThroughParam);

    [Fact]
    public async Task TheDaemon_LeavesTheLocalFileAlone()
    {
        var file = Path.Combine(_tmp.Path, "web.config");
        await File.WriteAllTextAsync(file, "mine");
        await using var server = Daemon.CreateIsolatedForTests();
        server.HostWorkRefusalOf = RefusalOf;

        var refused = await DispatchAsync(server, Request("file.write", new { path = file, content = "theirs", sessionManagerId = "sm-far" }));

        Assert.Equal("mine", await File.ReadAllTextAsync(file));
        Assert.Equal(Refusal, refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(HostWorkUnavailableException.Code, refused.GetProperty("error").GetProperty("data").GetProperty("code").GetString());

        var served = await DispatchAsync(server, Request("file.write", new { path = file, content = "ours", sessionManagerId = "sm-here" }));
        Assert.True(served.TryGetProperty("result", out _), served.GetRawText());
        Assert.Equal("ours", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public void OnlyARemotingConfig_RefusesHostWork()
    {
        var remoting = TransportConfig.Parse("psremote://ops@srv01?transport=wsman")!;
        Assert.Contains("srv01", remoting.HostWorkRefusal);
        Assert.Null(new LocalTransportConfig().HostWorkRefusal);
        Assert.Null(new WslTransportConfig { Distro = "Ubuntu" }.HostWorkRefusal);
        Assert.Null(new WorkspaceTransportConfig { Hostname = "devbox" }.HostWorkRefusal);
        Assert.Equal(remoting.HostWorkRefusal,
            Assert.Throws<HostWorkUnavailableException>(() => HostWorkUnavailableException.ThrowIfRefused(remoting)).Message);
    }

    private static async Task<JsonElement> DispatchAsync(Daemon server, JsonRpcRequest request)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        client.SetAuthenticated();
        await server.DispatchAsync(client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        // Progress ticks carry no id.
        foreach (var line in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var root = JsonDocument.Parse(line).RootElement;
            if (root.TryGetProperty("id", out _)) return root.Clone();
        }
        throw new InvalidOperationException("No reply");
    }
}
