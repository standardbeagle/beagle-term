using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>$/cancelRequest</c>: a completion the user has typed past is abandoned on the daemon too.
///
/// <para>
/// <c>sm.getCompletions</c> shares its session's ordering chain with <c>sm.exec</c> and
/// <c>ps.resolveCommand</c>. The frontend aborted a superseded completion locally, but the daemon
/// still ran it — so a user who paused (a completion went out) and then pressed Enter had the
/// command's routing and exec queued behind a completion nobody would read.
/// </para>
/// </summary>
public class RequestCancellationTests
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
                Disposables = [serverToClientPipe, serverToClientRead, clientToServerPipe, clientToServerWrite],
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
    public async Task AnAbandonedCompletion_QueuedOnTheSessionChain_NeverRuns_AndTheRequestBehindItDoes()
    {
        await using var h = await Harness.CreateAsync();
        const string sm = "sm-cancel-queued";

        var dispatched = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource();
        var blockerEntered = new TaskCompletionSource();
        h.Server.DispatchFaultHookForTest = async request =>
        {
            dispatched.Enqueue(request.Method);
            if (request.Method == "sm.status")
            {
                blockerEntered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        };

        // Something ahead of the completion on the same session's chain (a slow read, a connect).
        var blocker = h.Bridge.SendRequestAsync("sm.status", new { sessionId = sm });
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var abandon = new CancellationTokenSource();
        var completion = h.Bridge.SendRequestAsync("sm.getCompletions",
            new { sessionManagerId = sm, input = "Get-Chi", cursorPosition = 7 }, abandon.Token);
        // Bridge writes are serialized in order, so once an unordered request sent after it has
        // been answered, the completion is on the daemon's queue (not merely in our writer).
        Assert.False((await h.Bridge.SendRequestAsync("health").WaitAsync(TimeSpan.FromSeconds(10))).IsError);
        // The user typed on: the completion is abandoned while still queued.
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(10)));
        // The bridge sends $/cancelRequest fire-and-forget, after the caller has already seen its
        // cancellation; released now, the blocker could finish before the daemon had read the
        // cancel, and the completion would run (harmless in the product, a failure here — once in
        // a gate run). The cancel took the write lock before the caller saw the throw, and the
        // daemon handles it inline on its read loop, so an answer to a request written after it
        // proves it was processed.
        Assert.False((await h.Bridge.SendRequestAsync("health").WaitAsync(TimeSpan.FromSeconds(10))).IsError);

        // The request the user actually wants, on the same chain.
        var next = h.Bridge.SendRequestAsync("sm.listProcesses", new { sessionId = sm });

        release.SetResult();
        await blocker.WaitAsync(TimeSpan.FromSeconds(10));
        await next.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain("sm.getCompletions", dispatched);
        // Skipped, not dropped from the chain: the request behind it still ran after the blocker.
        Assert.Equal(["sm.status", "sm.listProcesses"], dispatched.Where(m => m != "health").ToArray());
    }

    [Fact]
    public async Task ACancelForAMethodThatIsNotCancellable_ChangesNothing()
    {
        await using var h = await Harness.CreateAsync();
        const string sm = "sm-cancel-mutation";

        var dispatched = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource();
        var blockerEntered = new TaskCompletionSource();
        h.Server.DispatchFaultHookForTest = async request =>
        {
            dispatched.Enqueue(request.Method);
            if (request.Method == "sm.status")
            {
                blockerEntered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        };

        var blocker = h.Bridge.SendRequestAsync("sm.status", new { sessionId = sm });
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // A state change the client stops waiting for still happens: only reads are abandonable.
        using var abandon = new CancellationTokenSource();
        var clear = h.Bridge.SendRequestAsync("sm.clearHistory", new { sessionId = sm }, abandon.Token);
        Assert.False((await h.Bridge.SendRequestAsync("health").WaitAsync(TimeSpan.FromSeconds(10))).IsError);
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clear.WaitAsync(TimeSpan.FromSeconds(10)));

        var next = h.Bridge.SendRequestAsync("sm.listProcesses", new { sessionId = sm });
        release.SetResult();
        await next.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["sm.status", "sm.clearHistory", "sm.listProcesses"], dispatched.Where(m => m != "health").ToArray());
    }

    [Theory]
    [InlineData("sm.getCompletions", true)]
    [InlineData("ps.getCompletions", true)]
    [InlineData("sm.commandHelp", true)]
    [InlineData("sm.exec", false)]
    [InlineData("sm.clearHistory", false)]
    [InlineData("ps.resolveCommand", false)]
    public void OnlySideEffectFreeReadsAreCancellable(string method, bool cancellable)
    {
        var cancellations = new ClientRequestCancellations();
        var request = new JsonRpcRequest(7L, method, null);

        var cts = cancellations.Begin(request, CancellationToken.None);

        Assert.Equal(cancellable, cts is not null);
        var cancel = new JsonRpcRequest(null, ClientRequestCancellations.CancelMethod,
            JsonDocument.Parse("""{"id":7}""").RootElement);
        Assert.Equal(cancellable, cancellations.Cancel(cancel));
        if (cts is not null) Assert.True(cts.IsCancellationRequested);

        cancellations.End(request, cts);
        Assert.Equal(0, cancellations.Count);
        Assert.False(cancellations.Cancel(cancel), "a finished request's id names nothing");
    }

    [Fact]
    public void NumberAndStringIdsAreDistinct()
    {
        var cancellations = new ClientRequestCancellations();
        var cts = cancellations.Begin(new JsonRpcRequest(7L, "sm.getCompletions", null), CancellationToken.None)!;

        var asString = new JsonRpcRequest(null, ClientRequestCancellations.CancelMethod,
            JsonDocument.Parse("""{"id":"7"}""").RootElement);
        Assert.False(cancellations.Cancel(asString));
        Assert.False(cts.IsCancellationRequested);
    }
}
