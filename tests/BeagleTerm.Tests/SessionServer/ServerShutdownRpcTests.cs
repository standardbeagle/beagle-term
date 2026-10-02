using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.ServerShutdown;

/// <summary>
/// The graceful stop, from the daemon's side.
///
/// <para>
/// Before this RPC existed the only way to stop a daemon from outside was
/// <c>Process.Kill(entireProcessTree)</c>: <c>SaveState</c> never ran (it hangs off SIGTERM/SIGINT
/// and dispose, neither of which a kill reaches — and Windows, where the local daemon mostly runs,
/// has no SIGTERM at all), and a GUI still attached found out only when its socket died. These
/// lock down the three things a caller depends on: an acknowledgement it can distinguish from
/// "I cannot stop", a notification to everyone else naming the instance that is going, and state
/// saved before the run loop ends.
/// </para>
/// <para>
/// <b>Nothing here may outlive its own test method.</b> The reply is written BEFORE the teardown
/// (deliberately — see the handler), so the shutdown hook, the broadcast and <c>SaveState</c> are
/// all still running when the reply lands. A test that asserted on the reply and returned left
/// that tail executing during the NEXT test in this serialized collection, beside sibling servers
/// binding the shared socket path — and read the hook's variable before it was set, which is how
/// the reason came back null. Every test therefore waits on the hook itself, and the harness
/// drains each client's read loop before disposing the server.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ServerShutdownRpcTests
{
    /// <summary>
    /// A real <see cref="BeagleTerm.SessionServer.SessionServer"/> with pipe-backed clients — no
    /// listener, no bound socket, nothing on disk that a sibling server in this collection could
    /// observe. Disposal drains the client read loops before the server goes, so no background
    /// task survives the test that started it.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<PipeClient> _clients = [];

        public BeagleTerm.SessionServer.SessionServer Server { get; } = new();

        /// <summary>Completes with the reason the shutdown hook was invoked with.</summary>
        public TaskCompletionSource<string> HookFired { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EnableShutdownHook() =>
            Server.EnableRemoteShutdown(reason => HookFired.TrySetResult(reason));

        /// <summary>Attaches and authenticates one client.</summary>
        public async Task<PipeClient> ConnectAsync()
        {
            var client = new PipeClient(Server, _cts.Token);
            _clients.Add(client);
            await client.RequestAsync(1, "auth", new { key = Server.AuthKey });
            return client;
        }

        /// <summary>The hook, with a diagnostic budget rather than a hang.</summary>
        public Task<string> WaitForHookAsync() =>
            HookFired.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();

            // Close the pipes first: that is what unblocks each read loop so its task can finish.
            foreach (var client in _clients) client.Dispose();
            foreach (var client in _clients)
            {
                try { await client.Served.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            await Server.DisposeAsync();
            _cts.Dispose();
        }
    }

    private sealed class PipeClient : IDisposable
    {
        private readonly AnonymousPipeServerStream _toClient;
        private readonly AnonymousPipeClientStream _toClientRead;
        private readonly AnonymousPipeServerStream _fromClient;
        private readonly AnonymousPipeClientStream _fromClientWrite;

        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        /// <summary>The server's read loop for this client. Awaited on teardown, never abandoned.</summary>
        public Task Served { get; }

        public PipeClient(BeagleTerm.SessionServer.SessionServer server, CancellationToken ct)
        {
            _toClient = new AnonymousPipeServerStream(PipeDirection.Out);
            _toClientRead = new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle);
            _fromClient = new AnonymousPipeServerStream(PipeDirection.In);
            _fromClientWrite = new AnonymousPipeClientStream(PipeDirection.Out, _fromClient.ClientSafePipeHandle);

            var serverClient = new BeagleTerm.SessionServer.ServerClient(
                new StreamReader(_fromClient),
                new StreamWriter(_toClient) { AutoFlush = true });

            _reader = new StreamReader(_toClientRead);
            _writer = new StreamWriter(_fromClientWrite) { AutoFlush = true };
            Served = server.HandleStreamClientAsync(serverClient, ct);
        }

        public async Task<JsonElement> RequestAsync(int id, string method, object? parameters = null)
        {
            await _writer.WriteLineAsync(parameters is null
                ? JsonRpcProtocol.SerializeRequest(id, method)
                : JsonRpcProtocol.SerializeRequest(id, method, parameters));

            return JsonDocument.Parse(await ReadLineAsync()).RootElement;
        }

        /// <summary>
        /// The next line that is not a <c>$/progress</c> heartbeat. The server emits one after a
        /// request has been outstanding for 1s (see RequestProgress), so on a loaded machine a
        /// heartbeat can legitimately arrive ahead of the response or notification a test is
        /// waiting for. Heartbeats are not what these tests assert on.
        /// </summary>
        public async Task<string> ReadLineAsync()
        {
            while (true)
            {
                var line = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.NotNull(line);
                using var doc = JsonDocument.Parse(line!);
                if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == "$/progress")
                    continue;
                return line!;
            }
        }

        public void Dispose()
        {
            try { _writer.Dispose(); } catch { }
            try { _reader.Dispose(); } catch { }
            try { _fromClientWrite.Dispose(); } catch { }
            try { _toClientRead.Dispose(); } catch { }
            try { _fromClient.Dispose(); } catch { }
            try { _toClient.Dispose(); } catch { }
        }
    }

    [Fact]
    public async Task ServerShutdown_AcksAndEndsTheRunLoop()
    {
        await using var harness = new Harness();
        harness.EnableShutdownHook();

        var client = await harness.ConnectAsync();

        var result = (await client.RequestAsync(2, "server.shutdown", new { reason = "--stop-local" }))
            .GetProperty("result");

        Assert.True(result.GetProperty("stopping").GetBoolean());
        // The instance id is what lets the caller (and any other client) say WHICH daemon went.
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            result.GetProperty("instanceId").GetString());

        // The reason has to survive the trip — the daemon log names who stopped it. Awaited, not
        // read: the ack is written before the hook runs.
        Assert.Equal("--stop-local", await harness.WaitForHookAsync());
    }

    /// <summary>
    /// The reply has to come before the teardown, and the caller has to be able to tell a daemon
    /// that WILL stop from one that cannot: a false ack would leave a live daemon behind while
    /// <c>--stop-local</c> reported it stopped, and the kill fallback would never run.
    /// </summary>
    [Fact]
    public async Task ServerShutdown_ReportsNotStoppingWhenTheHostHasNoRunLoop()
    {
        await using var harness = new Harness();   // no hook registered

        var client = await harness.ConnectAsync();

        var response = await client.RequestAsync(2, "server.shutdown", new { reason = "test" });

        Assert.False(response.GetProperty("result").GetProperty("stopping").GetBoolean());
        Assert.False(harness.HookFired.Task.IsCompleted);
    }

    /// <summary>
    /// The attached GUI must hear about the stop from the daemon, not from a socket that goes
    /// quiet. A dropped connection is indistinguishable from a crash, and that ambiguity is what
    /// made a stop look like an interruption.
    /// </summary>
    [Fact]
    public async Task ServerShutdown_NotifiesEveryAttachedClient()
    {
        await using var harness = new Harness();
        harness.EnableShutdownHook();

        var stopper = await harness.ConnectAsync();
        var observer = await harness.ConnectAsync();

        await stopper.RequestAsync(2, "server.shutdown", new { reason = "install" });

        var notification = JsonDocument.Parse(await observer.ReadLineAsync()).RootElement;

        Assert.Equal("server.shuttingDown", notification.GetProperty("method").GetString());
        var payload = notification.GetProperty("params");
        Assert.Equal("install", payload.GetProperty("reason").GetString());
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            payload.GetProperty("instanceId").GetString());

        // Let the tail (SaveState + hook) finish inside this test rather than during the next one.
        await harness.WaitForHookAsync();
    }
}
