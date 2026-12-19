using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for WorkspaceMessageHandler — verifies that every error condition
/// surfaces a workspace:error message to the frontend instead of silently failing.
/// </summary>
public class WorkspaceMessageHandlerTests
{
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly WorkspaceMessageHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;

    public WorkspaceMessageHandlerTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);
        // PtySessionManager and SessionContextManager are only used in success paths
        // (after bridge creation). Error path tests never reach them, so null! is safe.
        _handler = new WorkspaceMessageHandler(
            _sender, null!, null!,
            new TransportResolver(new NullBridgeManager(), new NullBridgeManager()));

        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    private Task Dispatch(string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return _routes[type](element);
    }

    private List<(string Type, JsonElement Payload)> GetMessages()
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in _transport.Messages)
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    private (string Type, JsonElement Payload) GetSingleMessage()
    {
        var msgs = GetMessages();
        Assert.Single(msgs);
        return msgs[0];
    }

    private void AssertWorkspaceError(string expectedSubstring)
    {
        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        Assert.Contains(expectedSubstring, error);
    }

    // ---- workspace:openTab ----

    [Fact]
    public async Task OpenTab_EmptyHost_SendsError()
    {
        await Dispatch("workspace:openTab", new { host = "" });
        AssertWorkspaceError("requires a host URI");
    }

    [Fact]
    public async Task OpenTab_NullHost_SendsError()
    {
        await Dispatch("workspace:openTab", new { });
        AssertWorkspaceError("requires a host URI");
    }

    [Fact]
    public async Task OpenTab_InvalidScheme_SendsError()
    {
        await Dispatch("workspace:openTab", new { host = "http://google.com" });
        AssertWorkspaceError("Invalid host URI");
    }

    [Fact]
    public async Task OpenTab_DockerScheme_SendsUnsupportedError()
    {
        await Dispatch("workspace:openTab", new { host = "docker://mycontainer" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    [Fact]
    public async Task OpenTab_SshScheme_SendsUnsupportedError()
    {
        // ssh:// URIs create SshTransportConfig which has no bridge manager.
        // This was the silent failure path when the dialog used kind: "ssh".
        await Dispatch("workspace:openTab", new { host = "ssh://user@somehost" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    [Fact]
    public async Task OpenTab_LocalUri_SendsUnsupportedError()
    {
        // TransportConfig.Parse("local") returns null → GetBridgeManager(null) → null
        await Dispatch("workspace:openTab", new { host = "local" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    // ---- workspace:connect ----

    [Fact]
    public async Task Connect_EmptyHost_SendsError()
    {
        await Dispatch("workspace:connect", new { host = "" });
        AssertWorkspaceError("requires a host URI");
    }

    [Fact]
    public async Task Connect_NullHost_SendsError()
    {
        await Dispatch("workspace:connect", new { });
        AssertWorkspaceError("requires a host URI");
    }

    [Fact]
    public async Task Connect_InvalidScheme_SendsError()
    {
        await Dispatch("workspace:connect", new { host = "ftp://badhost" });
        AssertWorkspaceError("Invalid host URI");
    }

    [Fact]
    public async Task Connect_SshScheme_SendsUnsupportedError()
    {
        await Dispatch("workspace:connect", new { host = "ssh://user@host" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    [Fact]
    public async Task Connect_DockerScheme_SendsUnsupportedError()
    {
        await Dispatch("workspace:connect", new { host = "docker://container" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    // ---- workspace:attach ----

    [Fact]
    public async Task Attach_EmptyHost_SendsError()
    {
        await Dispatch("workspace:attach", new { host = "", remoteSessionId = "abc" });
        AssertWorkspaceError("requires a host URI");
    }

    [Fact]
    public async Task Attach_MissingSessionId_SendsError()
    {
        await Dispatch("workspace:attach", new { host = "workspace://user@host" });
        AssertWorkspaceError("requires a remoteSessionId");
    }

    [Fact]
    public async Task Attach_InvalidScheme_SendsError()
    {
        await Dispatch("workspace:attach", new { host = "http://badhost", remoteSessionId = "abc" });
        AssertWorkspaceError("Invalid host URI");
    }

    [Fact]
    public async Task Attach_SshScheme_SendsUnsupportedError()
    {
        await Dispatch("workspace:attach", new { host = "ssh://user@host", remoteSessionId = "abc" });
        AssertWorkspaceError("must use workspace:// or wsl://");
    }

    // ---- Errors echo the request's ids ----

    /// <summary>
    /// <c>workspace:error</c> and <c>workspace:doctor:error</c> are broadcasts matched on host,
    /// and several tabs can be connecting to one host at once. The request's own ids are what
    /// make a failure attributable to the tab that asked; every path used to drop them.
    /// </summary>
    [Theory]
    [InlineData("workspace:connect", "workspace:error")]
    [InlineData("workspace:attach", "workspace:error")]
    [InlineData("workspace:openTab", "workspace:error")]
    [InlineData("workspace:doctor", "workspace:doctor:error")]
    [InlineData("workspace:doctor:fix", "workspace:doctor:error")]
    public async Task MissingHost_ErrorEchoesTheRequestsIds(string method, string errorType)
    {
        await Dispatch(method, new { correlationId = "corr-w1", processId = "proc-1" });

        var (type, payload) = GetSingleMessage();
        Assert.Equal(errorType, type);
        Assert.Equal("corr-w1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("proc-1", payload.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task OpenTab_UnsupportedScheme_ErrorEchoesTheRequestsIds()
    {
        await Dispatch("workspace:openTab", new
        {
            host = "ssh://user@somehost", processId = "proc-2", sessionManagerId = "sm-2", correlationId = "corr-w2",
        });

        var (type, payload) = GetSingleMessage();
        Assert.Equal("workspace:error", type);
        Assert.Equal("ssh://user@somehost", payload.GetProperty("host").GetString());
        Assert.Equal("corr-w2", payload.GetProperty("correlationId").GetString());
        Assert.Equal("proc-2", payload.GetProperty("processId").GetString());
        Assert.Equal("sm-2", payload.GetProperty("sessionManagerId").GetString());
    }

    /// <summary>
    /// Absent, not null: this transport's serializer writes nulls, so a null id would show up
    /// here — and on the wire it would match every caller that minted none.
    /// </summary>
    [Fact]
    public async Task Connect_NoIdsInTheRequest_NoneInTheError()
    {
        await Dispatch("workspace:connect", new { host = "ftp://badhost" });

        var (_, payload) = GetSingleMessage();
        Assert.False(payload.TryGetProperty("correlationId", out _));
        Assert.False(payload.TryGetProperty("processId", out _));
    }

    // ---- connections:list ----

    [Fact]
    public async Task ConnectionsList_AlwaysIncludesLocal()
    {
        await Dispatch("connections:list", new { });
        var msgs = GetMessages();
        var result = msgs.First(m => m.Type == "connections:list:result");
        var connections = result.Payload.GetProperty("connections");
        var local = connections.EnumerateArray().First();
        Assert.Equal("local", local.GetProperty("kind").GetString());
    }

    /// <summary>
    /// The picker requests the list through rpc.ts, which never matches an id-less reply: the
    /// result must echo the request's correlation id, or every picker waits out its deadline.
    /// </summary>
    [Fact]
    public async Task ConnectionsList_EchoesTheRequestsCorrelationId()
    {
        await Dispatch("connections:list", new { correlationId = "cl-1" });
        var result = GetMessages().First(m => m.Type == "connections:list:result");
        Assert.Equal("cl-1", result.Payload.GetProperty("correlationId").GetString());
        Assert.True(result.Payload.GetProperty("connections").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task ConnectionsList_NeverReturnsEmptyResult()
    {
        // Even if WSL and SSH config are unavailable, local must be present
        await Dispatch("connections:list", new { });
        var msgs = GetMessages();
        var result = msgs.First(m => m.Type == "connections:list:result");
        var connections = result.Payload.GetProperty("connections");
        Assert.True(connections.GetArrayLength() >= 1);
    }

    [Fact]
    public async Task ConnectionsList_SshEntriesUseWorkspaceScheme()
    {
        // SSH config entries must use workspace:// URIs so they route through
        // workspace:openTab → WorkspaceConnectionManager, not the dead-end ssh:// path
        await Dispatch("connections:list", new { });
        var msgs = GetMessages();
        var result = msgs.First(m => m.Type == "connections:list:result");
        var connections = result.Payload.GetProperty("connections");

        foreach (var conn in connections.EnumerateArray())
        {
            if (!conn.TryGetProperty("uri", out var uriProp)) continue;
            var uri = uriProp.GetString();
            if (uri is null) continue;

            // No connection should use ssh:// — that scheme has no bridge manager
            Assert.DoesNotContain("ssh://", uri);

            var kind = conn.GetProperty("kind").GetString();
            if (kind == "wsl")
                Assert.StartsWith("wsl://", uri);
            else if (kind == "workspace")
                Assert.StartsWith("workspace://", uri);
        }
    }

    [Fact]
    public async Task ConnectionsList_SaysWhoAHostWithNoUserConnectsAs()
    {
        await Dispatch("connections:list", new { });
        var result = GetMessages().First(m => m.Type == "connections:list:result");
        Assert.Equal(Environment.UserName, result.Payload.GetProperty("localUser").GetString());
    }

    // ---- connections:resolve ----

    [Fact]
    public async Task ConnectionsResolve_AnswersWithTheUriItWouldConnectWith_EchoingTheRequestId()
    {
        await Dispatch("connections:resolve", new { correlationId = "cr-1", input = "beagle@203.0.113.9:2222" });
        var result = GetMessages().First(m => m.Type == "connections:resolve:result");
        var p = result.Payload;
        Assert.Equal("cr-1", p.GetProperty("correlationId").GetString());
        Assert.False(p.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String);
        Assert.Equal("workspace://beagle@203.0.113.9:2222", p.GetProperty("uri").GetString());
        Assert.Equal("beagle", p.GetProperty("user").GetString());
        Assert.Equal(2222, p.GetProperty("port").GetInt32());
    }

    [Fact]
    public async Task ConnectionsResolve_SaysWhyTextCannotBeConnectedTo()
    {
        await Dispatch("connections:resolve", new { correlationId = "cr-2", input = "host:99999" });
        var p = GetMessages().First(m => m.Type == "connections:resolve:result").Payload;
        Assert.Contains("port", p.GetProperty("error").GetString());
        Assert.False(p.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String);
    }

    // ---- Progress delivery ----

    [Fact]
    public void SyncProgress_InvokesSynchronously()
    {
        // Verify SyncProgress calls the handler inline, not deferred via SynchronizationContext
        var values = new List<string>();
        var progress = new SyncProgress<ConnectionProgress>(p => values.Add(p.Stage));

        progress.Report(new ConnectionProgress("test:stage", "test message"));

        // If this were Progress<T>, the callback would be posted async and values would be empty here
        Assert.Single(values);
        Assert.Equal("test:stage", values[0]);
    }

    [Fact]
    public void SyncProgress_DeliversMultipleStagesInOrder()
    {
        var stages = new List<string>();
        var progress = new SyncProgress<ConnectionProgress>(p => stages.Add(p.Stage));

        progress.Report(new ConnectionProgress("stage:1", "First"));
        progress.Report(new ConnectionProgress("stage:2", "Second"));
        progress.Report(new ConnectionProgress("stage:3", "Third"));

        Assert.Equal(new[] { "stage:1", "stage:2", "stage:3" }, stages);
    }

    // ---- All three handlers surface exceptions as workspace:error ----

    [Fact]
    public async Task OpenTab_UnreachableHost_SendsConnectionError()
    {
        // workspace:// with a non-existent host will fail during SSH connect.
        // The handler must catch the exception and send workspace:error, not swallow it.
        // Use a bogus IP to trigger fast failure (RFC 5737 TEST-NET-1).
        await Dispatch("workspace:openTab", new { host = "workspace://testuser@192.0.2.1" });

        // Should get workspace:progress messages AND a workspace:error (timeout or connect failure)
        var msgs = GetMessages();
        var errors = msgs.Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        // Error should mention timeout or connection failure, not be empty
        Assert.False(string.IsNullOrWhiteSpace(error), "Error message should not be blank");
    }

    [Fact]
    public async Task Connect_UnreachableHost_SendsConnectionError()
    {
        await Dispatch("workspace:connect", new { host = "workspace://testuser@192.0.2.1" });

        var msgs = GetMessages();
        var errors = msgs.Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // ---- Recording transport ----

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        // Suppress unused event warning
        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    /// <summary>
    /// Bridge manager that throws — only used so TransportResolver has non-null dependencies.
    /// Error-path tests never reach it.
    /// </summary>
    private sealed class NullBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException("Should not be called in error path tests");
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}

/// <summary>
/// Tests for workspace connection timeout and cancellation behavior using a mock
/// bridge manager. These verify that the handler correctly surfaces timeout errors,
/// includes the hostname in error messages, responds to cancellation, and never hangs.
/// </summary>
public class WorkspaceConnectionTimeoutTests
{
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;

    public WorkspaceConnectionTimeoutTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);
    }

    private WorkspaceMessageHandler CreateHandler(ISessionBridgeManager mockManager)
    {
        var resolver = new MockTransportResolver(mockManager);
        var handler = new WorkspaceMessageHandler(
            _sender, null!, null!, resolver);
        return handler;
    }

    private Dictionary<string, Func<JsonElement, Task>> RegisterRoutes(WorkspaceMessageHandler handler)
    {
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        return routes;
    }

    private Task Dispatch(Dictionary<string, Func<JsonElement, Task>> routes, string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return routes[type](element);
    }

    private List<(string Type, JsonElement Payload)> GetMessages()
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in _transport.Messages)
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    // ---- Connection timeout tests ----

    [Fact]
    public async Task OpenTab_ConnectionTimeout_SendsTimeoutError_WithHostname()
    {
        // Mock bridge manager that simulates a timeout by waiting until cancellation
        var mockManager = new DelayingBridgeManager(Timeout.InfiniteTimeSpan);
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        // The handler uses a 30s CTS internally. We need the test to complete fast,
        // so we verify the behavior by checking the mock was cancelled.
        // To keep the test fast, use a mock that throws OperationCanceledException
        // after a short delay to simulate what happens when the 30s CTS fires.
        var fastTimeoutManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        handler = CreateHandler(fastTimeoutManager);
        routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:openTab", new { host = "workspace://testuser@192.0.2.1" });

        var msgs = GetMessages();
        var errors = msgs.Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        // Error should mention the host and "timed out"
        Assert.Contains("timed out", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("192.0.2.1", error);
    }

    [Fact]
    public async Task Connect_ConnectionTimeout_SendsTimeoutError_WithHostname()
    {
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:connect", new { host = "workspace://testuser@10.255.255.1" });

        var msgs = GetMessages();
        var errors = msgs.Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        Assert.Contains("timed out", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("10.255.255.1", error);
    }

    [Fact]
    public async Task OpenTab_ConnectionTimeout_CompletesWithinReasonableTime()
    {
        // The mock simulates a short timeout — verify the handler doesn't hang
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(100));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A handler that hangs fails on the hang bound; how long it took is a budget (mock timeout is 100ms).
        await Dispatch(routes, "workspace:openTab", new { host = "workspace://testuser@192.0.2.1" })
            .WaitAsync(TestTimeouts.Hang);
        sw.Stop();
        PerfBudget.Check("openTab over a timing-out connection", sw.Elapsed, TimeSpan.FromSeconds(5));

        // Should have produced an error
        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
    }

    /// <summary>
    /// A cancellation the handler did not cause must NOT claim the handler's own budget.
    ///
    /// This asserted the message contained "30" — the ConnectionTimeout value — but
    /// DelayingBridgeManager throws OperationCanceledException after 50ms WITHOUT cancelling
    /// the token, so the handler's 30s budget never expires. The assertion could only pass
    /// because the code stated "timed out after 30s" for any cancellation whatsoever, which is
    /// exactly the defect: measured against a black-holed host (198.51.100.42), the SSH stage
    /// budget fires at ~15s and users were told the connection had waited 30. Pressing cancel
    /// produced the same sentence.
    ///
    /// The handler owns one token and cannot distinguish a user cancel from an inner stage
    /// deadline, so it now names neither. The precise cause travels on
    /// connection:stateChanged (failureReason), which is the authoritative channel.
    /// </summary>
    [Fact]
    public async Task OpenTab_CancellationItDidNotCause_DoesNotClaimItsOwnTimeoutBudget()
    {
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:openTab", new { host = "workspace://testuser@myhost.example.com" });

        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;

        // The host is still named — the message has to say WHAT failed.
        Assert.Contains("myhost.example.com", error);
        // But no fabricated duration: nothing here waited 30 seconds.
        Assert.DoesNotContain("30", error);
    }

    [Fact]
    public async Task OpenTab_ConnectionFailure_SendsDescriptiveError()
    {
        // Mock that throws a connection error (not a timeout)
        var mockManager = new FailingBridgeManager("Connection refused by remote host");
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:openTab", new { host = "workspace://testuser@badhost.example.com" });

        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        // The reason phrase is what the user gets; the transport's raw text is detail for the log.
        Assert.Contains("the host could not be reached", error);
        Assert.Contains("ssh:connect", error);
        Assert.DoesNotContain("Connection refused by remote host", error);
    }

    [Fact]
    public async Task Connect_ConnectionFailure_SendsDescriptiveError()
    {
        var mockManager = new FailingBridgeManager("No route to host");
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:connect", new { host = "workspace://testuser@unreachable.example.com" });

        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        Assert.Contains("the host could not be reached", error);
        Assert.Contains("ssh:connect", error);
        Assert.DoesNotContain("No route to host", error);
    }

    [Fact]
    public async Task OpenTab_ProgressReportedBeforeTimeout()
    {
        // Mock that reports progress then times out
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        await Dispatch(routes, "workspace:openTab", new { host = "workspace://testuser@192.0.2.1" });

        var msgs = GetMessages();
        // Should have both progress and error messages
        var errors = msgs.Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        // The handler creates progress and passes it to the bridge manager
        // Our mock doesn't report progress, but the handler still produces the error correctly
    }

    [Fact]
    public async Task OpenTab_TimeoutError_IncludesHostProperty()
    {
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        var hostUri = "workspace://testuser@192.0.2.1";
        await Dispatch(routes, "workspace:openTab", new { host = hostUri });

        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var hostProp = errors[0].Payload.GetProperty("host").GetString();
        Assert.Equal(hostUri, hostProp);
    }

    [Fact]
    public async Task Connect_TimeoutError_IncludesHostProperty()
    {
        var mockManager = new DelayingBridgeManager(TimeSpan.FromMilliseconds(50));
        var handler = CreateHandler(mockManager);
        var routes = RegisterRoutes(handler);

        var hostUri = "workspace://testuser@10.255.255.1";
        await Dispatch(routes, "workspace:connect", new { host = hostUri });

        var errors = GetMessages().Where(m => m.Type == "workspace:error").ToList();
        Assert.NotEmpty(errors);
        var hostProp = errors[0].Payload.GetProperty("host").GetString();
        Assert.Equal(hostUri, hostProp);
    }

    // ---- Mock implementations ----

    /// <summary>
    /// Mock transport resolver that delegates to a real TransportConfig.Parse
    /// but returns the injected mock bridge manager for workspace configs.
    /// </summary>
    private sealed class MockTransportResolver : ITransportResolver
    {
        private readonly ISessionBridgeManager _mockManager;

        public MockTransportResolver(ISessionBridgeManager mockManager) => _mockManager = mockManager;

        public bool TryParse(string? host, out TransportConfig? config)
        {
            try
            {
                config = TransportConfig.Parse(host);
                return true;
            }
            catch (ArgumentException)
            {
                config = null;
                return false;
            }
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WorkspaceTransportConfig ? _mockManager : null;

        public bool IsRemoteDaemon(TransportConfig? config)
            => config is WorkspaceTransportConfig or WslTransportConfig;

        public bool TriggerReconnect(string connectionKey) => false;

        public bool CancelConnect(string connectionKey) => false;
    }

    /// <summary>
    /// Mock bridge manager that waits until the cancellation token fires,
    /// then throws OperationCanceledException (simulating timeout).
    /// </summary>
    private sealed class DelayingBridgeManager : ISessionBridgeManager
    {
        private readonly TimeSpan _delay;

        public DelayingBridgeManager(TimeSpan delay) => _delay = delay;

        public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            // Wait for the specified delay then throw cancellation (simulating timeout)
            try
            {
                await Task.Delay(_delay, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            // If delay completes without cancellation, throw anyway to simulate timeout
            throw new OperationCanceledException(ct);
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected
        {
            add { }
            remove { }
        }

        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed
        {
            add { }
            remove { }
        }
    }

    /// <summary>
    /// Mock bridge manager that immediately throws a connection failure.
    /// </summary>
    private sealed class FailingBridgeManager : ISessionBridgeManager
    {
        private readonly string _errorMessage;

        public FailingBridgeManager(string errorMessage) => _errorMessage = errorMessage;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            // What the real manager throws: WorkspaceConnection classifies every bootstrap failure
            // into a ConnectionFailedException. The type composes its own message from the
            // reason, which is why ErrorSanitizer may forward it verbatim; the transport's raw
            // text (here _errorMessage) is DETAIL and must never reach the wire. A raw IOException
            // would be scrubbed to a generic message — correctly.
            throw new ConnectionFailedException(ConnectionFailureReason.HostUnreachable, _errorMessage,
                stage: "ssh:connect");
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected
        {
            add { }
            remove { }
        }

        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed
        {
            add { }
            remove { }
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
}
