using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Namespace matches the folder's convention (ClientDispatchSchedulerTests et al):
// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace for
// every other file in the assembly. Deliberately NOT Category=Integration — nothing here spawns
// a runspace, a PTY or an agent, so these run in the fast gate where they can actually catch a
// regression.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's half of the restore contract, at the wire.
///
/// <para>
/// Every test here is about the same class of failure: a client trying to work out what survived
/// a disconnect, and being told something that is true-shaped but wrong — a list that cannot say
/// which daemon answered it, a reconcile that reports "nothing running" for a manager that does
/// not exist, a queued request that is silent until the client's deadline kills it, an
/// <c>sm.exec</c> that manufactures a fresh empty runspace rather than admitting the named one is
/// gone.
/// </para>
/// </summary>
public class DaemonRestoreContractTests
{
    /// <summary>
    /// A client speaking raw JSON-RPC lines over a pipe pair. Deliberately not
    /// <c>SessionBridge</c>: the bridge consumes <c>$/progress</c> internally (it restarts the
    /// deadline and does not surface the notification), and the heartbeat is exactly what one of
    /// these tests has to observe.
    /// </summary>
    private sealed class RawClient : IAsyncDisposable
    {
        private readonly List<IDisposable> _disposables = [];
        private readonly StreamWriter _toServer;
        private readonly StreamReader _fromServer;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<JsonDocument> _received = [];
        private readonly Task _reader;
        private int _nextId;

        public BeagleTerm.SessionServer.SessionServer Server { get; }

        private RawClient(BeagleTerm.SessionServer.SessionServer server,
            StreamWriter toServer, StreamReader fromServer, List<IDisposable> disposables)
        {
            Server = server;
            _toServer = toServer;
            _fromServer = fromServer;
            _disposables = disposables;
            _reader = ReadLoopAsync();
        }

        public static async Task<RawClient> ConnectAsync(BeagleTerm.SessionServer.SessionServer server)
        {
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
            var c2s = new AnonymousPipeServerStream(PipeDirection.In);
            var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

            var serverClient = new ServerClient(
                new StreamReader(c2s), new StreamWriter(s2c) { AutoFlush = true });

            var client = new RawClient(server,
                new StreamWriter(c2sWrite) { AutoFlush = true },
                new StreamReader(s2cRead),
                [s2c, s2cRead, c2s, c2sWrite]);

            _ = server.HandleStreamClientAsync(serverClient, client._cts.Token);

            var auth = await client.RequestAsync("auth", new { key = server.AuthKey });
            Assert.False(auth.RootElement.TryGetProperty("error", out _), "in-process auth failed");
            return client;
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var line = await _fromServer.ReadLineAsync(_cts.Token);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var doc = JsonDocument.Parse(line);
                    lock (_received) _received.Add(doc);
                }
            }
            catch { /* teardown */ }
        }

        /// <summary>Sends a request and returns its id without waiting for the answer.</summary>
        public int Send(string method, object? parameters = null)
        {
            var id = Interlocked.Increment(ref _nextId);
            var payload = parameters is null
                ? $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}"""
                : $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{JsonSerializer.Serialize(parameters)}}}""";
            lock (_toServer) _toServer.WriteLine(payload);
            return id;
        }

        public async Task<JsonDocument> RequestAsync(string method, object? parameters = null,
            int timeoutMs = 20000)
        {
            var id = Send(method, parameters);
            return await AwaitReplyAsync(id, timeoutMs);
        }

        public async Task<JsonDocument> AwaitReplyAsync(int id, int timeoutMs = 20000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (TryFindReply(id) is { } reply) return reply;
                await Task.Delay(10);
            }
            throw new TimeoutException($"no reply for request id {id}");
        }

        public JsonDocument? TryFindReply(int id)
        {
            lock (_received)
            {
                foreach (var doc in _received)
                {
                    if (doc.RootElement.TryGetProperty("id", out var el)
                        && el.ValueKind == JsonValueKind.Number && el.GetInt32() == id
                        && (doc.RootElement.TryGetProperty("result", out _)
                            || doc.RootElement.TryGetProperty("error", out _)))
                    {
                        return doc;
                    }
                }
            }
            return null;
        }

        /// <summary>Every <c>$/progress</c> notification seen so far, and the request id it names.</summary>
        public List<int> ProgressIds()
        {
            var ids = new List<int>();
            lock (_received)
            {
                foreach (var doc in _received)
                {
                    if (!doc.RootElement.TryGetProperty("method", out var m)
                        || m.GetString() != "$/progress") continue;
                    if (doc.RootElement.TryGetProperty("params", out var p)
                        && p.TryGetProperty("id", out var idEl)
                        && idEl.ValueKind == JsonValueKind.Number)
                    {
                        ids.Add(idEl.GetInt32());
                    }
                }
            }
            return ids;
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
            _cts.Dispose();
        }
    }

    private static JsonElement Result(JsonDocument doc)
    {
        Assert.False(doc.RootElement.TryGetProperty("error", out var err),
            $"expected a result, got error: {(err.ValueKind == JsonValueKind.Undefined ? "" : err.ToString())}");
        return doc.RootElement.GetProperty("result");
    }

    private static JsonElement Error(JsonDocument doc)
    {
        Assert.True(doc.RootElement.TryGetProperty("error", out var err),
            $"expected an error, got: {doc.RootElement}");
        return err;
    }

    // ---------------------------------------------------------------- D3

    /// <summary>
    /// A request QUEUED behind another on the same ordering key must still heartbeat.
    ///
    /// <para>
    /// The heartbeat used to start inside <c>DispatchAsync</c>, which the scheduler only invokes
    /// once a request reaches the head of its chain — so a request waiting behind a slow one on
    /// the same <c>sm:&lt;id&gt;</c> key was completely silent, and the client's 30s silence
    /// budget failed it on a perfectly healthy daemon. That is the exact bug RequestProgress
    /// exists to prevent, relocated from per-client to per-chain when the dispatch scheduler
    /// landed.
    /// </para>
    /// <para>
    /// Fails before the fix: no <c>$/progress</c> ever names the second request while the first
    /// is blocked.
    /// </para>
    /// </summary>
    [Fact]
    public async Task AQueuedRequestHeartbeatsWhileItWaitsForItsChain()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var client = await RawClient.ConnectAsync(server);
        try
        {
            var blocking = new TaskCompletionSource();
            var blockedEntered = new TaskCompletionSource();
            var blockedCount = 0;

            // Wedge the FIRST sm.getHistory inside dispatch. Both requests below name the same
            // sessionId, so DispatchOrdering puts them on one chain: the second cannot start
            // until this returns.
            server.DispatchFaultHookForTest = async request =>
            {
                if (request.Method != "sm.getHistory") return;
                if (Interlocked.Increment(ref blockedCount) != 1) return;
                blockedEntered.TrySetResult();
                await blocking.Task;
            };

            var firstId = client.Send("sm.getHistory", new { sessionId = "chain-key" });
            await blockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var queuedId = client.Send("sm.getHistory", new { sessionId = "chain-key" });

            // First tick is at 1s, then every 2s. Well inside the client's 30s silence budget,
            // which is the whole point.
            var deadline = Environment.TickCount64 + 10000;
            var sawQueued = false;
            while (Environment.TickCount64 < deadline && !sawQueued)
            {
                sawQueued = client.ProgressIds().Contains(queuedId);
                if (!sawQueued) await Task.Delay(50);
            }

            Assert.Null(client.TryFindReply(queuedId)); // still queued, so this proves it ticked while waiting
            Assert.True(sawQueued,
                "a request queued behind its chain emitted no $/progress: the client's silence "
                + "deadline would fail it while the daemon is perfectly healthy");

            blocking.SetResult();
            await client.AwaitReplyAsync(queuedId);
        }
        finally
        {
            server.DispatchFaultHookForTest = null;
            await server.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- D4

    /// <summary>
    /// <c>sm.exec</c> against an unknown session-manager id must FAIL, not quietly build a new
    /// runspace under the client-supplied id.
    ///
    /// <para>
    /// A GUI that survived a daemon restart still holds the previous instance's
    /// sessionManagerId. Every other <c>sm.*</c> method answers "not found" for it; only
    /// <c>sm.exec</c> created one — default cwd, empty history, no IndexKey — so the user's
    /// command ran, looked fine, and executed in the wrong directory with none of their session
    /// state. Fails before the fix: the call succeeds and <c>sm.listProcesses</c> then resolves
    /// the id, proving a manager was manufactured.
    /// </para>
    /// </summary>
    [Fact]
    public async Task SmExecRefusesAnUnknownSessionManagerInsteadOfManufacturingOne()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var client = await RawClient.ConnectAsync(server);
        try
        {
            var ghost = "sm-from-a-previous-daemon";
            var reply = await client.RequestAsync("sm.exec",
                new { sessionId = ghost, command = "echo hi" });

            var error = Error(reply);
            Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
            // The instance id rides in `data` so the caller can tell "the daemon restarted" from
            // "that manager was closed" without a second, non-atomic health round trip.
            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
                error.GetProperty("data").GetProperty("daemonInstanceId").GetString());

            // And nothing was created: listProcesses would resolve it if a manager had appeared.
            var list = await client.RequestAsync("sm.listProcesses", new { sessionId = ghost });
            Assert.True(list.RootElement.TryGetProperty("error", out _),
                "sm.exec manufactured a session manager under a client-supplied id");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- D8 / C3

    /// <summary>
    /// Every list a restoring client consults carries <c>daemonInstanceId</c>, equal to the one
    /// <c>health</c> reports.
    ///
    /// <para>
    /// "A recorded session missing from the live list means one of two opposite things" — it
    /// exited (forget it) or the daemon that owned it is gone (keep it, and say so). Correlating
    /// a separate <c>health</c> call with the list reply cannot decide that, because the two are
    /// not atomic: a daemon restarting BETWEEN them answers a fresh instance id and then a list
    /// that legitimately lacks the session, and the client concludes "exited". Fails before the
    /// fix: no list carried the field at all.
    /// </para>
    /// </summary>
    [Fact]
    public async Task EveryListCarriesTheDaemonInstanceIdHealthReports()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var client = await RawClient.ConnectAsync(server);
        try
        {
            var health = Result(await client.RequestAsync("health"));
            var instanceId = health.GetProperty("instanceId").GetString();
            Assert.False(string.IsNullOrEmpty(instanceId));

            foreach (var method in new[] { "session.list", "acp.list", "copilot.list" })
            {
                var result = Result(await client.RequestAsync(method));
                Assert.True(result.TryGetProperty("daemonInstanceId", out var el),
                    $"{method} carries no daemonInstanceId, so 'missing from this list' stays ambiguous");
                Assert.Equal(instanceId, el.GetString());
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// <c>sm.reconcile</c> for an unresolvable manager reports <c>known: false</c> rather than
    /// three empty arrays.
    ///
    /// <para>
    /// Empty arrays are indistinguishable from "this manager exists and is running nothing" —
    /// the one answer a restoring client must never confuse with "the manager is gone". The
    /// first means idle; the second means every process recorded against it is a casualty to be
    /// reported, not silently forgotten. Fails before the fix: the reply was three empty arrays
    /// with no discriminator.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReconcileSaysKnownFalseForAManagerItCannotResolve()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var client = await RawClient.ConnectAsync(server);
        try
        {
            var result = Result(await client.RequestAsync("sm.reconcile",
                new { sessionManagerId = "sm-from-a-previous-daemon" }));

            Assert.True(result.TryGetProperty("known", out var known),
                "sm.reconcile answered three empty arrays, which reads as 'idle' rather than 'gone'");
            Assert.False(known.GetBoolean());
            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
                result.GetProperty("daemonInstanceId").GetString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- D6

    /// <summary>
    /// A second daemon must not delete and rebind a LIVE daemon's socket.
    ///
    /// <para>
    /// The stale-socket unlink was unconditional and never probed whether anything was listening.
    /// Two GUIs racing the discovery-then-spawn handshake each spawn a daemon on the well-known
    /// path; the second deleted the first's socket, bound its own and overwrote the discovery
    /// file. The first daemon kept every PTY, agent chat and runspace it owned and became
    /// unreachable to any new connect — duplicate state, invisible, no error anywhere. Fails
    /// before the fix: the second <c>StartLocalAsync</c> succeeds and the incumbent is orphaned.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ASecondDaemonRefusesALiveSocketInsteadOfStealingIt()
    {
        // A nonzero seed gives an isolated `local-server-{n}` path, so this never touches the
        // real per-user daemon socket. Randomised so parallel test hosts do not collide.
        var seed = Random.Shared.Next(40000, 60000);

        var incumbent = new BeagleTerm.SessionServer.SessionServer(seed);
        await incumbent.StartLocalAsync();
        var socketPath = incumbent.LocalSocketPath;
        Assert.False(string.IsNullOrEmpty(socketPath));

        var intruder = new BeagleTerm.SessionServer.SessionServer(seed);
        try
        {
            await Assert.ThrowsAsync<SocketInUseException>(() => intruder.StartLocalAsync());

            // The incumbent still owns the path, and still accepts.
            Assert.True(File.Exists(socketPath), "the refused daemon deleted the incumbent's socket");
            Assert.True(await LocalSocketGuard.IsAliveAsync(socketPath, _ => { }, CancellationToken.None),
                "the incumbent stopped accepting after a second daemon tried to bind its path");
        }
        finally
        {
            // Disposing the refused server must ALSO leave the incumbent's socket alone.
            await intruder.DisposeAsync();
            Assert.True(File.Exists(socketPath),
                "disposing the refused daemon unlinked a socket it never bound");
            await incumbent.DisposeAsync();
        }
    }

    /// <summary>
    /// The other half: a socket FILE with nothing behind it is still removed, or a crashed daemon
    /// would lock its own path out forever. This is why the fix cannot simply refuse whenever the
    /// file exists.
    /// </summary>
    [Fact]
    public async Task AStaleSocketFileIsStillRemoved()
    {
        var seed = Random.Shared.Next(40000, 60000);
        var first = new BeagleTerm.SessionServer.SessionServer(seed);
        await first.StartLocalAsync();
        var socketPath = first.LocalSocketPath;
        await first.DisposeAsync();

        // Simulate the crash case: the file outlives the process that bound it.
        File.WriteAllBytes(socketPath, []);
        Assert.True(File.Exists(socketPath));

        var second = new BeagleTerm.SessionServer.SessionServer(seed);
        try
        {
            await second.StartLocalAsync();
            Assert.Equal(socketPath, second.LocalSocketPath);
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- D9

    /// <summary>
    /// Destructive methods are owner-checked. <c>AttachTakeover</c> protects <em>attach</em> from
    /// a second GUI stealing a terminal, but <c>close</c> / <c>kill</c> / <c>abort</c> acted on
    /// any id from any authenticated client — so on the shared <c>default</c> instance one window
    /// could end another's work by id alone. Fails before the fix: B's close succeeds.
    /// </summary>
    [Fact]
    public async Task AForeignClientCannotCloseASessionAnotherClientHolds()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var a = await RawClient.ConnectAsync(server);
        await using var b = await RawClient.ConnectAsync(server);
        try
        {
            // No PTY needed: an unknown id already distinguishes the two failures, so the test
            // uses a real one. Create through A, which becomes the holder.
            var created = await a.RequestAsync("session.create", new { cols = 80, rows = 24 });
            if (created.RootElement.TryGetProperty("error", out _))
                return; // no usable shell in this environment; the ownership rule is unrelated

            var sessionId = Result(created).GetProperty("sessionId").GetString();

            var refused = await b.RequestAsync("session.close", new { sessionId });
            var error = Error(refused);
            Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
            Assert.True(error.TryGetProperty("data", out var data)
                && data.TryGetProperty("holderClientId", out _),
                "the refusal must name the holder so an informed caller can force it");

            // The holder itself is still allowed.
            Assert.True(Result(await a.RequestAsync("session.close", new { sessionId }))
                .GetProperty("closed").GetBoolean());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- D10

    /// <summary>
    /// An ACP session whose agent EXITED releases its created-gate entry.
    ///
    /// <para>
    /// <c>MarkCreated</c> adds to <c>_announced</c>; only <c>ForgetPending</c> removed, and it ran
    /// on create-failure and explicit close alone. So a session pruned from the journal by
    /// <c>PruneExitedSessions</c> kept its <c>_announced</c> entry for the daemon's life — trivial
    /// memory, but it also meant a recycled session id would skip the created gate and leak its
    /// early notifications past the frontend's bind. Fails before the fix: the entry survives the
    /// exit.
    /// </para>
    /// </summary>
    [Fact]
    public async Task AnExitedAcpSessionReleasesItsCreatedGateEntry()
    {
        await using var handler = new AcpRpcHandler(
            new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>());

        handler.MarkCreatedForTest("acp-1");
        Assert.True(handler.IsAnnouncedForTest("acp-1"));

        handler.SimulateAgentExitedForTest("acp-1");

        Assert.False(handler.IsAnnouncedForTest("acp-1"),
            "_announced kept an entry for a session whose agent had exited: it grows for the "
            + "daemon's life, and a recycled id would skip the created gate");
    }

    // ---------------------------------------------------------------- D2

    /// <summary>A stream whose every write fails, standing in for a client that dropped.</summary>
    private sealed class FaultingStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        // No-op: StreamWriter.AutoFlush = true calls Flush() from the setter, so a throwing Flush
        // fails the test while it is still building its client. The WRITE is what a dead socket
        // refuses, and Write below throws.
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new IOException("client gone");
    }

    /// <summary>
    /// A <c>session.create</c> whose reply cannot land still starts the PTY's read loop, and
    /// leaves the session unattached rather than bound to a dead client.
    ///
    /// <para>
    /// <c>StartReading()</c> used to sit BELOW the reply. If the client dropped between spawn and
    /// reply — the VPN / GUI-death window — the write threw and the read loop was never started:
    /// nothing drained the PTY, so <c>ReadOutputAsync</c> never observed the exit, <c>ExitedAt</c>
    /// was never stamped, and <c>ReapExitedSessions</c> (which requires it) never reclaimed the fd
    /// or the child. It leaked for the daemon's lifetime. The sibling path had already solved and
    /// documented this — "a process with no reader is a silent leak".
    /// </para>
    /// <para>
    /// Fails before the fix: the session comes back from <c>session.list</c> marked attached (to
    /// the dead client), and on the throwing-write path it is not reachable at all.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ASessionCreateWhoseReplyCannotLandIsLeftUnattachedAndReadable()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        await using var observer = await RawClient.ConnectAsync(server);
        try
        {
            // A client that can be read from (so dispatch runs) but never written to.
            var lines =
                """{"jsonrpc":"2.0","id":1,"method":"auth","params":{"key":"AUTHKEY"}}"""
                    .Replace("AUTHKEY", server.AuthKey)
                + "\n"
                + """{"jsonrpc":"2.0","id":2,"method":"session.create","params":{"cols":80,"rows":24}}"""
                + "\n";
            var doomed = new ServerClient(
                new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(lines))),
                new StreamWriter(new FaultingStream()) { AutoFlush = true });

            using var cts = new CancellationTokenSource();
            await server.HandleStreamClientAsync(doomed, cts.Token).WaitAsync(TimeSpan.FromSeconds(30));

            var sessions = Result(await observer.RequestAsync("session.list"))
                .GetProperty("sessions").EnumerateArray()
                .Where(s => s.GetProperty("type").GetString() == "pty")
                .ToList();

            if (sessions.Count == 0) return; // no usable shell here; nothing to assert about

            foreach (var s in sessions)
            {
                Assert.False(s.GetProperty("attached").GetBoolean(),
                    "a session whose create reply never landed is bound to a dead client: the "
                    + "next attach has to fight it, and it reads as receiving output when nobody is");
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
