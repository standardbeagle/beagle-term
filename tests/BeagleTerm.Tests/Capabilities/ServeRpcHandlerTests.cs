using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.Serve;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>serve.detect</c> / <c>serve.waitListening</c> on the daemon: an entry already running in the folder is reported as
/// running with its terminal and ports, the wait is bounded, and bad requests are refused before anything is read.
/// </summary>
public sealed class ServeRpcHandlerTests : IDisposable
{
    private readonly string _dir;
    private readonly TestTempDir _dirTmp = TestTempDir.Create("serve-rpc");
    private readonly List<ServeLiveTerminal> _live = [];

    public ServeRpcHandlerTests()
    {
        _dir = _dirTmp.Path;
        File.WriteAllText(Path.Combine(_dir, "package.json"), """{ "scripts": { "dev": "vite", "build": "vite build" } }""");
        File.WriteAllText(Path.Combine(_dir, "pnpm-lock.yaml"), "");
        File.WriteAllText(Path.Combine(_dir, "index.html"), "<p/>");
    }

    public void Dispose() => _dirTmp.Dispose();

    private ServeRpcHandler Handler(Func<int, IReadOnlyList<int>>? ports = null, int staticPort = 8123) => new()
    {
        Live = () => _live,
        PortsOf = ports ?? (_ => []),
        Host = new ServeHost(false, p => p == "python3", () => staticPort),
    };

    [Fact]
    public void ACommandAlreadyRunningInTheFolder_IsReportedWithItsTerminalAndPorts()
    {
        _live.Add(new ServeLiveTerminal("p-1", "pnpm dev · x", _dir + Path.DirectorySeparatorChar, "/usr/bin/pnpm", ["dev"], 4242));
        _live.Add(new ServeLiveTerminal("p-2", "elsewhere", Path.GetFullPath("/work/elsewhere"), "pnpm", ["build"], 1));

        var r = Handler(pid => pid == 4242 ? [5173] : []).DetectWithRunning(_dir);

        var dev = Assert.Single(r.Commands, c => c.Label == "dev");
        Assert.Equal("p-1", dev.Running!.ProcessId);
        Assert.Equal([5173], dev.Running.Ports);
        Assert.Null(Assert.Single(r.Commands, c => c.Label == "build").Running);
    }

    [Fact]
    public void AStaticServerRunningInTheFolder_CountsWhateverPortItWasGiven()
    {
        _live.Add(new ServeLiveTerminal("p-s", "static", _dir, "python3", ["-m", "http.server", "40111", "--bind", "127.0.0.1"], null));

        var r = Handler(staticPort: 8123).DetectWithRunning(_dir);

        Assert.Equal("p-s", r.Static!.Running!.ProcessId);
        Assert.Equal([40111], r.Static.Running.Ports);
    }

    [Fact]
    public async Task WaitListening_AnUnknownEntry_IsSaidAtOnce()
    {
        var r = await Handler().WaitListeningAsync(_dir, "package.json:nope", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(r.Listening);
        Assert.Equal("unknown-entry", r.Reason);
    }

    [Fact]
    public async Task WaitListening_ReturnsTheTerminalsPort_OnceItListens()
    {
        _live.Add(new ServeLiveTerminal("p-1", null, _dir, "pnpm", ["dev"], 77));
        var calls = 0;

        var r = await Handler(_ => ++calls < 3 ? [] : [3000])
            .WaitListeningAsync(_dir, "package.json:dev", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.True(r.Listening);
        Assert.Equal([3000], r.Ports);
        Assert.Equal("p-1", r.ProcessId);
    }

    [Fact]
    public async Task WaitListening_TheStaticServersPort_AnswersWithoutAProcessTree()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var r = await Handler(staticPort: port).WaitListeningAsync(_dir, "static", port, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(r.Listening);
            Assert.Equal([port], r.Ports);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task WaitListening_ATerminalThatEndsFirst_IsExited_NotATimeout()
    {
        _live.Add(new ServeLiveTerminal("p-1", null, _dir, "pnpm", ["dev"], 77));
        var handler = Handler(_ => { _live.Clear(); return []; });

        var r = await handler.WaitListeningAsync(_dir, "package.json:dev", null, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.False(r.Listening);
        Assert.Equal("exited", r.Reason);
    }

    [Fact]
    public async Task WaitListening_NothingRunning_EndsAtItsBudget_AsNotRunning()
    {
        var r = await Handler().WaitListeningAsync(_dir, "package.json:dev", null, TimeSpan.FromMilliseconds(600), CancellationToken.None);
        Assert.False(r.Listening);
        Assert.Equal("not-running", r.Reason);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"path":"relative/x"}""")]
    public async Task Detect_WithoutAnAbsolutePath_IsInvalidParams(string parameters)
    {
        var reply = await Dispatch(Handler(), ServeCapabilityMethods.Detect, parameters);
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Detect_AMissingPath_IsInvalidParams_WithoutDisclosingIt()
    {
        var reply = await Dispatch(Handler(), ServeCapabilityMethods.Detect,
            JsonSerializer.Serialize(new { path = Path.Combine(_dir, "nope") }));
        var error = reply.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.DoesNotContain(_dir, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Detect_OverTheWire_UsesTheCamelCaseContract()
    {
        var reply = await Dispatch(Handler(), ServeCapabilityMethods.Detect, JsonSerializer.Serialize(new { path = _dir }));
        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("isDirectory").GetBoolean());
        Assert.Equal("pnpm dev", result.GetProperty("commands")[0].GetProperty("display").GetString());
        Assert.Equal("http://127.0.0.1:8123/", result.GetProperty("static").GetProperty("url").GetString());
    }

    [Fact]
    public async Task WaitListening_WithoutAnEntry_IsInvalidParams()
    {
        var reply = await Dispatch(Handler(), ServeCapabilityMethods.WaitListening, JsonSerializer.Serialize(new { path = _dir }));
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    private static async Task<JsonElement> Dispatch(ServeRpcHandler handler, string method, string parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{parameters}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
