using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The editor's relative path, from the window's message to the bytes on disk: the real relay and session context over
/// the host's real <see cref="FileRpcHandler"/>, with a file of the same name in two folders.
/// </summary>
public sealed class FileRelativePathFolderTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("relative-folder");

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public async Task ARelativePath_IsOpenedAndSaved_InItsSessionsFolder_WhereverAnotherTerminalIs()
    {
        var mine = Directory.CreateDirectory(Path.Combine(_tmp.Path, "mine")).FullName;
        var theirs = Directory.CreateDirectory(Path.Combine(_tmp.Path, "theirs")).FullName;
        var myFile = Path.Combine(mine, "notes.md");
        var theirFile = Path.Combine(theirs, "notes.md");
        await File.WriteAllTextAsync(myFile, "mine\n");
        await File.WriteAllTextAsync(theirFile, "theirs\n");

        var bridge = new HostBridge(startsIn: _tmp.Path);
        using var context = new BridgeSessionContext(
            new HostManager(bridge), new WslTransportConfig { Distro = "Ubuntu" }, "sess-1") { SessionManagerId = "sess-1" };
        var transport = new RecordingTransport();
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new FileMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            _ => context).Register((type, handler) => routes[type] = handler);

        async Task<JsonElement> SendAsync(string type, object payload)
        {
            await routes[type](JsonSerializer.SerializeToElement(payload));
            return JsonDocument.Parse(transport.Last).RootElement.GetProperty("payload").Clone();
        }
        void AnotherTerminalReportsItsFolder()
            => bridge.Notify("process.activity", new { processId = "p-2", sessionManagerId = "sess-2", cwd = theirs });

        await context.GetSessionLocationAsync("sess-1");
        bridge.Notify("sm.complete", new { sessionId = "sess-1", cwd = mine });
        AnotherTerminalReportsItsFolder();

        // Open: this session's file, and the path the editor keeps is this session's too.
        var read = await SendAsync("file:read", new { path = "notes.md", sessionId = "sess-1", correlationId = "r" });
        Assert.Equal("mine\n", read.GetProperty("content").GetString());
        var pinned = read.GetProperty("resolvedPath").GetString()!;
        Assert.Equal(myFile, pinned);

        // Save as the editor does, by the path the open answered with.
        AnotherTerminalReportsItsFolder();
        var saved = await SendAsync("file:write", new
        {
            path = pinned, content = "edited\n", sessionId = "sess-1", correlationId = "w1",
            expectedVersion = read.GetProperty("version").GetString(),
        });
        Assert.True(saved.GetProperty("success").GetBoolean());
        Assert.Equal("edited\n", await File.ReadAllTextAsync(myFile));
        Assert.Equal("theirs\n", await File.ReadAllTextAsync(theirFile));

        // Save by the relative path itself (Save as, or a host that does not say which file it opened).
        var again = await SendAsync("file:write", new { path = "notes.md", content = "again\n", sessionId = "sess-1", correlationId = "w2" });
        Assert.True(again.GetProperty("success").GetBoolean());
        Assert.Equal("again\n", await File.ReadAllTextAsync(myFile));
        Assert.Equal("theirs\n", await File.ReadAllTextAsync(theirFile));
    }

    /// <summary>A host with the real file handler, one session and whatever it is told to announce.</summary>
    private sealed class HostBridge(string startsIn) : ISessionBridge
    {
        private readonly FileRpcHandler _files = new();

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public void Notify(string method, object @params)
            => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, JsonSerializer.SerializeToElement(@params)));

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            if (method == "sm.get-env")
            {
                return new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(
                    new { cwd = startsIn, home = startsIn, platform = Environment.OSVersion.Platform.ToString() }), null);
            }
            if (method is not ("file.read" or "file.write"))
                return new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found"));

            using var output = new MemoryStream();
            var client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
            var request = JsonRpcProtocol.TryParseRequest(
                $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{JsonSerializer.Serialize(@params)}}}")!;
            await _files.HandleAsync(method, client, request, ct);
            var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
            return reply.TryGetProperty("error", out var e)
                ? new JsonRpcResponse(1L, null, new JsonRpcError(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!))
                : new JsonRpcResponse(1L, reply.GetProperty("result").Clone(), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class HostManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public string Last => _messages.Last();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
