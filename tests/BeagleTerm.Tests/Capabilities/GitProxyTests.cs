using BeagleTerm.Tests.Helpers;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class GitProxyTests
{
    [Fact]
    public void ReplaceDontKeep_GuiGitPathHasNoParserOrDirectProcessFallback()
    {
        var repoRoot = SourceTree.Root;
        var proxySource = File.ReadAllText(Path.Combine(repoRoot,
            "src", "BeagleTerm", "Capabilities", "GitProxy.cs"));
        var handlerSource = File.ReadAllText(Path.Combine(repoRoot,
            "src", "BeagleTerm", "App", "Handlers", "GitMessageHandler.cs"));
        var guiPath = proxySource + Environment.NewLine + handlerSource;

        Assert.Contains("SendRequestAsync", proxySource, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", guiPath, StringComparison.Ordinal);
        Assert.DoesNotContain("ProcessRunner", guiPath, StringComparison.Ordinal);
        Assert.DoesNotContain("RunGit", guiPath, StringComparison.Ordinal);
        Assert.DoesNotContain("Porcelain", guiPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ParseStatus", guiPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_ForwardsPayloadWithAuthoritativeCwd()
    {
        using var request = JsonDocument.Parse(
            """{"sessionId":"session-7","correlationId":"request-9","paths":["a.txt"]}""");
        using var response = JsonDocument.Parse("""{"success":true}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var result = await new GitProxy(bridge).InvokeAsync(
            GitCapabilityMethods.Stage, request.RootElement, "/repo");

        Assert.Null(result.Error);
        Assert.True(result.Payload?.GetProperty("success").GetBoolean());
        Assert.Equal(GitCapabilityMethods.Stage, bridge.SentRequests[0].Method);
        var parameters = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(
            bridge.SentRequests[0].Params);
        Assert.Equal("/repo", parameters["cwd"]);
        Assert.False(parameters.ContainsKey("sessionId"));
        Assert.False(parameters.ContainsKey("correlationId"));
        Assert.Equal("a.txt", Assert.IsType<JsonElement>(parameters["paths"])[0].GetString());
    }

    [Theory]
    [InlineData(GitCapabilityMethods.HistoryApply, false, true)]
    [InlineData(GitCapabilityMethods.HistoryApply, true, true)]
    [InlineData(GitCapabilityMethods.Push, true, false)]
    [InlineData(GitCapabilityMethods.Pull, true, false)]
    [InlineData(GitCapabilityMethods.Fetch, false, false)]
    public async Task InvokeAsync_SaysWhichWindowAsks_AndNeverTakesThePagesWordForIt(string method, bool remote, bool declares)
    {
        using var request = JsonDocument.Parse("""{"window":false,"remote":"elsewhere","callerToken":"x","head":"h"}""");
        using var response = JsonDocument.Parse("{}");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        await new GitProxy(bridge) { Window = BeagleTerm.App.WindowDeclaration.For(remote) }.InvokeAsync(method, request.RootElement, "/repo");

        var sent = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(bridge.SentRequests[0].Params);
        Assert.Equal(declares ? (object)true : null, sent.GetValueOrDefault("window"));
        if (declares) Assert.Equal(remote ? (object)true : null, sent.GetValueOrDefault("remote"));
        else Assert.Equal("elsewhere", Assert.IsType<JsonElement>(sent["remote"]).GetString()); // git's own remote
        Assert.False(sent.ContainsKey("callerToken"));
        Assert.True(sent.ContainsKey("head"));
    }

    [Fact]
    public async Task InvokeAsync_ReturnsRpcErrorWithoutFallback()
    {
        using var request = JsonDocument.Parse("{}");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(-32603, "Git is not available")));

        var result = await new GitProxy(bridge).InvokeAsync(
            GitCapabilityMethods.Status, request.RootElement, "/repo");

        Assert.Null(result.Payload);
        Assert.Equal("Git is not available", result.Error);
        Assert.Single(bridge.SentRequests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"unexpected\"")]
    public async Task InvokeAsync_NonObjectSuccessfulResponseIsRejected(string json)
    {
        using var request = JsonDocument.Parse("{}");
        using var response = JsonDocument.Parse(json);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var result = await new GitProxy(bridge).InvokeAsync(
            GitCapabilityMethods.Status, request.RootElement, "/repo");

        Assert.Null(result.Payload);
        Assert.Equal("Malformed Git response", result.Error);
    }

    [Fact]
    public async Task Handler_RegistersEveryLegacyRouteAndPreservesCorrelation()
    {
        using var rpcResult = JsonDocument.Parse("""{"success":true,"output":"staged"}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpcResult.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new GitMessageHandler(sender, _ =>
            Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, "/remote/repo")));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);

        Assert.Equal(67, routes.Count);
        Assert.Contains("git:checkoutConflict", routes.Keys);
        Assert.Contains("git:dag", routes.Keys);

        using var payload = JsonDocument.Parse(
            """{"sessionId":"session-7","correlationId":"request-9","paths":["a.txt"]}""");
        await routes["git:stage"](payload.RootElement);

        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("git:stage:result", message.RootElement.GetProperty("type").GetString());
        var result = message.RootElement.GetProperty("payload");
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal("staged", result.GetProperty("output").GetString());
        Assert.Equal("session-7", result.GetProperty("sessionId").GetString());
        Assert.Equal("request-9", result.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Handler_PreservesCommitDetailEventNameAndRpcError()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(-32602, "Commit not found")));
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions());
        var handler = new GitMessageHandler(sender, _ =>
            Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, "/repo")));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var payload = JsonDocument.Parse("""{"hash":"missing"}""");

        await routes["git:commitDetail"](payload.RootElement);

        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("git:commitDetailData", message.RootElement.GetProperty("type").GetString());
        Assert.Equal("Commit not found",
            message.RootElement.GetProperty("payload").GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("git:bisect:start")]
    [InlineData("git:bisect:good")]
    [InlineData("git:bisect:bad")]
    [InlineData("git:bisect:skip")]
    [InlineData("git:bisect:reset")]
    [InlineData("git:bisect:status")]
    public async Task Handler_AllBisectRoutesUseLegacySharedResultEvent(string routeName)
    {
        using var rpcResult = JsonDocument.Parse("""{"state":{"active":true},"log":[]}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpcResult.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new GitMessageHandler(sender, _ =>
            Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, "/repo")));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var payload = JsonDocument.Parse("""{"correlationId":"bisect-request"}""");

        await routes[routeName](payload.RootElement);

        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("git:bisect:result", message.RootElement.GetProperty("type").GetString());
        Assert.Equal("bisect-request",
            message.RootElement.GetProperty("payload").GetProperty("correlationId").GetString());
    }

    [Theory]
    [InlineData("git:statusRefresh", GitCapabilityMethods.Status, "{\"cwd\":\"ignored\"}")]
    [InlineData("git:diff", GitCapabilityMethods.Diff, "{\"path\":\"a.txt\"}")]
    [InlineData("git:stage", GitCapabilityMethods.Stage, "{\"paths\":[\"a.txt\"]}")]
    [InlineData("git:unstage", GitCapabilityMethods.Unstage, "{\"paths\":[\"a.txt\"]}")]
    [InlineData("git:stageHunk", GitCapabilityMethods.StageHunk, "{\"patch\":\"patch\"}")]
    [InlineData("git:conflictFile", GitCapabilityMethods.ConflictFile, "{\"path\":\"a.txt\"}")]
    [InlineData("git:resolveFile", GitCapabilityMethods.ResolveFile, "{\"path\":\"a.txt\"}")]
    [InlineData("git:checkoutConflict", GitCapabilityMethods.CheckoutConflict, "{\"path\":\"a.txt\",\"side\":\"--ours\"}")]
    public async Task Handler_PathAndPatchRoutes_MapToExpectedCapabilityMethod(
        string routeName, string expectedMethod, string rawPayload)
    {
        using var rpcResult = JsonDocument.Parse("{}");
        using var payload = JsonDocument.Parse(rawPayload);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpcResult.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions()),
            _ => Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, "/trusted/repo")));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);

        await routes[routeName](payload.RootElement);

        Assert.Equal(expectedMethod, Assert.Single(bridge.SentRequests).Method);
    }

    [Fact]
    public async Task Handler_SuppliedUnknownOrMalformedSessionIdFailsClosed()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions());
        var resolverCalls = 0;
        var handler = new GitMessageHandler(sender, _ =>
        {
            resolverCalls++;
            return Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(null);
        });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var unknown = JsonDocument.Parse("""{"sessionId":"unknown"}""");
        using var malformed = JsonDocument.Parse("""{"sessionId":42}""");

        await routes["git:statusRefresh"](unknown.RootElement);
        await routes["git:statusRefresh"](malformed.RootElement);

        Assert.Equal(2, transport.Messages.Count);
        Assert.Equal(1, resolverCalls);
        Assert.Equal("Session not found", GetPayload(transport.Messages[0]).GetProperty("error").GetString());
        Assert.Equal("Invalid sessionId", GetPayload(transport.Messages[1]).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Handler_SessionThatCannotReportItsCwdFailsClosed()
    {
        // The cwd comes from the session now, and a session that cannot answer — a dead or
        // still-connecting bridge — yields null. Running git anyway would run it in whatever
        // directory happened to be lying around, and the wrong repository answers just as
        // confidently as the right one.
        var bridge = new FakeBridge();
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions()),
            _ => Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, null)));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var payload = JsonDocument.Parse("""{"sessionId":"s1"}""");

        await routes["git:statusRefresh"](payload.RootElement);

        Assert.Empty(bridge.SentRequests);
        Assert.Equal("Session working directory unavailable",
            GetPayload(Assert.Single(transport.Messages)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Handler_PayloadCwdStandsInWhenTheSessionCannotReportOne()
    {
        // The payload's own cwd is not a fallback for a missing session directory — it is the
        // caller naming a directory it already knows, and it takes precedence either way. Failing
        // closed above must not take this case down with it.
        using var rpcResult = JsonDocument.Parse("{}");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpcResult.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions()),
            _ => Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, null)));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var payload = JsonDocument.Parse("""{"sessionId":"s1","cwd":"/named/by/caller"}""");

        await routes["git:statusRefresh"](payload.RootElement);

        Assert.Single(bridge.SentRequests);
    }

    [Fact]
    public async Task Handler_SameBridgeReorderedResponsesKeepOriginalCorrelations()
    {
        var bridge = new ReorderingBridge();
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions());
        var handler = new GitMessageHandler(sender, _ =>
            Task.FromResult<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                (bridge, "/repo")));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var first = JsonDocument.Parse("""{"hash":"slow","correlationId":"first"}""");
        using var second = JsonDocument.Parse("""{"hash":"fast","correlationId":"second"}""");

        await Task.WhenAll(
            routes["git:commitDetail"](first.RootElement),
            routes["git:commitDetail"](second.RootElement));

        var pairs = transport.Messages.Select(message =>
        {
            var payload = GetPayload(message);
            return (Correlation: payload.GetProperty("correlationId").GetString(),
                Hash: payload.GetProperty("hash").GetString());
        }).ToHashSet();
        Assert.Contains(("first", "slow"), pairs);
        Assert.Contains(("second", "fast"), pairs);
        Assert.Equal("second", GetPayload(transport.Messages[0])
            .GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Handler_UnexpectedExceptionReturnsStableErrorWithoutSensitiveDetail()
    {
        const string sensitiveDetail = "Access denied: C:\\secret\\customer-repo";
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions());
        var handler = new GitMessageHandler(sender, _ =>
            Task.FromException<(BeagleTerm.Pty.Transport.ISessionBridge Bridge, string? Cwd)?>(
                new InvalidOperationException(sensitiveDetail)));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
        using var payload = JsonDocument.Parse("""{"correlationId":"failed-request"}""");

        await routes["git:statusRefresh"](payload.RootElement);

        var response = GetPayload(Assert.Single(transport.Messages));
        Assert.Equal("Git request failed", response.GetProperty("error").GetString());
        Assert.Equal("failed-request", response.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("secret", response.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement GetPayload(string message) =>
        JsonDocument.Parse(message).RootElement.GetProperty("payload").Clone();

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }

        public void Send(string message)
        {
            lock (Messages)
                Messages.Add(message);
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

    }

    private sealed class ReorderingBridge : BeagleTerm.Pty.Transport.ISessionBridge
    {
        private readonly TaskCompletionSource _bothRequestsArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            var parameters = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(@params);
            var hash = Assert.IsType<JsonElement>(parameters["hash"]).GetString()!;
            if (Interlocked.Increment(ref _requestCount) == 2)
                _bothRequestsArrived.TrySetResult();
            await _bothRequestsArrived.Task.WaitAsync(ct);
            if (hash == "slow")
                await Task.Delay(30, ct);
            using var result = JsonDocument.Parse(JsonSerializer.Serialize(new { hash }));
            return new JsonRpcResponse(hash, result.RootElement.Clone(), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose() { }
    }
}
