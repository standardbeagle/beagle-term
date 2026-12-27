using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Serializes every class that drives <c>PtySession.TransportOverrideForTest</c>.
///
/// <para>That seam is a STATIC field, and xUnit runs test classes in parallel, so two of these
/// classes running at once hand each other's sessions the wrong transport — a session then gets a
/// fake it was not written against and reports a state nobody asked for. It was already latent
/// across the three existing classes; adding a fourth is what made it show, as a
/// <c>Detach_KeepsSessionAlive</c> that fails only in company. One collection, so they queue.</para>
/// </summary>
[CollectionDefinition(Name)]
public sealed class PtyTransportOverrideCollection
{
    public const string Name = "PtySession.TransportOverrideForTest";
}

/// <summary>
/// `pty:reattach` — the way BACK from an unverified pane.
///
/// <para>`pty:unverified` froze the pane and offered Retry, but Retry could only send
/// `pty:foreground`, which resolves an already-live session and cannot make a transport re-run its
/// attach. The two states the freeze exists for — reconnect exhausted, and an attach the daemon
/// refused — are exactly the two where no further `BridgeReconnected` will ever arrive, so the
/// automatic path is done and the pane was frozen forever. These tests pin the manual path: it
/// really re-attaches, it subscribes the bridge exactly once however many times it runs, and a
/// refusal still reports UNVERIFIED — never an exit, which would delete the session record.</para>
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public sealed class PtyReattachTests : IDisposable
{
    private static readonly TransportConfig AnyConfig =
        new WorkspaceTransportConfig { Hostname = "test", Username = "u", Port = 22 };

    private const string ConnectionKey = "u@test:22";

    public void Dispose() => PtySession.TransportOverrideForTest = null;

    // ---------------------------------------------------------------- transport level

    private sealed class ReattachBridge : ISessionBridge
    {
        public string Host => "fake";
        public string? ClientId { get; set; } = "client-old";

        /// <summary>Set to answer <c>session.attach</c> with an error reply.</summary>
        public string? AttachError { get; set; }

        /// <summary>Set to answer <c>session.attach</c> with a session whose program has ended.</summary>
        public int? EndedWith { get; set; }

        /// <summary>Params of the last <c>session.attach</c>, so `takeover` can be asserted.</summary>
        public IReadOnlyDictionary<string, object?>? LastAttachParams { get; private set; }

        public int AttachCount;

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        /// <summary>Total live handlers across both events — one each is correct after any attach.</summary>
        public int SubscriberCount =>
            (NotificationReceived?.GetInvocationList().Length ?? 0)
            + (Disconnected?.GetInvocationList().Length ?? 0);

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            if (method == "session.attach")
            {
                Interlocked.Increment(ref AttachCount);
                LastAttachParams = @params as IReadOnlyDictionary<string, object?>
                    ?? (@params as Dictionary<string, object?>);
                if (AttachError is { } error)
                    return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32000, error)));
            }

            using var doc = JsonDocument.Parse(method == "session.attach" && EndedWith is { } exitCode
                ? $"{{\"sessionId\":\"s1\",\"pid\":5,\"alive\":false,\"exitCode\":{exitCode}}}"
                : "{\"sessionId\":\"s1\",\"pid\":5,\"alive\":true}");
            return Task.FromResult(new JsonRpcResponse(1L, doc.RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void RaiseDisconnected()
            => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("link down"));

        public void RaiseOutput(string sessionId, string text)
        {
            var json = JsonSerializer.Serialize(new
            {
                sessionId,
                data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            });
            using var doc = JsonDocument.Parse(json);
            NotificationReceived?.Invoke(this,
                new WorkspaceNotificationEventArgs("output", doc.RootElement.Clone()));
        }

        public void Dispose() { }
    }

    private sealed class ReattachManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        public void RaiseReconnectFailed(string key)
            => BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, new IOException("gave up")));

        public void RaiseReconnected(string key)
            => BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(key, bridge));
    }

    /// <summary>Drives a live transport into the exhausted-reconnect state the freeze reports.</summary>
    private static async Task<(WorkspacePtyTransport transport, ReattachBridge bridge, ReattachManager manager,
        List<string> unverified)> ExhaustedAsync()
    {
        var bridge = new ReattachBridge();
        var manager = new ReattachManager(bridge);
        var transport = new WorkspacePtyTransport(manager, AnyConfig);
        var unverified = new List<string>();
        transport.SessionUnverified += (_, e) => unverified.Add(e.Reason);

        await transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 });

        bridge.RaiseDisconnected();      // captures _lostClientId, drops the bridge
        manager.RaiseReconnectFailed(ConnectionKey);  // FinalizeDisconnect -> SessionUnverified

        Assert.Single(unverified);
        return (transport, bridge, manager, unverified);
    }

    /// <summary>A terminal the window attached to by its id on the host (`workspace:attach`, the attach dialog).</summary>
    private static async Task<(PtySession session, ReattachBridge bridge, ReattachManager manager,
        ConcurrentQueue<int?> exits, SemaphoreSlim output)> AttachedAsync(int? endedWith = null)
    {
        var bridge = new ReattachBridge { EndedWith = endedWith };
        var manager = new ReattachManager(bridge);
        PtySession.TransportOverrideForTest = config => new WorkspacePtyTransport(manager, config);
        var session = new PtySession("attached-1");
        var exits = new ConcurrentQueue<int?>();
        var output = new SemaphoreSlim(0);
        session.Exited += (_, e) => exits.Enqueue(e.ExitCode);
        session.OutputReceived += (_, _) => output.Release();
        await session.StartAttachedAsync(AnyConfig, "s1", 80, 24);
        return (session, bridge, manager, exits, output);
    }

    [Fact]
    public async Task AttachedTerminal_WhoseConnectionCameBack_ReadsOn()
    {
        var (session, bridge, manager, exits, output) = await AttachedAsync();
        using var _ = session;

        bridge.RaiseDisconnected();
        // The reader was stopped a second after the drop, however soon the connection was back.
        await Task.WhenAny(session.ReadLoopTask!, Task.Delay(TimeSpan.FromSeconds(1.5)));
        Assert.False(session.ReadLoopTask!.IsCompleted, "nothing reads the terminal any more");

        manager.RaiseReconnected(ConnectionKey);
        bridge.RaiseOutput("s1", "back again");

        Assert.True(await output.WaitAsync(TestTimeouts.Hang), "output after the reconnect did not arrive");
        Assert.True(session.IsRunning);
        Assert.Empty(exits);
    }

    [Fact]
    public async Task AttachedTerminal_WhoseConnectionDidNotComeBack_IsUnverified_AndItsReaderStops()
    {
        var (session, bridge, manager, exits, _) = await AttachedAsync();
        using var _1 = session;
        var unverified = new ConcurrentQueue<string>();
        session.Unverified += (_, e) => unverified.Enqueue(e.Reason);

        bridge.RaiseDisconnected();
        manager.RaiseReconnectFailed(ConnectionKey);

        await session.ReadLoopTask!.WaitAsync(TestTimeouts.Hang);
        Assert.Single(unverified);
        Assert.Empty(exits);
    }

    [Fact]
    public async Task ATerminalWhoseProgramHadEnded_SaysSo_WhenItIsAttached()
    {
        var (session, _, _, exits, _) = await AttachedAsync(endedWith: 3);
        using var _1 = session;

        await session.ReadLoopTask!.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new int?[] { 3 }, exits);
        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task TryReattach_AfterReconnectExhausted_ReattachesAndSubscribesTheBridgeOnce()
    {
        var (transport, bridge, _, unverified) = await ExhaustedAsync();

        Assert.True(await transport.TryReattachAsync(CancellationToken.None));

        // Exactly one NotificationReceived + one Disconnected. A bare `+=` here would double every
        // output notification for the rest of the session — the bridge is the SAME object the
        // transport was already on, which is the ordinary case when a link recovers.
        Assert.Equal(2, bridge.SubscriberCount);

        // The lost holder is named, so the daemon displaces that client and no other.
        Assert.Equal("client-old", Assert.Contains("takeover", bridge.LastAttachParams!));

        // A second Retry must not accumulate subscriptions either.
        Assert.True(await transport.TryReattachAsync(CancellationToken.None));
        Assert.Equal(2, bridge.SubscriberCount);

        // No new unverified report: this succeeded.
        Assert.Single(unverified);

        // ...and bytes reach the reader again. FinalizeDisconnect completed the output pipe, and a
        // completed PipeWriter is completed forever — an attach that does not reopen it "succeeds"
        // into permanent silence.
        bridge.RaiseOutput("s1", "hello");
        var buffer = new byte[16];
        using var cts = TestTimeouts.HangToken();
        var read = await transport.ReaderStream.ReadAsync(buffer, cts.Token);
        Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, read));

        transport.Dispose();
    }

    [Fact]
    public async Task TryReattach_WhenTheDaemonRefuses_ReportsUnverifiedAgain_NeverAnExit()
    {
        var (transport, bridge, _, unverified) = await ExhaustedAsync();
        var exits = 0;
        transport.ProcessExited += (_, _) => Interlocked.Increment(ref exits);

        bridge.AttachError = "session is held by another client";

        Assert.False(await transport.TryReattachAsync(CancellationToken.None));

        // A refusal is not a death. It reports unverified a second time, with the new reason.
        Assert.Equal(2, unverified.Count);
        Assert.Contains("re-attach", unverified[1]);
        Assert.Equal(0, exits);

        // The refused bridge is left with no handlers of ours.
        Assert.Equal(0, bridge.SubscriberCount);

        transport.Dispose();
    }

    // ---------------------------------------------------------------- handler level

    /// <summary>PTY transport whose re-attach outcome the test dictates.</summary>
    private sealed class ScriptedTransport(bool reattachSucceeds) : IPtyTransport, ISessionVerifyingTransport
    {
        private readonly BlockingReaderStream _reader = new();
        public int ReattachCalls;

        public int Pid => 4242;
        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public string TransportKind => "workspace";
        public string Host => "test";

        public event EventHandler<int>? ProcessExited;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public event EventHandler<TransportDisconnectedEventArgs>? SessionUnverified;

        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => true;

        public Task<bool> TryReattachAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref ReattachCalls);
            if (reattachSucceeds) return Task.FromResult(true);

            // Exactly what the real transport does on a refusal: unverified again, never an exit.
            SessionUnverified?.Invoke(this,
                new TransportDisconnectedEventArgs("Could not re-attach to the session after reconnect"));
            return Task.FromResult(false);
        }

        public void RaiseUnverified(string reason)
            => SessionUnverified?.Invoke(this, new TransportDisconnectedEventArgs(reason));

        /// <summary>Silences the unused-event warnings for events this fake never raises itself.</summary>
        public void Touch()
        {
            ProcessExited?.Invoke(this, 0);
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }

        public void Dispose() => _reader.Dispose();

        private sealed class BlockingReaderStream : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    private static (Dictionary<string, Func<JsonElement, Task>> routes, RecordingTransport wire)
        BuildHandler(PtySessionManager sessions)
    {
        var wire = new RecordingTransport();
        var sender = new MessageSender(wire,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // The context manager is untouched by pty:reattach — the session is resolved from the
        // PtySessionManager and the re-attach is the transport's own.
        var handler = new ConnectionHandler(sender, null!, sessions);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        return (routes, wire);
    }

    private static JsonElement Payload(object value)
        => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    /// <summary>All frames of one type, as parsed payloads.</summary>
    private static List<JsonElement> Frames(RecordingTransport wire, string type)
        => wire.Messages
            .Select(m => JsonDocument.Parse(m).RootElement.Clone())
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("payload"))
            .ToList();

    [Fact]
    public async Task PtyReattach_OnSuccess_RepliesPtyReattached_EchoingTheCorrelationId()
    {
        var transport = new ScriptedTransport(reattachSucceeds: true);
        PtySession.TransportOverrideForTest = _ => transport;

        using var sessions = new PtySessionManager();
        var session = await sessions.AttachRemoteSessionAsync(AnyConfig, "remote-1", sessionId: "s-live");
        var (routes, wire) = BuildHandler(sessions);

        await routes["pty:reattach"](Payload(new { sessionId = "s-live", correlationId = "corr-1" }));

        Assert.Equal(1, transport.ReattachCalls);
        var reply = Assert.Single(Frames(wire, "pty:reattached"));
        Assert.Equal("corr-1", reply.GetProperty("correlationId").GetString());
        Assert.Equal("s-live", reply.GetProperty("sessionId").GetString());
        Assert.Empty(Frames(wire, "pty:reattach:error"));

        // Live again — the pane may be painted running only because of this.
        Assert.True(session.IsRunning);
    }

    [Fact]
    public async Task PtyReattach_OnRefusal_RaisesUnverified_AndRepliesTheErrorWithIds()
    {
        var transport = new ScriptedTransport(reattachSucceeds: false);
        PtySession.TransportOverrideForTest = _ => transport;

        using var sessions = new PtySessionManager();
        var unverified = new List<PtyUnverifiedEventArgs>();
        var exits = 0;
        sessions.SessionUnverified += (_, e) => unverified.Add(e);
        sessions.SessionExited += (_, _) => Interlocked.Increment(ref exits);

        await sessions.AttachRemoteSessionAsync(AnyConfig, "remote-1", sessionId: "s-refused");
        var (routes, wire) = BuildHandler(sessions);

        await routes["pty:reattach"](Payload(new { sessionId = "s-refused", correlationId = "corr-2" }));

        // Unverified again — never an exit, which would delete the session record.
        var report = Assert.Single(unverified);
        Assert.Equal("s-refused", report.SessionId);
        Assert.Equal(0, exits);
        Assert.NotNull(sessions.GetSession("s-refused"));

        var error = Assert.Single(Frames(wire, "pty:reattach:error"));
        Assert.Equal("corr-2", error.GetProperty("correlationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
        Assert.Empty(Frames(wire, "pty:reattached"));
    }

    [Fact]
    public async Task PtyReattach_ForAnUnknownSession_RepliesTheErrorRatherThanGoingSilent()
    {
        using var sessions = new PtySessionManager();
        var (routes, wire) = BuildHandler(sessions);

        await routes["pty:reattach"](Payload(new { sessionId = "nope", correlationId = "corr-3" }));

        var error = Assert.Single(Frames(wire, "pty:reattach:error"));
        Assert.Equal("corr-3", error.GetProperty("correlationId").GetString());
    }
}
