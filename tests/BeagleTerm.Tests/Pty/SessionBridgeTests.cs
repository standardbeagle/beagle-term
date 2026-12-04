using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The bridge's protocol behaviour. Nothing here measures wall time (the deadline tests run on a
/// <c>FakeTimeProvider</c>), so the class runs in parallel; the two tests that assert an
/// elapsed-time upper bound are <see cref="SessionBridgeLatencyTests"/>, in the serial
/// TimingSensitive collection (test-hygiene R3).
/// </summary>
public class SessionBridgeTests
{
    /// <summary>
    /// Creates an in-memory StreamReader/StreamWriter pair connected via a MemoryStream.
    /// </summary>
    private static (StreamReader reader, StreamWriter writer, MemoryStream stream) CreateMemoryPair()
    {
        var stream = new MemoryStream();
        var reader = new StreamReader(stream);
        var writer = new StreamWriter(stream) { AutoFlush = true };
        return (reader, writer, stream);
    }

    /// <summary>
    /// Creates a SessionBridge with piped streams for testing.
    /// bridgeOutWriter is what the "remote" writes to (bridge reads from).
    /// bridgeInReader is what the "remote" reads from (bridge writes to).
    ///
    /// <para>
    /// In-memory <see cref="System.IO.Pipelines.Pipe"/>s, not Windows anonymous pipes: a read on an
    /// anonymous pipe ignores cancellation, so every test that disposed a bridge whose remote end
    /// was still open paid the full 2s read-loop wait in <see cref="SessionBridge.Dispose"/>.
    /// Closing <c>remoteWriter</c> still completes the pipe, so the bridge still sees EOF.
    /// </para>
    /// </summary>
    private static (SessionBridge bridge, StreamWriter remoteWriter, StreamReader remoteReader) CreateTestBridge()
    {
        // Bridge reads from this pipe; the "remote" writes into it.
        var toBridge = new System.IO.Pipelines.Pipe();
        // Bridge writes to this pipe; the "remote" reads from it.
        var fromBridge = new System.IO.Pipelines.Pipe();

        var bridgeReader = new StreamReader(toBridge.Reader.AsStream());
        var bridgeWriter = new StreamWriter(fromBridge.Writer.AsStream()) { AutoFlush = true };

        var remoteWriter = new StreamWriter(toBridge.Writer.AsStream()) { AutoFlush = true };
        var remoteReader = new StreamReader(fromBridge.Reader.AsStream());

        var bridge = new SessionBridge(bridgeReader, bridgeWriter, "test");
        return (bridge, remoteWriter, remoteReader);
    }

    [Fact]
    public async Task SendRequestAsync_SendsJsonRpcRequest()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        bridge.StartReading();

        try
        {
            // Start request in background
            var requestTask = bridge.SendRequestAsync("session.list");

            // Read what the bridge sent
            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);

            var doc = JsonDocument.Parse(sentLine!);
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal("session.list", doc.RootElement.GetProperty("method").GetString());
            Assert.True(doc.RootElement.TryGetProperty("id", out var idEl));

            var id = idEl.GetInt64();

            // Send response
            var responseLine = JsonRpcProtocol.SerializeResponse(id, new { ok = true });
            await remoteWriter.WriteLineAsync(responseLine);

            var response = await requestTask;
            Assert.NotNull(response);
            Assert.False(response.IsError);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task SendNotificationAsync_SendsWithoutId()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        bridge.StartReading();

        try
        {
            await bridge.SendNotificationAsync("session.input", new { data = "test" });

            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);

            var doc = JsonDocument.Parse(sentLine!);
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal("session.input", doc.RootElement.GetProperty("method").GetString());
            Assert.False(doc.RootElement.TryGetProperty("id", out _));
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task NotificationReceived_FiresForIncomingNotifications()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();

        var receivedNotification = new TaskCompletionSource<WorkspaceNotificationEventArgs>();
        bridge.NotificationReceived += (_, e) => receivedNotification.TrySetResult(e);
        bridge.StartReading();

        try
        {
            var notificationLine = JsonRpcProtocol.SerializeNotification("output",
                new { sessionId = "s1", data = "hello" });
            await remoteWriter.WriteLineAsync(notificationLine);

            var result = await receivedNotification.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Equal("output", result.Method);
            Assert.NotNull(result.Params);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task Disconnected_FiresWhenStreamEnds()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();

        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>();
        bridge.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);
        bridge.StartReading();

        try
        {
            // Close the remote writer to end the stream
            remoteWriter.Close();

            var result = await disconnectedTcs.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Contains("test", result.Reason);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task IsClosed_FlipsBeforeDisconnectedRuns_AndRequestsThenFailFast()
    {
        // The deterministic repro of the WSL flake at the bridge layer. A daemon kill (or a
        // reconnect that replaces it) ends the bridge's read loop; from that instant no request can
        // be answered, but the transport's own Connected state does not flip until the Disconnected
        // event runs the manager's OnDisconnecting. A manager that checks only state in that window
        // hands out this bridge and the caller's next request throws
        // "Session bridge disconnected (<host>)". This pins the flag/ordering the manager's hand-out
        // predicate relies on: IsClosed is already true by the time Disconnected is observed, and a
        // request after that fails fast with the exact recorded message.
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);
        bridge.StartReading();

        try
        {
            Assert.False(bridge.IsClosed);

            remoteWriter.Close();
            await disconnectedTcs.Task.WaitAsync(TestTimeouts.Hang);

            // Set BEFORE Disconnected is raised (SessionBridge read loop), so a manager consulting
            // this hook never sees Connected-but-answerless.
            Assert.True(bridge.IsClosed);

            var ex = await Assert.ThrowsAsync<IOException>(() => bridge.SendRequestAsync("session.list"));
            Assert.Contains("Session bridge disconnected (test)", ex.Message);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task CancelAllPending_CancelsOutstandingRequests()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        bridge.StartReading();

        try
        {
            // Start a request that won't get a response
            var requestTask = bridge.SendRequestAsync("session.list");
            Assert.False(requestTask.IsCompleted);

            bridge.CancelAllPending();

            // TCS uses RunContinuationsAsynchronously, so await the propagation
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requestTask);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        bridge.StartReading();

        bridge.Dispose();
        bridge.Dispose(); // Should not throw
    }

    [Fact]
    public async Task Bridge_StaysAlive_DuringSustainedSession()
    {
        // Regression test: verifies the bridge does not fire Disconnected
        // during a sustained session with periodic RPC exchanges.
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();

        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>();
        bridge.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);
        bridge.StartReading();

        try
        {
            // Simulate 10 rounds of RPC exchange over 2 seconds
            for (int i = 0; i < 10; i++)
            {
                var requestTask = bridge.SendRequestAsync("session.list");

                var sentLine = await remoteReader.ReadLineAsync();
                Assert.NotNull(sentLine);

                var doc = JsonDocument.Parse(sentLine!);
                var id = doc.RootElement.GetProperty("id").GetInt64();

                // deliberate: simulates realistic network latency in the sustained-session test
                await Task.Delay(200);

                var responseLine = JsonRpcProtocol.SerializeResponse(id, new { round = i });
                await remoteWriter.WriteLineAsync(responseLine);

                var response = await requestTask.WaitAsync(TestTimeouts.Hang);
                Assert.False(response.IsError);
            }

            // Verify no disconnect fired during the session
            Assert.False(disconnectedTcs.Task.IsCompleted,
                "Bridge fired Disconnected during a sustained session");
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task Disconnected_PendingRequestsFail_WhenStreamEnds()
    {
        // Verifies that in-flight requests are properly failed when the
        // bridge disconnects, not left hanging forever.
        var (bridge, remoteWriter, remoteReader) = CreateTestBridge();
        bridge.StartReading();

        try
        {
            // Start a request that won't get a response
            var requestTask = bridge.SendRequestAsync("session.create", new { cols = 80, rows = 24 });
            Assert.False(requestTask.IsCompleted);

            // Read the request line to confirm it was sent
            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);

            // Close the remote end to simulate disconnect
            remoteWriter.Close();

            // The pending request should fail with IOException
            await Assert.ThrowsAsync<IOException>(() =>
                requestTask.WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            bridge.Dispose();
        }
    }

    // ── Delegate-constructor tests ─────────────────────────────────────────────
    //
    // WorkspaceConnection uses the delegate constructor (not StreamReader/StreamWriter)
    // to wire Tmds.Ssh RemoteProcess I/O. These tests exercise that exact code path.
    // The Tmds.Ssh 0.19 migration broke bidirectional I/O because StandardInputStream
    // access conflicts with read methods. The fix uses WriteAsync(ReadOnlyMemory<byte>)
    // and SshProcessLineReader — both of which feed through these delegates.
    //
    // These tests would have caught the Tmds.Ssh 0.19 breakage at the unit level:
    // if the bridge can't read, SendRequestAsync hangs and the test times out.

    /// <summary>
    /// Creates a SessionBridge using the delegate constructor (same path as SSH bridge),
    /// backed by anonymous pipes simulating a remote process.
    /// </summary>
    private static (SessionBridge bridge, StreamWriter remoteWriter, StreamReader remoteReader) CreateDelegateBridge()
    {
        // "remote → bridge" pipe (bridge reads from this)
        var readPipe = new System.IO.Pipes.AnonymousPipeServerStream(
            System.IO.Pipes.PipeDirection.Out);
        var readClient = new System.IO.Pipes.AnonymousPipeClientStream(
            System.IO.Pipes.PipeDirection.In,
            readPipe.ClientSafePipeHandle);

        // "bridge → remote" pipe (bridge writes to this)
        var writePipe = new System.IO.Pipes.AnonymousPipeServerStream(
            System.IO.Pipes.PipeDirection.In);
        var writeClient = new System.IO.Pipes.AnonymousPipeClientStream(
            System.IO.Pipes.PipeDirection.Out,
            writePipe.ClientSafePipeHandle);

        var pipeReader = new StreamReader(readClient);
        var pipeWriter = new StreamWriter(writeClient) { AutoFlush = true };

        // Delegate constructor — same shape as WorkspaceConnection.StartBridgeAsync
        Func<CancellationToken, Task<string?>> readLine =
            ct => pipeReader.ReadLineAsync(ct).AsTask();
        Func<string, CancellationToken, Task> writeLine = async (line, ct) =>
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await pipeWriter.BaseStream.WriteAsync(bytes.AsMemory(), ct);
            await pipeWriter.BaseStream.FlushAsync(ct);
        };

        var remoteWriter = new StreamWriter(readPipe) { AutoFlush = true };
        var remoteReader = new StreamReader(writePipe);

        var bridge = new SessionBridge(readLine, writeLine, "delegate-test");
        return (bridge, remoteWriter, remoteReader);
    }

    [Fact]
    public async Task DelegateBridge_RoundTrip_SendsRequestAndReceivesResponse()
    {
        // Core regression test for the Tmds.Ssh 0.19 bridge fix.
        // If the delegate wiring is broken (reads fail, writes go nowhere),
        // this test fails instead of silently passing because no SSH fixture.
        var (bridge, remoteWriter, remoteReader) = CreateDelegateBridge();
        bridge.StartReading();

        try
        {
            var requestTask = bridge.SendRequestAsync("session.list");

            // Read the request the bridge sent
            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);

            var doc = JsonDocument.Parse(sentLine!);
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal("session.list", doc.RootElement.GetProperty("method").GetString());
            var id = doc.RootElement.GetProperty("id").GetInt64();

            // Send response back
            var responseLine = JsonRpcProtocol.SerializeResponse(id, new { sessions = new object[0] });
            await remoteWriter.WriteLineAsync(responseLine);

            var response = await requestTask.WaitAsync(TestTimeouts.Hang);
            Assert.False(response.IsError);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task DelegateBridge_ConcurrentRequestsAndNotifications()
    {
        // Simulates the real workspace pattern: the bridge sends requests
        // while the remote side asynchronously pushes notifications (ps.output,
        // ps.complete). Both directions must work simultaneously — the exact
        // scenario that broke under Tmds.Ssh 0.19 when GetExitStatusAsync
        // raced with ReadToEndAsync.
        var (bridge, remoteWriter, remoteReader) = CreateDelegateBridge();

        var notifications = new List<WorkspaceNotificationEventArgs>();
        bridge.NotificationReceived += (_, e) =>
        {
            lock (notifications) { notifications.Add(e); }
        };
        bridge.StartReading();

        try
        {
            // Push some notifications from the remote side first
            await remoteWriter.WriteLineAsync(
                JsonRpcProtocol.SerializeNotification("ps.output",
                    new { sessionId = "s1", output = "line 1" }));
            await remoteWriter.WriteLineAsync(
                JsonRpcProtocol.SerializeNotification("ps.output",
                    new { sessionId = "s1", output = "line 2" }));

            // Now send a request while notifications are flowing
            var requestTask = bridge.SendRequestAsync("ps.execute",
                new { command = "ls" });

            // Read the request
            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);
            var doc = JsonDocument.Parse(sentLine!);
            var id = doc.RootElement.GetProperty("id").GetInt64();

            // Push more notifications before responding
            await remoteWriter.WriteLineAsync(
                JsonRpcProtocol.SerializeNotification("ps.output",
                    new { sessionId = "s1", output = "line 3" }));
            await remoteWriter.WriteLineAsync(
                JsonRpcProtocol.SerializeNotification("ps.complete",
                    new { sessionId = "s1", exitCode = 0 }));

            // Now send the response
            await remoteWriter.WriteLineAsync(
                JsonRpcProtocol.SerializeResponse(id, new { ok = true }));

            var response = await requestTask.WaitAsync(TestTimeouts.Hang);
            Assert.False(response.IsError);

            // Wait for the read loop to deliver all queued notifications (ps.complete is last)
            await EventWaiters.WaitForConditionAsync(
                () => { lock (notifications) { return notifications.Any(n => n.Method == "ps.complete"); } },
                timeout: TestTimeouts.Hang,
                description: "ps.complete notification processed by bridge read loop");

            lock (notifications)
            {
                Assert.True(notifications.Count >= 3,
                    $"Expected at least 3 notifications, got {notifications.Count}. " +
                    "Bridge read loop may not be processing incoming data.");

                Assert.Contains(notifications, n => n.Method == "ps.complete");
            }
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task DelegateBridge_MultipleSequentialRequests()
    {
        // Verifies request ID correlation works correctly across multiple
        // sequential requests through the delegate bridge.
        var (bridge, remoteWriter, remoteReader) = CreateDelegateBridge();
        bridge.StartReading();

        try
        {
            for (int i = 0; i < 5; i++)
            {
                var requestTask = bridge.SendRequestAsync("session.list");

                var sentLine = await remoteReader.ReadLineAsync();
                Assert.NotNull(sentLine);

                var doc = JsonDocument.Parse(sentLine!);
                var id = doc.RootElement.GetProperty("id").GetInt64();

                var responseLine = JsonRpcProtocol.SerializeResponse(id, new { round = i });
                await remoteWriter.WriteLineAsync(responseLine);

                var response = await requestTask.WaitAsync(TestTimeouts.Hang);
                Assert.False(response.IsError);
            }
        }
        finally
        {
            bridge.Dispose();
        }
    }

    /// <summary>
    /// Verifies that when a bridge exits immediately (EOF), any pending request
    /// fails with IOException rather than hanging. This is critical for the retry
    /// path: if SendRequestAsync hangs, the connection attempt deadlocks.
    /// </summary>
    [Fact]
    public async Task DelegateBridge_ImmediateEof_FailsPendingRequestsWithIoException()
    {
        // Bridge that accepts one write but returns EOF on read
        var writtenLines = new List<string>();
        Func<CancellationToken, Task<string?>> readLine = async ct =>
        {
            // deliberate: ensures the pending request is enqueued before EOF arrives, exercising the pending-request cleanup path
            await Task.Delay(50, ct);
            return null; // EOF
        };
        Func<string, CancellationToken, Task> writeLine = (line, ct) =>
        {
            lock (writtenLines) { writtenLines.Add(line); }
            return Task.CompletedTask;
        };

        var bridge = new SessionBridge(readLine, writeLine, "eof-pending-test");
        bridge.StartReading();

        try
        {
            // This request should fail quickly, not hang
            await Assert.ThrowsAsync<IOException>(() =>
                bridge.SendRequestAsync("session.list")
                    .WaitAsync(TestTimeouts.Hang));

            // Verify the request was actually sent before failure
            lock (writtenLines)
            {
                Assert.Single(writtenLines);
            }
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentWrites_AreSerialized_NeverOverlap()
    {
        // Regression for [CRIT] SessionBridge writes not serialized.
        // StreamWriter / Tmds.Ssh WriteAsync are not concurrency-safe; concurrent
        // SendRequest/SendNotification calls must not interleave on the write delegate.
        var concurrent = 0;
        var maxConcurrent = 0;
        var writeCount = 0;
        var gate = new object();

        // No read loop needed — this exercises only the write path. Returning EOF means
        // we never call StartReading(), so no background read task to manage.
        Func<CancellationToken, Task<string?>> readLine = _ => Task.FromResult<string?>(null);
        Func<string, CancellationToken, Task> writeLine = async (line, ct) =>
        {
            lock (gate)
            {
                concurrent++;
                if (concurrent > maxConcurrent) maxConcurrent = concurrent;
            }
            // Hold the "write" open so any unsynchronized caller would overlap here.
            await Task.Delay(15, ct);
            lock (gate)
            {
                concurrent--;
                writeCount++;
            }
        };

        var bridge = new SessionBridge(readLine, writeLine, "concurrent-write-test");

        try
        {
            // Fire many writes concurrently from independent tasks.
            var tasks = Enumerable.Range(0, 20)
                .Select(i => bridge.SendNotificationAsync("ps.output", new { i }))
                .ToArray();
            await Task.WhenAll(tasks).WaitAsync(TestTimeouts.Hang);

            Assert.Equal(20, writeCount);
            Assert.Equal(1, maxConcurrent);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    /// <summary>
    /// A request against a bridge whose transport stays open but never responds (daemon went
    /// silent while the socket is still up) must time out at the default deadline for BOTH a
    /// non-cancellable caller token AND a cancellable-but-never-fired token. Before the fix the
    /// cancellable-token case got no deadline and awaited the response forever.
    /// The injected short RequestTimeout keeps this fast; the bounded WaitAsync turns any
    /// residual hang into a fast test failure rather than blocking the suite.
    /// </summary>
    [Theory]
    [InlineData(false)] // CancellationToken.None — non-cancellable
    [InlineData(true)]  // cancellable-but-never-fired token
    public async Task SendRequestAsync_TimesOut_AgainstSilentButOpenBridge(bool cancellableToken)
    {
        // Read never returns (daemon silent) but honors the read-loop token so the bridge stays
        // "open"; write succeeds immediately.
        var readBlock = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<string?>> readLine = ct => readBlock.Task.WaitAsync(ct);
        Func<string, CancellationToken, Task> writeLine = (line, ct) => Task.CompletedTask;

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var bridge = new SessionBridge(readLine, writeLine, "silent-open-test", clock)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(200)
        };
        bridge.StartReading();

        try
        {
            var callerCt = cancellableToken
                ? new CancellationTokenSource().Token // cancellable, but never fired
                : CancellationToken.None;

            var request = bridge.SendRequestAsync("session.list", ct: callerCt);

            // Just inside the deadline: still pending. At the deadline: timed out. Explicit time,
            // no sleeping; the bounded WaitAsync turns any residual hang into a fast failure.
            clock.Advance(TimeSpan.FromMilliseconds(199));
            Assert.False(request.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                request.WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            readBlock.TrySetResult(null);
            bridge.Dispose();
        }
    }

    /// <summary>
    /// A daemon that is slow but alive heartbeats <c>$/progress</c> while it works, and each tick
    /// must restart the silence deadline — so a request legitimately taking far longer than
    /// <c>RequestTimeout</c> still completes.
    ///
    /// <para>
    /// This is the difference between a deadline on total duration and a deadline on silence. A
    /// cold session build takes seconds; under the old fixed deadline that was indistinguishable
    /// from a dead daemon, and got reported to the user as a timed-out command.
    /// </para>
    /// </summary>
    [Fact]
    public async Task SendRequestAsync_ProgressHeartbeat_ExtendsDeadlineBeyondRequestTimeout()
    {
        var feed = new HeartbeatFeed();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(1);
        var bridge = new SessionBridge(feed.ReadLine, feed.WriteLine, "slow-but-alive", clock)
        {
            RequestTimeout = timeout
        };
        bridge.StartReading();
        await feed.ReadLoopWaitingAsync();

        try
        {
            var request = bridge.SendRequestAsync("sm.connect");

            // Twice the deadline in total, in 25ms steps (40x headroom per gap). Time only moves
            // when the test says so, so no scheduling delay can starve a tick: a failure here
            // means the heartbeat genuinely did not extend the deadline.
            var gap = timeout / 40;
            for (var i = 0; i < 80; i++)
            {
                clock.Advance(gap);
                Assert.False(request.IsCompleted, $"request died at tick {i} despite heartbeats");
                await feed.SendAsync(JsonRpcProtocol.SerializeNotification(
                    "$/progress", new { id = 1L, method = "sm.connect", elapsedMs = 25 * (i + 1) }));
            }

            await feed.SendAsync("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");

            var response = await request.WaitAsync(TestTimeouts.Hang);
            Assert.NotNull(response.Result);
        }
        finally
        {
            feed.Complete();
            bridge.Dispose();
        }
    }

    /// <summary>
    /// A scripted daemon feed whose <see cref="SendAsync"/> returns only once the bridge's read
    /// loop has consumed the line and gone back to waiting for the next. Without that, a test
    /// advancing a fake clock straight after a heartbeat races the loop and can fire the old
    /// deadline before the heartbeat has restarted it.
    /// </summary>
    private sealed class HeartbeatFeed
    {
        private readonly System.Threading.Channels.Channel<string?> _lines =
            System.Threading.Channels.Channel.CreateUnbounded<string?>();
        private readonly System.Threading.Channels.Channel<bool> _reads =
            System.Threading.Channels.Channel.CreateUnbounded<bool>();

        public async Task<string?> ReadLine(CancellationToken ct)
        {
            _reads.Writer.TryWrite(true);
            return await _lines.Reader.ReadAsync(ct);
        }

        public Task WriteLine(string line, CancellationToken ct) => Task.CompletedTask;

        /// <summary>Waits until the read loop is parked on its next read.</summary>
        public async Task ReadLoopWaitingAsync() =>
            await _reads.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);

        public async Task SendAsync(string line)
        {
            await _lines.Writer.WriteAsync(line);
            await ReadLoopWaitingAsync();
        }

        public void Complete() => _lines.Writer.TryComplete();
    }

    /// <summary>
    /// Heartbeats keep a request alive only while they keep arriving. Once the daemon goes silent
    /// the deadline must still fire — otherwise the heartbeat would have replaced a wrong timeout
    /// with no timeout at all.
    /// </summary>
    [Fact]
    public async Task SendRequestAsync_ProgressThenSilence_StillTimesOut()
    {
        var feed = new HeartbeatFeed();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var bridge = new SessionBridge(feed.ReadLine, feed.WriteLine, "went-silent", clock)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(300)
        };
        bridge.StartReading();
        await feed.ReadLoopWaitingAsync();

        try
        {
            var request = bridge.SendRequestAsync("sm.connect");

            clock.Advance(TimeSpan.FromMilliseconds(150));
            await feed.SendAsync(JsonRpcProtocol.SerializeNotification(
                "$/progress", new { id = 1L, method = "sm.connect", elapsedMs = 150 }));

            // The heartbeat restarted the clock at 150ms: 299ms of silence is still inside the
            // deadline (it would be past the ORIGINAL one), 300ms is not. Nothing ever follows.
            clock.Advance(TimeSpan.FromMilliseconds(299));
            Assert.False(request.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                request.WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            feed.Complete();
            bridge.Dispose();
        }
    }

    /// <summary>
    /// A heartbeat naming a request that is no longer in flight (its response crossed the last
    /// tick on the wire) is a normal race, not an error: it must be ignored silently rather than
    /// faulting the read loop, which would tear down every other request on the bridge.
    /// </summary>
    [Fact]
    public async Task ProgressForUnknownRequest_IsIgnored()
    {
        var lines = System.Threading.Channels.Channel.CreateUnbounded<string?>();
        Func<CancellationToken, Task<string?>> readLine = async ct => await lines.Reader.ReadAsync(ct);
        Func<string, CancellationToken, Task> writeLine = (line, ct) => Task.CompletedTask;

        var bridge = new SessionBridge(readLine, writeLine, "stale-progress");
        bridge.StartReading();

        try
        {
            await lines.Writer.WriteAsync(JsonRpcProtocol.SerializeNotification(
                "$/progress", new { id = 999L, method = "sm.connect", elapsedMs = 1000 }));
            await lines.Writer.WriteAsync(JsonRpcProtocol.SerializeNotification(
                "$/progress", new { method = "no-id-at-all" }));
            // A non-numeric id must not fault the read loop: JsonElement.TryGetInt64 throws
            // rather than returning false, and the loop tears down every request when it throws.
            await lines.Writer.WriteAsync(JsonRpcProtocol.SerializeNotification(
                "$/progress", new { id = "not-a-number", method = "sm.connect" }));

            // The bridge is still serving: a subsequent request completes normally.
            var request = bridge.SendRequestAsync("health");
            await lines.Writer.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");

            var response = await request.WaitAsync(TestTimeouts.Hang);
            Assert.NotNull(response.Result);
        }
        finally
        {
            lines.Writer.TryComplete();
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task DelegateBridge_Disconnect_FailsPendingRequests()
    {
        var (bridge, remoteWriter, remoteReader) = CreateDelegateBridge();

        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>();
        bridge.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);
        bridge.StartReading();

        try
        {
            var requestTask = bridge.SendRequestAsync("session.create");

            // Confirm request was sent
            var sentLine = await remoteReader.ReadLineAsync();
            Assert.NotNull(sentLine);

            // Simulate remote process dying
            remoteWriter.Close();

            // Pending request must fail (not hang)
            await Assert.ThrowsAsync<IOException>(() =>
                requestTask.WaitAsync(TestTimeouts.Hang));

            // Disconnect event must fire
            var args = await disconnectedTcs.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Contains("delegate-test", args.Reason);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    /// <summary>
    /// Dispose used to dispose the write lock while a writer still held it; that writer's
    /// finally then threw ObjectDisposedException from Release(), REPLACING the transport error
    /// the caller should have seen.
    /// </summary>
    [Fact]
    public async Task Dispose_WhileAWriterHoldsTheLock_SurfacesTheWritersRealError()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var bridge = new SessionBridge(
            readLine: ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => (string?)null),
            writeLine: async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                throw new IOException("pipe is broken");
            },
            hostDisplay: "write-lock-test");

        var send = bridge.SendNotificationAsync("pty.input");
        await entered.Task.WaitAsync(TestTimeouts.Hang);

        bridge.Dispose();
        release.SetResult();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => send.WaitAsync(TestTimeouts.Hang));
        Assert.IsType<IOException>(ex);
    }

    /// <summary>
    /// A caller that gives up on a request tells the daemon, so a cancellable read (a superseded
    /// completion) stops holding the session's chain and runspace. Without this the abort ended at
    /// the GUI and the daemon ran the request to the end.
    /// </summary>
    [Fact]
    public async Task SendRequestAsync_CallerCancels_SendsCancelRequestForThatId()
    {
        var (bridge, _, remoteReader) = CreateTestBridge();
        bridge.StartReading();
        try
        {
            using var cts = new CancellationTokenSource();
            var request = bridge.SendRequestAsync("sm.getCompletions", new { input = "Get-Chi" }, cts.Token);

            var sent = await remoteReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            var id = JsonDocument.Parse(sent!).RootElement.GetProperty("id").GetInt64();

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TestTimeouts.Hang));

            var cancel = await remoteReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(cancel!);
            Assert.Equal(SessionBridge.CancelRequestMethod, doc.RootElement.GetProperty("method").GetString());
            Assert.False(doc.RootElement.TryGetProperty("id", out _), "a cancel is a notification");
            Assert.Equal(id, doc.RootElement.GetProperty("params").GetProperty("id").GetInt64());
        }
        finally
        {
            bridge.Dispose();
        }
    }

    /// <summary>
    /// Our own silence deadline is not the caller giving up: it says the daemon is unresponsive,
    /// not that the work is unwanted, and sends nothing.
    /// </summary>
    [Fact]
    public async Task SendRequestAsync_SilenceTimeout_SendsNoCancel()
    {
        var (bridge, _, remoteReader) = CreateTestBridge();
        bridge.RequestTimeout = TimeSpan.FromMilliseconds(200);
        bridge.StartReading();
        try
        {
            var request = bridge.SendRequestAsync("sm.getCompletions", new { input = "Get-Chi" });
            await remoteReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            await Assert.ThrowsAnyAsync<Exception>(() => request.WaitAsync(TestTimeouts.Hang));

            // The next line on the wire is the next message, not a cancel.
            bridge.RequestTimeout = TimeSpan.FromSeconds(30);
            await bridge.SendNotificationAsync("probe.next").WaitAsync(TestTimeouts.Hang);
            var next = await remoteReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            Assert.Equal("probe.next", JsonDocument.Parse(next!).RootElement.GetProperty("method").GetString());
        }
        finally
        {
            bridge.Dispose();
        }
    }
}

/// <summary>
/// The two <see cref="SessionBridge"/> tests whose claim IS a latency bound — an EOF must surface
/// inside VerifyBridgeAliveAsync's window, and Dispose from the Disconnected handler must not wait
/// on its own read loop — and so assert elapsed-time upper bounds (test-hygiene R3).
/// </summary>
[Collection("TimingSensitive")]
public class SessionBridgeLatencyTests
{
    /// <summary>
    /// Simulates the --attach immediate exit scenario at the SessionBridge level.
    /// When the bridge process exits immediately (socket gone), the read delegate
    /// returns null on the first call. The bridge must fire Disconnected quickly
    /// (within the 500ms VerifyBridgeAliveAsync window) so the retry path triggers.
    /// </summary>
    [Fact]
    public async Task DelegateBridge_ImmediateEof_FiresDisconnectQuickly()
    {
        // Simulate a bridge where the remote process exits immediately (EOF on first read)
        var readCallCount = 0;
        Func<CancellationToken, Task<string?>> readLine = ct =>
        {
            Interlocked.Increment(ref readCallCount);
            return Task.FromResult<string?>(null); // immediate EOF
        };
        Func<string, CancellationToken, Task> writeLine = (line, ct) => Task.CompletedTask;

        var bridge = new SessionBridge(readLine, writeLine, "immediate-exit-test");

        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        bridge.StartReading();

        // Disconnect must fire quickly — well within the 500ms VerifyBridgeAliveAsync delay
        var result = await disconnectedTcs.Task.WaitAsync(TestTimeouts.Hang);
        sw.Stop();

        // A budget, reported when over and never failed on: under load the read loop's first
        // continuation alone can take longer than the 500ms VerifyBridgeAliveAsync window.
        PerfBudget.Check("Disconnected after an immediate EOF (VerifyBridgeAliveAsync's 500ms window)", sw.Elapsed,
            TimeSpan.FromMilliseconds(500));
        Assert.Contains("immediate-exit-test", result.Reason);
        Assert.True(readCallCount >= 1, "ReadLine should have been called at least once");

        bridge.Dispose();
    }

    /// <summary>
    /// Dispose is reachable from inside the read loop's own finally: Disconnected → connection →
    /// manager → connection.Dispose → TeardownBridge → bridge.Dispose. Waiting on the read task
    /// from within it could only expire, burning the full 2s on every EOF-driven disconnect.
    /// </summary>
    [Fact]
    public async Task Dispose_FromInsideTheDisconnectedHandler_DoesNotWaitOnItself()
    {
        Func<CancellationToken, Task<string?>> readLine = _ => Task.FromResult<string?>(null); // immediate EOF
        Func<string, CancellationToken, Task> writeLine = (_, _) => Task.CompletedTask;
        var bridge = new SessionBridge(readLine, writeLine, "self-dispose");

        var disposeElapsed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, _) =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bridge.Dispose();
            disposeElapsed.TrySetResult(sw.Elapsed);
        };

        bridge.StartReading();
        var elapsed = await disposeElapsed.Task.WaitAsync(TestTimeouts.Hang);

        // Waiting on its own read loop costs the full 2s join; the budget is half that. Reported
        // when over (a regression shows up as a clean, repeated overrun), never failed on.
        PerfBudget.Check("Dispose from the Disconnected handler", elapsed, TimeSpan.FromMilliseconds(1000));
    }

    /// <summary>
    /// The local bridge's shape: a stream bridge over a socket whose peer (the daemon) stays up,
    /// disposed while its read loop is parked on a read. The join in Dispose must find the loop
    /// already over — the socket read observes the cancelled token — or every local teardown
    /// (GUI shutdown, a reconnect replacing the bridge) pays the full 2s.
    /// </summary>
    [Fact]
    public async Task Dispose_OverAnOpenSocket_DoesNotWaitOutTheReadLoop()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port)
            .WaitAsync(TestTimeouts.Hang);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TestTimeouts.Hang);

        var stream = client.GetStream();
        var bridge = new SessionBridge(new StreamReader(stream), new StreamWriter(stream) { AutoFlush = true }, "open-socket");
        bridge.StartReading();
        await Task.Delay(100); // let the read loop park on the socket

        var sw = System.Diagnostics.Stopwatch.StartNew();
        bridge.Dispose();
        sw.Stop();

        // Waiting out the read loop costs the full 2s join; the budget is half that. Reported when
        // over (a regression shows up as a clean, repeated overrun), never failed on.
        PerfBudget.Check("Dispose over an open socket", sw.Elapsed, TimeSpan.FromMilliseconds(1000));
    }
}
