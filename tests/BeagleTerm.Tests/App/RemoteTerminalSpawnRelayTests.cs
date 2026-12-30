using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's backend and terminals on another computer: a PowerShell remoting session's start says that it is for there, and the
/// helper is compiled only on a computer the user said yes for.
/// </summary>
public sealed class RemoteTerminalSpawnRelayTests : IDisposable
{
    private readonly TestTempDir _folder = TestTempDir.Create("remote-compile");
    private readonly RecordingTransport _transport = new();
    private readonly Bridge _bridge = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = [];
    private readonly ProcessHandler _handler;

    public RemoteTerminalSpawnRelayTests()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-here", new LocalTransportConfig());
        registry.Register("sm-there", PsRemoteTransportConfig.ParseUri("psremote://user@host.example?transport=wsman"));
        registry.Register("sm-other", PsRemoteTransportConfig.ParseUri("psremote://user@second.example?transport=wsman"));
        registry.Register("sm-port-a", PsRemoteTransportConfig.ParseUri("psremote://user@host.example:15985?transport=wsman"));
        registry.Register("sm-port-b", PsRemoteTransportConfig.ParseUri("psremote://user@host.example:25985?transport=wsman"));
        _handler = new ProcessHandler(new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new BridgeManager(_bridge), registry) { Compile = new RemoteCompileConsent(ConsentPath) };
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    private string ConsentPath => Path.Combine(_folder.Path, "sub", RemoteCompileConsent.FileName);

    public void Dispose()
    {
        _handler.Dispose();
        _folder.Dispose();
    }

    private async Task<Dictionary<string, object?>> SentForAsync(string manager)
    {
        await _routes["process:spawn"](JsonSerializer.SerializeToElement(new
        {
            sessionManagerId = manager, command = "vim", cols = 80, rows = 24, correlationId = "c-1", cwdOf = "p-0", launch = "template",
        })).WaitAsync(TestTimeouts.Hang);
        return _bridge.Sent.Last();
    }

    private static bool MayCompile(Dictionary<string, object?> sent) =>
        JsonSerializer.SerializeToElement(sent["remote"]).GetProperty("mayCompile").GetBoolean();

    private (string? Type, JsonElement Payload) Last()
    {
        var message = JsonDocument.Parse(_transport.Messages.Last()).RootElement;
        return (message.GetProperty("type").GetString(), message.GetProperty("payload"));
    }

    [Fact]
    public async Task OnlyASessionOnAnotherComputer_AsksForATerminalThere()
    {
        var here = await SentForAsync("sm-here");
        Assert.False(here.ContainsKey("remote"));
        Assert.Equal("p-0", here["cwdOf"]);

        var there = await SentForAsync("sm-there");
        Assert.False(MayCompile(there));
        Assert.False(there.ContainsKey("cwdOf"));
        Assert.False(there.ContainsKey("launch"));
    }

    /// <summary>The daemon ends an inline terminal with the desktop of its console, so it is told which console that is.</summary>
    [Fact]
    public async Task AnInlineTerminal_NamesTheConsoleItIsFor()
    {
        Assert.False((await SentForAsync("sm-here")).ContainsKey("ownerProcessId"));
        await _routes["process:spawn"](JsonSerializer.SerializeToElement(new
        {
            sessionManagerId = "sm-here", command = "vim", correlationId = "c-1", placement = new { desktopId = "d1", ownerProcessId = "tab-1", executionId = "e1" },
        })).WaitAsync(TestTimeouts.Hang);
        Assert.Equal("tab-1", _bridge.Sent.Last()["ownerProcessId"]);
    }

    [Fact]
    public async Task TheQuestion_IsNamedToTheWindow_AndTheYesHoldsForThatComputerOnly()
    {
        _bridge.Refusal = new JsonRpcError(-32602, "May it compile?",
            JsonSerializer.SerializeToElement(new { reason = "remote-terminal-refused", refusal = "CompileNotAgreed" }));
        await SentForAsync("sm-there");
        var (type, asked) = Last();
        Assert.Equal(("process:error", "remote-compile", "May it compile?"), (type, asked.GetProperty("code").GetString(), asked.GetProperty("error").GetString()));

        await _routes["process:allow-remote-compile"](JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-there", correlationId = "c-2" }));
        Assert.Equal("process:allow-remote-compile:result", Last().Type);
        Assert.True(MayCompile(await SentForAsync("sm-there")));
        Assert.False(MayCompile(await SentForAsync("sm-other")));
        Assert.True(new RemoteCompileConsent(ConsentPath).Has("HOST.example")); // kept, whatever the case
    }

    [Fact]
    public async Task ForwardedPortsOfOneName_AreDifferentComputers()
    {
        await _routes["process:allow-remote-compile"](JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-port-a", correlationId = "c-2" }));
        Assert.True(MayCompile(await SentForAsync("sm-port-a")));
        Assert.False(MayCompile(await SentForAsync("sm-port-b")));
        Assert.False(MayCompile(await SentForAsync("sm-there")));
    }

    [Fact]
    public async Task AWindowThatWaitedForAnothersStart_IsAskedToo()
    {
        _bridge.Refusal = new JsonRpcError(-32602, "May it compile?",
            JsonSerializer.SerializeToElement(new { reason = "remote-terminal-refused", why = "CompileNotAgreed" }));
        await SentForAsync("sm-there");
        Assert.Equal("remote-compile", Last().Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AProgramWithoutATerminal_IsNotAskedForThere()
    {
        await _routes["process:spawn"](JsonSerializer.SerializeToElement(new
        {
            sessionManagerId = "sm-there", command = "claude", usePty = false, correlationId = "c-1",
        })).WaitAsync(TestTimeouts.Hang);
        Assert.False(_bridge.Sent.Last().ContainsKey("remote"));
    }

    [Fact]
    public async Task AnswersOfSeveralWindowsAtOnce_AreAllKept()
    {
        var names = Enumerable.Range(0, 8).Select(i => $"host{i}.example").ToList();
        await Task.WhenAll(names.Select(n => Task.Run(() => new RemoteCompileConsent(ConsentPath).AllowAsync(n)))).WaitAsync(TestTimeouts.Hang);
        Assert.All(names, n => Assert.True(new RemoteCompileConsent(ConsentPath).Has(n)));
    }

    [Fact]
    public async Task AnyOtherRefusal_IsAPlainFailure()
    {
        _bridge.Refusal = new JsonRpcError(-32602, "not found",
            JsonSerializer.SerializeToElement(new { reason = "remote-terminal-refused", refusal = "StartFailed" }));
        await SentForAsync("sm-there");
        Assert.False(Last().Payload.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task AYesForNoOtherComputer_IsRefused()
    {
        await _routes["process:allow-remote-compile"](JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-here", correlationId = "c-3" }));
        Assert.Equal("process:allow-remote-compile:error", Last().Type);
        Assert.False(File.Exists(ConsentPath));
    }

    [Theory]
    [InlineData("{ \"mayCompile\": [\"host.ex")]
    [InlineData("{ \"mayCompile\": [\"\\ud800\"] }")]
    public void AFileThatCanNotBeRead_CountsAsNo(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConsentPath)!);
        File.WriteAllText(ConsentPath, content);
        Assert.False(new RemoteCompileConsent(ConsentPath).Has("host.example"));
    }

    private sealed class Bridge : ISessionBridge
    {
        public readonly ConcurrentQueue<Dictionary<string, object?>> Sent = new();
        public JsonRpcError? Refusal;
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Sent.Enqueue(new Dictionary<string, object?>((Dictionary<string, object?>)@params!));
            return Task.FromResult(Refusal is { } refusal ? new JsonRpcResponse(1L, null, refusal)
                : new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new { processId = "p-1" }), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public readonly ConcurrentQueue<string> Messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class BridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}
