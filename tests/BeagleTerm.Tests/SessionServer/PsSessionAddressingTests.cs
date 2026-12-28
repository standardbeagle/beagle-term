using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A <c>ps.*</c> request that NAMES a session manager must find it.
///
/// <para>
/// The GUI addresses <c>ps.*</c> by the id <c>sm.connect</c> returned, so an unknown name means the
/// daemon restarted or the manager was closed. Every one of these used to build a runspace under
/// the stale id and answer as if nothing had happened: the command ran in a fresh, empty session
/// and nothing told the client to reconnect. <c>sm.exec</c> already refused; these are the same
/// runspace by another name.
/// </para>
///
/// No runspace is constructed (that is the point), so this runs in the fast gate.
/// </summary>
public sealed class PsSessionNotFoundTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly PsRpcHandler _handler;

    public PsSessionNotFoundTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new PsRpcHandler(new SessionManagerRegistry(_managers, _clients));
    }

    [Theory]
    [InlineData("ps.execute", """{"sessionId":"sm-from-a-previous-daemon","command":"1"}""")]
    [InlineData("ps.getEnvironment", """{"sessionId":"sm-from-a-previous-daemon"}""")]
    [InlineData("ps.getEnvVars", """{"sessionId":"sm-from-a-previous-daemon"}""")]
    [InlineData("ps.setEnvVar", """{"sessionId":"sm-from-a-previous-daemon","name":"X","value":"y"}""")]
    [InlineData("ps.deleteEnvVar", """{"sessionId":"sm-from-a-previous-daemon","name":"X"}""")]
    // Answered from another session, a line would be routed or expanded by the wrong aliases and variables.
    [InlineData("ps.resolveCommand", """{"sessionId":"sm-from-a-previous-daemon","command":"some-unknown-tool-xyz --flag"}""")]
    [InlineData("ps.resolveLaunch", """{"sessionId":"sm-from-a-previous-daemon","command":"some-unknown-tool-xyz --flag"}""")]
    [InlineData("ps.resolveEditor", """{"sessionId":"sm-from-a-previous-daemon"}""")]
    public async Task NamedUnknownManager_IsNotFound_AndNoRunspaceIsBuiltForIt(string method, string rawParams)
    {
        using var parameters = JsonDocument.Parse(rawParams);
        await _handler.HandleAsync(method, _client,
                new JsonRpcRequest(1L, method, parameters.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(Bound);

        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;
        var error = reply.GetProperty("error");
        Assert.Equal(RpcHandlerBase.SessionManagerNotFoundMessage, error.GetProperty("message").GetString());
        Assert.Equal("sm-from-a-previous-daemon",
            error.GetProperty("data").GetProperty("sessionManagerId").GetString());
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            error.GetProperty("data").GetProperty("daemonInstanceId").GetString());

        Assert.Empty(_managers);
        Assert.Empty(_clients);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }
}

/// <summary>
/// <c>ps.resolveLaunch</c> globs against the directory it is given, so that directory is checked
/// first: a relative or missing one is refused before any session is looked up or built.
/// </summary>
public sealed class PsResolveLaunchCwdTests : IAsyncLifetime
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly PsRpcHandler _handler;

    public PsResolveLaunchCwdTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new PsRpcHandler(new SessionManagerRegistry(_managers, _clients));
    }

    [Theory]
    [InlineData("relative/dir")]
    [InlineData("/definitely/not/a/dir/beagle")]
    public async Task ABadCwd_IsInvalidParams_AndNoRunspaceIsBuilt(string cwd)
    {
        using var parameters = JsonDocument.Parse(JsonSerializer.Serialize(new { command = "vim *.md", cwd }));
        await _handler.HandleAsync("ps.resolveLaunch", _client,
                new JsonRpcRequest(1L, "ps.resolveLaunch", parameters.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;
        var error = reply.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Equal("bad-cwd", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(_managers);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }
}

/// <summary>
/// Every daemon path that looks a session manager up answers an unknown one the same way, with
/// the data the GUI recovers on (<c>BridgeRefusals.IsSessionManagerGone</c>). process.list,
/// sm.get-env and the sm-runtime methods used to send only a text naming the id, so a daemon
/// restart under them read as an ordinary refusal.
/// </summary>
public sealed class SessionManagerNotFoundReplyTests
{
    private const string Stale = "sm-from-a-previous-daemon";

    [Theory]
    [InlineData("process.list")]
    [InlineData("process.spawn")]
    [InlineData("sm.get-env")]
    [InlineData("sm.status")]
    [InlineData("sm.exec")]
    public async Task UnknownManager_CarriesItsIdAndTheDaemonInstance(string method)
    {
        var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
        var registry = new SessionManagerRegistry(managers, new ConcurrentDictionary<string, HashSet<string>>());
        RpcHandlerBase handler = method switch
        {
            _ when method.StartsWith("process.") => new ProcessRpcHandler(managers, new()),
            "sm.status" => new SmRuntimeRpcHandler(managers),
            _ => new SmRpcHandler(registry),
        };
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });

        using var parameters = JsonDocument.Parse(
            $$"""{"sessionManagerId":"{{Stale}}","sessionId":"{{Stale}}","command":"echo","cols":80,"rows":24}""");
        await handler.HandleAsync(method, client,
                new JsonRpcRequest(1L, method, parameters.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        var error = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement.GetProperty("error");
        Assert.Equal(RpcHandlerBase.SessionManagerNotFoundMessage, error.GetProperty("message").GetString());
        Assert.Equal(Stale, error.GetProperty("data").GetProperty("sessionManagerId").GetString());
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            error.GetProperty("data").GetProperty("daemonInstanceId").GetString());
        Assert.Empty(managers);
    }
}

/// <summary>
/// The mutating <c>ps.*</c> methods are owner-checked like <c>sm.exec</c> / <c>sm.cancel</c>:
/// another live window's manager is refused, a detached one is not.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class PsOwnershipTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string HeldId = "ps-held-elsewhere";

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly PsRpcHandler _handler;

    public PsOwnershipTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new PsRpcHandler(new SessionManagerRegistry(_managers, _clients));
    }

    private async Task<JsonElement> Call(string method, object payload)
    {
        _output.SetLength(0);
        await _handler.HandleAsync(method, _client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        var text = Encoding.UTF8.GetString(_output.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement.Clone();
    }

    [Fact]
    public async Task MutatingMethods_RefuseAManagerAnotherLiveWindowHolds()
    {
        _managers[HeldId] = new SessionManagerInstance(HeldId, "another-window");

        foreach (var (method, payload) in new (string, object)[]
        {
            ("ps.execute", new { sessionId = HeldId, command = "1" }),
            ("ps.cancel", new { sessionId = HeldId }),
            ("ps.setEnvVar", new { sessionId = HeldId, name = "BEAGLE_PS_OWNER_TEST", value = "x" }),
            ("ps.deleteEnvVar", new { sessionId = HeldId, name = "BEAGLE_PS_OWNER_TEST" }),
        })
        {
            var refused = await Call(method, payload);

            Assert.True(refused.TryGetProperty("error", out var error), $"{method} was not refused");
            Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
            Assert.Equal("another-window", error.GetProperty("data").GetProperty("holderClientId").GetString());
        }
    }

    [Theory]
    [InlineData("ps.resolveCommand")]
    [InlineData("ps.resolveLaunch")]
    public async Task Resolve_ForAnUnknownName_IsNeverAnsweredFromThisClientsOtherSession(string method)
    {
        const string stale = "sm-from-a-previous-daemon";
        var registry = new SessionManagerRegistry(_managers, _clients);
        _managers["sm-other"] = new SessionManagerInstance("sm-other", _client.Id);
        registry.AddToClient(_client.Id, "sm-other");

        // A name the fast path cannot classify, so the answer has to come from a session.
        var refused = await Call(method, new { sessionId = stale, command = "some-unknown-tool-xyz --flag" });

        Assert.Equal(stale, refused.GetProperty("error").GetProperty("data").GetProperty("sessionManagerId").GetString());
        Assert.Equal("sm-other", Assert.Single(_managers.Keys));
    }

    [Fact]
    public async Task Resolve_NamingNoSession_IsAnsweredFromTheClientsDefaultOne()
    {
        var reply = await Call("ps.resolveCommand", new { command = "some-unknown-tool-xyz --flag" });

        Assert.True(reply.GetProperty("result").TryGetProperty("recommendPty", out _));
        Assert.Equal(_client.Id, Assert.Single(_managers.Keys));
    }

    [Fact]
    public async Task ADetachedManager_HasNoHolder_AndStaysUsable()
    {
        var manager = new SessionManagerInstance(HeldId, "another-window");
        _managers[HeldId] = manager;
        manager.MarkDisconnected();

        var set = await Call("ps.setEnvVar", new { sessionId = HeldId, name = "BEAGLE_PS_OWNER_TEST", value = "x" });

        Assert.True(set.GetProperty("result").GetProperty("success").GetBoolean());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }
}
