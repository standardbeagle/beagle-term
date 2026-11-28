using System.IO.Pipes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The reported failure, at the level it actually happened: one request that blocks inside its
/// handler must not stop the daemon serving anything else on the same connection.
///
/// <para>
/// This is not hypothetical and not every handler. <c>sm.exec</c> answers immediately and streams
/// its output, so a long COMMAND never blocked anything — but <c>acp.input</c>, <c>copilot.send</c>
/// and <c>ai.input</c> await the agent's whole turn inside dispatch. With the read loop awaiting
/// each dispatch in turn, an agent wedged on a rate-limited API therefore held the connection:
/// the user's next WSL tab sent <c>sm.connect</c>, the daemon never reached it, and it died on a
/// client deadline while the agent it was queued behind was visibly fine.
/// </para>
/// <para>
/// The blocking handler is simulated through <c>DispatchFaultHookForTest</c> rather than by
/// wedging a real agent, so the test pins the DISPATCH property — the thing that broke — without
/// depending on an agent that misbehaves on cue.
/// </para>
/// </summary>
public class BlockingRequestIsolationTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required BeagleTerm.SessionServer.SessionServer Server { get; init; }
        public required SessionBridge Bridge { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required IDisposable[] Disposables { get; init; }

        public static async Task<Harness> CreateAsync()
        {
            var serverToClientPipe = new AnonymousPipeServerStream(PipeDirection.Out);
            var serverToClientRead = new AnonymousPipeClientStream(
                PipeDirection.In, serverToClientPipe.ClientSafePipeHandle);
            var clientToServerPipe = new AnonymousPipeServerStream(PipeDirection.In);
            var clientToServerWrite = new AnonymousPipeClientStream(
                PipeDirection.Out, clientToServerPipe.ClientSafePipeHandle);

            var serverClient = new ServerClient(
                new StreamReader(clientToServerPipe),
                new StreamWriter(serverToClientPipe) { AutoFlush = true });

            var bridge = new SessionBridge(
                new StreamReader(serverToClientRead),
                new StreamWriter(clientToServerWrite) { AutoFlush = true },
                "in-process");
            bridge.StartReading();

            var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
            var cts = new CancellationTokenSource();
            _ = server.HandleStreamClientAsync(serverClient, cts.Token);

            var auth = await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
            Assert.False(auth.IsError, "in-process auth failed");

            return new Harness
            {
                Server = server,
                Bridge = bridge,
                Cts = cts,
                Disposables = [serverToClientPipe, serverToClientRead,
                               clientToServerPipe, clientToServerWrite],
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Cts.CancelAsync();
            Bridge.Dispose();
            await Server.DisposeAsync();
            foreach (var d in Disposables) { try { d.Dispose(); } catch { } }
            Cts.Dispose();
        }
    }

    [Fact]
    public async Task ABlockedHandlerDoesNotStallAnUnrelatedRequest()
    {
        await using var h = await Harness.CreateAsync();

        var blocking = new TaskCompletionSource();
        var blockedEntered = new TaskCompletionSource();

        // Stand in for an agent turn that never returns: it blocks INSIDE dispatch, exactly
        // where acp.input awaits the agent.
        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method == "acp.list")
            {
                blockedEntered.TrySetResult();
                await blocking.Task;
            }
        };

        var wedged = h.Bridge.SendRequestAsync("acp.list");
        await blockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The request a new tab makes. It must be served while the agent above is stuck.
        var health = h.Bridge.SendRequestAsync("health");
        var finished = await Task.WhenAny(health, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.True(finished == health,
            "a request behind a blocked handler was never served — the connection is "
            + "head-of-line blocked, which is what made a new tab hang behind a stuck agent");
        Assert.False((await health).IsError);

        blocking.SetResult();
        await wedged.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ABlockedHandlerStillBlocksItsOwnStream()
    {
        // The other half of the contract: concurrency must not have been bought by dropping
        // ordering. Two requests naming the SAME agent session stay serialized, so a
        // conversation cannot answer its second prompt before its first.
        await using var h = await Harness.CreateAsync();

        var blocking = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var secondEntered = false;

        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method != "acp.list") return;
            if (!entered.Task.IsCompleted)
            {
                entered.TrySetResult();
                await blocking.Task;
            }
            else
            {
                secondEntered = true;
            }
        };

        var first = h.Bridge.SendRequestAsync("acp.list", new { sessionId = "same-session" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = h.Bridge.SendRequestAsync("acp.list", new { sessionId = "same-session" });
        await Task.Delay(500);

        Assert.False(secondEntered,
            "two requests on one agent session must not overlap — ordering within a stream is "
            + "what keeps a conversation's prompts in sequence");

        blocking.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(secondEntered);
    }
}
