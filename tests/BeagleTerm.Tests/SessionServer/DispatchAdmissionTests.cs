using System.IO.Pipes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

// Namespace follows the folder's convention (BlockingRequestIsolationTests et al):
// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Dispatch capacity at the level a client sees it: running out of room is an ANSWER to the one
/// request that did not fit, never a dropped connection. It used to be the latter — an admission
/// that waited 2s behind requests queued on one stuck stream threw out of the read loop, which
/// disconnected the client and released every session it held.
/// </summary>
public class DispatchAdmissionTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required BeagleTerm.SessionServer.SessionServer Server { get; init; }
        public required ServerClient ServerSide { get; init; }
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

            // Local mode with a nonzero port: auto-authenticated, and a private temp transcript
            // directory instead of the developer's real one.
            var server = new BeagleTerm.SessionServer.SessionServer(40000 + Random.Shared.Next(20000));
            var cts = new CancellationTokenSource();
            _ = server.HandleStreamClientAsync(serverClient, cts.Token);

            // Local mode authenticates on the first dispatch. Until then every request shares the
            // pre-auth ordering key, so a burst sent first would all queue behind one another.
            var first = await bridge.SendRequestAsync("health");
            Assert.False(first.IsError, "in-process daemon did not answer");

            return new Harness
            {
                Server = server,
                ServerSide = serverClient,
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
    public async Task FortyRequestsBehindAStuckStream_DoNotDisconnect_AndUnrelatedRequestsComplete()
    {
        await using var h = await Harness.CreateAsync();
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method == "acp.input")
            {
                entered.TrySetResult();
                await blocking.Task;
            }
        };

        // One conversation wedged in its turn, 40 more requests queued on the same stream.
        var queued = Enumerable.Range(0, 41)
            .Select(_ => h.Bridge.SendRequestAsync("acp.input", new { sessionId = "stuck", text = "x" }))
            .ToArray();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // More unrelated requests than the client has execution slots: none may be starved by
        // the queued ones, and the connection must survive.
        var health = Enumerable.Range(0, ClientDispatchScheduler.MaxOutstanding + 8)
            .Select(_ => h.Bridge.SendRequestAsync("health"))
            .ToArray();
        var replies = await Task.WhenAll(health).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(replies, r => Assert.False(r.IsError, r.Error?.Message));
        Assert.False(h.ServerSide.IsFaulted, "a backed-up stream must not drop the client");

        blocking.SetResult();
        var answered = await Task.WhenAll(queued).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(41, answered.Length); // every one answered (the handler's own error is fine)
        Assert.False(h.ServerSide.IsFaulted);
    }

    [Fact]
    public async Task AStreamPastItsQueueBound_GetsBusyErrors_EchoingIds_AndKeepsTheConnection()
    {
        await using var h = await Harness.CreateAsync();
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method == "acp.input")
            {
                entered.TrySetResult();
                await blocking.Task;
            }
        };

        const int extra = 20;
        var sent = Enumerable.Range(0, ClientDispatchScheduler.MaxPendingPerKey + extra)
            .Select(_ => h.Bridge.SendRequestAsync("acp.input", new { sessionId = "stuck", text = "x" }))
            .ToArray();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The refused ones are answered at once, while the stream is still wedged; the admitted
        // ones (the stuck head included) stay pending. Which requests are refused depends on the
        // order they reached the daemon, so count rather than index. The bridge matches replies by
        // id, so a busy reply that did not echo its id would never arrive at all.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (sent.Count(t => t.IsCompleted) < extra && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        await Task.Delay(100); // nothing further may complete while the stream is wedged
        var done = sent.Where(t => t.IsCompleted).ToArray();
        Assert.Equal(extra, done.Length);
        foreach (var t in done)
        {
            var r = await t;
            Assert.True(r.IsError);
            Assert.Equal(ClientDispatchScheduler.BusyMessage, r.Error!.Message);
        }

        var health = await h.Bridge.SendRequestAsync("health").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(health.IsError);
        Assert.False(h.ServerSide.IsFaulted);

        blocking.SetResult();
        await Task.WhenAll(sent).WaitAsync(TimeSpan.FromSeconds(30));
    }

    /**
     * A refused notification has no id, so an error REPLY would name nothing — it used to be
     * dropped silently, which is how a keystroke or a permission answer vanished. The daemon now
     * answers with a server.busy notification naming the dropped method, and the connection
     * stays up.
     */
    [Fact]
    public async Task ANotificationPastTheStreamQueueBound_IsAnsweredWithServerBusy_NotSilence()
    {
        await using var h = await Harness.CreateAsync();
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method == "acp.input")
            {
                entered.TrySetResult();
                await blocking.Task;
            }
        };

        var busy = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "server.busy")
                busy.TrySetResult(e.Params?.GetProperty("method").GetString() ?? "");
        };

        // One wedged turn, then a full stream-queue of notifications behind it; the extras push
        // past the bound so at least one is refused. Which one refuses is a race — immaterial.
        await h.Bridge.SendNotificationAsync("acp.input", new { sessionId = "stuck", text = "x" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < ClientDispatchScheduler.MaxPendingPerKey + 4; i++)
            await h.Bridge.SendNotificationAsync("acp.input", new { sessionId = "stuck", text = "x" });

        var dropped = await busy.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("acp.input", dropped);
        Assert.False(h.ServerSide.IsFaulted);

        blocking.SetResult();
    }

    /**
     * The GUI bridge is ONE client multiplexing every window, so its 32 execution slots can all
     * be held by slow requests (file.serve waiting on its byte budget, sm.stop, acp.create).
     * Keystrokes ride session.input/process.input notifications and bypass the slot wait
     * entirely: a notification answered "busy" had no reply channel and was dropped silently.
     */
    [Fact]
    public async Task TypingIsDeliveredWhileEveryExecutionSlotIsHeldBySlowRequests()
    {
        await using var h = await Harness.CreateAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slotsHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldCount = 0;
        h.Server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method == "file.read")
            {
                if (Interlocked.Increment(ref heldCount) == ClientDispatchScheduler.MaxOutstanding)
                    slotsHeld.TrySetResult();
                await release.Task;
            }
            else if (request.Method == "process.input")
            {
                typed.TrySetResult();
            }
        };

        var slow = Enumerable.Range(0, ClientDispatchScheduler.MaxOutstanding)
            .Select(i => h.Bridge.SendRequestAsync("file.read", new { path = $"/nope/{i}" }))
            .ToArray();
        await slotsHeld.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await h.Bridge.SendNotificationAsync("process.input", new { processId = "p1", data = "bHM=" });

        await typed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(h.ServerSide.IsFaulted);

        release.SetResult();
        await Task.WhenAll(slow).WaitAsync(TimeSpan.FromSeconds(20));
    }

    /**
     * A fast expand/collapse sends filetree.watch then filetree.unwatch back to back. Unordered,
     * the unwatch can run first (a no-op against nothing) and the watch then leaks its watcher
     * until the client disconnects, eating the 64-per-client cap. They share one ordering chain
     * per (session, path), so the unwatch always lands after its watch.
     */
    [Fact]
    public async Task WatchThenUnwatchBackToBack_LeavesNoWatcher()
    {
        await using var h = await Harness.CreateAsync();
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "wt-" + Guid.NewGuid().ToString("N")));
        try
        {
            var watch = h.Bridge.SendRequestAsync("filetree.watch", new { sessionId = "s1", path = dir.FullName });
            var unwatch = h.Bridge.SendRequestAsync("filetree.unwatch", new { sessionId = "s1", path = dir.FullName });
            var replies = await Task.WhenAll(watch, unwatch).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(replies, r => Assert.False(r.IsError, r.Error?.Message));

            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Bridge.NotificationReceived += (_, e) =>
            {
                if (e.Method == "filetree.event") fired.TrySetResult();
            };
            File.WriteAllText(Path.Combine(dir.FullName, "x.txt"), "1");
            Assert.NotSame(fired.Task, await Task.WhenAny(fired.Task, Task.Delay(TimeSpan.FromSeconds(2))));
        }
        finally { try { Directory.Delete(dir.FullName, true); } catch { } }
    }

    // ---- idle self-shutdown -------------------------------------------------------------

    [Fact]
    public async Task IdleShutdown_NeverFiresWhileADetachedPtySessionIsRunning()
    {
        var server = new BeagleTerm.SessionServer.SessionServer(40000 + Random.Shared.Next(20000));
        try
        {
            // The session exists before the watchdog is armed, so its own timer cannot fire first.
            var session = new ManagedSession("idle-pty", "t", "bash", "/tmp", new FakePty());
            server.AddSessionForTest(session);

            var fired = 0;
            // One tick: the window has always elapsed, so only live work can hold it off.
            server.EnableIdleShutdown(TimeSpan.FromTicks(1), () => Interlocked.Increment(ref fired));
            Assert.True(server.HasLiveDetachedWork(out var what));
            Assert.Contains("PTY", what);

            server.CheckIdleForTest();
            Assert.Equal(0, Volatile.Read(ref fired));

            // Once the work is gone, the orphan guard does its job again.
            session.Dispose();
            Assert.False(server.HasLiveDetachedWork(out _));
            server.CheckIdleForTest();
            Assert.True(Volatile.Read(ref fired) >= 1);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    private sealed class FakePty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067 // Never raised: the session is ended by Dispose in these tests.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
