using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>sm.resetForTests</c> ends the terminals no desktop records, which a browser test would otherwise find in its
/// dock, left there by the one before it. It ends EVERY terminal of the daemon, so what these pin first is who does
/// not have it: the instance a person works in answers that there is no such method, and the terminal runs on.
/// </summary>
[Collection("IntegrationServer")]
public sealed class ResetForTestsTests : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly SessionManagerRegistry _registry;
    private readonly List<ServerClient> _made = [];

    public ResetForTestsTests() => _registry = new SessionManagerRegistry(_managers, new(), new());

    public async ValueTask DisposeAsync()
    {
        foreach (var sm in _managers.Values) sm.Dispose();
        foreach (var client in _made) await client.DisposeAsync();
    }

    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [InlineData("demo")]
    [InlineData("work")]
    [InlineData("e2e-work")]
    public void AnInstanceAPersonWorksIn_DoesNotHaveTheMethod(string instance) =>
        Assert.DoesNotContain(SmRpcHandler.ResetForTestsMethod, new SmRpcHandler(_registry, instance: instance).RegisteredMethods);

    [Theory]
    [InlineData("e2e")]
    [InlineData("e2e-w1")]
    [InlineData("ci")]
    public void ATestInstance_HasTheMethod(string instance) =>
        Assert.Contains(SmRpcHandler.ResetForTestsMethod, new SmRpcHandler(_registry, instance: instance).RegisteredMethods);

    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [Trait("Category", "Integration")]
    public async Task OnAnInstanceAPersonWorksIn_TheCallIsRefused_AndTheTerminalLives(string instance)
    {
        var handler = new SmRpcHandler(_registry, instance: instance);
        var window = Client();
        var (_, pty) = await TerminalOf(handler, window, "tile");

        var reply = await Call(handler, window, SmRpcHandler.ResetForTestsMethod, new { });

        Assert.Equal(JsonRpcProtocol.MethodNotFound, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(pty.Killed);
        Assert.Single(_managers);
    }

    /// <summary>
    /// The window's own managers and one whose window has gone are ended with their terminals. One another client is
    /// connected to right now is that client's, as for every other stop.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnATestInstance_EveryTerminalEnds_ExceptOneAnotherLiveClientHolds()
    {
        var handler = new SmRpcHandler(_registry, instance: "e2e");
        var (window, other) = (Client(), Client());
        var (_, own) = await TerminalOf(handler, window, "own");
        var (goneManager, gone) = await TerminalOf(handler, Client(), "gone");
        _managers[goneManager].MarkDisconnected();
        var (heldManager, held) = await TerminalOf(handler, other, "held");

        var reply = (await Call(handler, window, SmRpcHandler.ResetForTestsMethod, new { })).GetProperty("result");

        Assert.True(own.Killed);
        Assert.True(gone.Killed);
        Assert.False(held.Killed);
        Assert.Equal([heldManager], _managers.Keys);
        Assert.Equal((2, 1, 0), (reply.GetProperty("stopped").GetInt32(), reply.GetProperty("kept").GetInt32(), reply.GetProperty("failed").GetInt32()));
    }

    /// <summary>One terminal that will not end is counted and stays listed; the others still end.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATerminalThatWillNotEnd_DoesNotKeepTheOthers()
    {
        var handler = new SmRpcHandler(_registry, instance: "ci");
        var window = Client();
        var (stuckManager, stuck) = await TerminalOf(handler, window, "stuck");
        stuck.FailKill = true;
        stuck.HasExited = false;
        var (_, other) = await TerminalOf(handler, window, "other");

        var reply = (await Call(handler, window, SmRpcHandler.ResetForTestsMethod, new { })).GetProperty("result");

        Assert.True(other.Killed);
        Assert.Equal([stuckManager], _managers.Keys);
        Assert.Equal((1, 0, 1), (reply.GetProperty("stopped").GetInt32(), reply.GetProperty("kept").GetInt32(), reply.GetProperty("failed").GetInt32()));
        stuck.FailKill = false;
        stuck.HasExited = true;
    }

    private readonly Dictionary<ServerClient, MemoryStream> _outputs = [];

    private ServerClient Client()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _outputs[client] = output;
        _made.Add(client);
        return client;
    }

    private async Task<(string ManagerId, StubPty Pty)> TerminalOf(SmRpcHandler handler, ServerClient client, string key)
    {
        var connected = await Call(handler, client, "sm.connect", new { connectionKind = "local", sessionKey = key });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var pty = new StubPty();
        var model = new ProcessModel { Id = "terminal-" + key, SessionManagerId = id, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow };
        var processes = (ConcurrentDictionary<string, ManagedProcess>)typeof(SessionManagerInstance)
            .GetField("_processes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_managers[id])!;
        processes[model.Id] = new ManagedProcess(model, pty, onExited: null);
        return (id, pty);
    }

    private async Task<JsonElement> Call(SmRpcHandler handler, ServerClient client, string method, object payload)
    {
        var output = _outputs[client];
        output.SetLength(0);
        await handler.HandleAsync(method, client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(frame => JsonDocument.Parse(frame).RootElement)
            .Last(frame => frame.TryGetProperty("result", out _) || frame.TryGetProperty("error", out _));
    }

    private sealed class StubPty : IPtyConnection
    {
        public bool Killed { get; private set; }
        public bool FailKill { get; set; }
        public bool HasExited { get; set; } = true;
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => HasExited;
        public void Kill()
        {
            if (FailKill) throw new IOException("Kill failed");
            Killed = true;
        }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
