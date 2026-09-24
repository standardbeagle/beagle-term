using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Sentinel tests for the RPC error-disclosure fix. Each ingress (File / FileTree / Process /
/// Copilot handlers plus the top-level dispatcher catch) must map faults to a stable, opaque
/// public message — raw host/IO detail (absolute paths, exception text) stays server-side only.
/// Mirrors the allowlisted-error pattern already proven in <c>GitRpcHandlerTests</c> /
/// <c>DbRpcHandler</c>: inject a sensitive marker through a fault and assert the serialized
/// public error is opaque and excludes it.
/// </summary>
public sealed class RpcErrorDisclosureTests
{
    private const string OpaqueInternal = "Internal error";

    // --- file.* -------------------------------------------------------------

    [Theory]
    [InlineData("file.read")]
    [InlineData("file.write")]
    [InlineData("file.serve")]
    public async Task FileHandlers_DoNotDiscloseExceptionDetail(string method)
    {
        const string secret = "__FILE_SENTINEL_a1b2__";
        var handler = new FileRpcHandler();

        // A `..` segment makes ResolveRemotePath (inside the try) throw ArgumentException whose
        // message embeds the caller path — the exact shape a host IOException would take through
        // the same generic catch. The public error must not carry it.
        var response = await DispatchAsync(handler, method,
            $$"""{"path":"../{{secret}}","content":""}""");

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- filetree.* ---------------------------------------------------------

    [Fact]
    public async Task FileTreeList_DoesNotEchoCallerPath()
    {
        const string secret = "__FILETREE_LIST_SENTINEL__";
        var handler = new FileTreeRpcHandler();

        var response = await DispatchAsync(handler, "filetree.list",
            $$"""{"path":"/{{secret}}/missing","depth":1}""",
            () => handler.WaitForInFlightAsync());

        var error = response.GetProperty("error");
        Assert.Equal("Not a directory", error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileTreeWatch_DoesNotEchoCallerPath()
    {
        const string secret = "__FILETREE_WATCH_SENTINEL__";
        using var handler = new FileTreeRpcHandler();

        var response = await DispatchAsync(handler, "filetree.watch",
            $$"""{"path":"/{{secret}}/missing"}""");

        var error = response.GetProperty("error");
        Assert.Equal("Not a directory", error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- process.* ----------------------------------------------------------

    [Fact]
    public async Task ProcessRun_DoesNotDiscloseStartFailureDetail()
    {
        var handler = new ProcessRpcHandler(
            new ConcurrentDictionary<string, SessionManagerInstance>(),
            new ConcurrentDictionary<string, ServerClient>());

        // A valid-named but nonexistent executable makes Process.Start throw; the raw Win32/IO
        // message (host-specific) must never reach the client.
        var response = await DispatchAsync(handler, "process.run",
            """{"command":"beagleterm_nonexistent_exe_zzz","arguments":""}""");

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
    }

    // --- copilot.* ----------------------------------------------------------

    [Fact]
    public async Task CopilotSend_DoesNotDiscloseExceptionDetail()
    {
        const string secret = "__COPILOT_SEND_SENTINEL__";
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedNullSessionForTest(secret);

        // HandleSend throws InvalidOperationException("Session {id} not initialized") for a
        // wrapper with no live SDK session — the message embeds the sessionId marker.
        var response = await DispatchAsync(handler, "copilot.send",
            $$"""{"sessionId":"{{secret}}","content":"x"}""");

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- ps.* ---------------------------------------------------------------

    [Theory]
    [InlineData("ps.getEnvironment", "{}")]
    [InlineData("ps.getEnvVars", "{}")]
    [InlineData("ps.setEnvVar", """{"name":"X","value":"y"}""")]
    [InlineData("ps.deleteEnvVar", """{"name":"X"}""")]
    [InlineData("ps.getHistory", "{}")]
    public async Task PsHandlers_DoNotDiscloseExceptionDetail(string method, string rawParams)
    {
        const string secret = "/home/__PS_SENTINEL__/.local/share/powershell";
        var handler = new PsRpcHandler(
            new ConcurrentDictionary<string, SessionManagerInstance>(),
            new ConcurrentDictionary<string, HashSet<string>>())
        {
            // The shape a runspace-construction or history-file IO fault takes: host paths in
            // the message. These catch-alls forwarded ex.Message verbatim.
            FaultHookForTest = _ => throw new IOException($"boom {secret}"),
        };

        var response = await DispatchAsync(handler, method, rawParams);

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PsHandlers_ReportABusyRunspaceAsBusy()
    {
        // The one runspace state a client is told about: it is fixed text and retryable.
        var handler = new PsRpcHandler(
            new ConcurrentDictionary<string, SessionManagerInstance>(),
            new ConcurrentDictionary<string, HashSet<string>>())
        {
            FaultHookForTest = _ => throw new RunspaceBusyException(),
        };

        var response = await DispatchAsync(handler, "ps.getEnvVars", "{}");

        Assert.Equal(RunspaceBusyException.UserMessage,
            response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void ExecFault_InternalFaultIsScrubbed()
    {
        // sm.exec / ps.execute: a fault in the daemon's own plumbing (disposed runspace, IO) goes
        // out as sm.error / ps.error and into the console transcript — neither may carry it.
        const string secret = "/home/__EXEC_SENTINEL__/runspace";
        Assert.Equal(OpaqueInternal,
            PsRpcHandler.DescribeExecFault("sm.exec", new InvalidOperationException($"boom {secret}")));
        Assert.Equal(OpaqueInternal,
            PsRpcHandler.DescribeExecFault("ps.execute", new ObjectDisposedException(secret)));
    }

    [Fact]
    public void ExecFault_TheUsersOwnPowerShellErrorPassesThrough()
    {
        // A `throw` in the user's command is their content, not a disclosure: scrubbing it would
        // turn every failing script into "Internal error".
        const string userText = "my script failed: C:\\work\\input.csv not found";
        Assert.Equal(userText, PsRpcHandler.DescribeExecFault("sm.exec",
            new System.Management.Automation.RuntimeException(userText)));
        Assert.Equal(SessionManagerInstance.StoppingMessage, PsRpcHandler.DescribeExecFault("sm.exec",
            new InvalidOperationException(SessionManagerInstance.StoppingMessage)));
        Assert.Equal(RunspaceBusyException.UserMessage,
            PsRpcHandler.DescribeExecFault("sm.exec", new RunspaceBusyException()));
    }

    // --- ai.* ---------------------------------------------------------------

    [Fact]
    public async Task AiCreate_DoesNotDiscloseExceptionDetail()
    {
        const string secret = "/home/__AI_CREATE_SENTINEL__/spawn-fail";
        using var aiManager = new AiSessionManager();
        var handler = new AiRpcHandler(aiManager, new ConcurrentDictionary<string, ServerClient>())
        {
            // Force the generic-catch path (the ingress that leaked raw host/process detail) with a
            // marker embedded in the fault — the shape a Win32/process-start failure would take.
            CreateFaultHookForTest = () => throw new InvalidOperationException($"boom {secret}"),
        };

        var response = await DispatchAsync(handler, "ai.create",
            """{"sessionId":"s1","command":"claude"}""");

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- net.* --------------------------------------------------------------

    [Fact]
    public async Task NetListeners_DoesNotDiscloseExceptionDetail()
    {
        const string secret = "/proc/__NET_LISTENERS_SENTINEL__/ss";
        var handler = new NetRpcHandler
        {
            // A snapshot/write fault (host-derived detail) must not reach the client.
            ListenersFaultHookForTest = () => throw new InvalidOperationException($"boom {secret}"),
        };

        var response = await DispatchAsync(handler, "net.listeners", "{}");

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- top-level dispatcher catch ----------------------------------------

    [Fact]
    public async Task Dispatcher_TopLevelCatch_DoesNotDiscloseExceptionDetail()
    {
        const string secret = "/home/__DISPATCH_SENTINEL__/private";
        var server = new BeagleTerm.SessionServer.SessionServer();

        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        client.SetAuthenticated();

        // Force a handler fault through the real DispatchAsync so the top-level safety-net catch runs.
        server.DispatchFaultHookForTest = _ => throw new InvalidOperationException($"boom {secret}");

        var request = JsonRpcProtocol.TryParseRequest(
            """{"jsonrpc":"2.0","id":1,"method":"health"}""")!;
        await server.DispatchAsync(client, request, CancellationToken.None);

        var response = ResponseFor(output, id: 1);
        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
        Assert.Equal(OpaqueInternal, error.GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    // --- harness ------------------------------------------------------------

    /// <summary>
    /// Reads the client stream the way a real client does — line-framed — and returns the
    /// response carrying <paramref name="id"/>.
    ///
    /// <para>
    /// Parsing the whole buffer as ONE JSON value is what made
    /// <c>Dispatcher_TopLevelCatch_DoesNotDiscloseExceptionDetail</c> flaky. Dispatching through
    /// the real <see cref="BeagleTerm.SessionServer.SessionServer.DispatchAsync"/> starts a
    /// <c>RequestProgress</c> heartbeat for any request with an id, whose first tick is one
    /// second out. Normally the request finishes long before that and the stream holds a single
    /// value; under gate load the tick lands too and the buffer holds a <c>$/progress</c>
    /// notification as well, so <c>JsonDocument.Parse</c> threw
    /// "'{' is invalid after a single JSON value" roughly one run in three. The daemon was
    /// behaving correctly — heartbeating a slow request is the point — so the framing is what had
    /// to change.
    /// </para>
    /// </summary>
    private static JsonElement ResponseFor(MemoryStream output, int id)
    {
        var lines = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            // Notifications ($/progress) carry no id; skip them rather than asserting they are
            // absent — their presence depends on how long the dispatch happened to take.
            if (!root.TryGetProperty("id", out var idEl)) continue;
            if (idEl.ValueKind != JsonValueKind.Number || idEl.GetInt32() != id) continue;
            return root.Clone();
        }

        Assert.Fail($"No response with id {id} in client stream:\n" +
                    Encoding.UTF8.GetString(output.ToArray()));
        return default; // unreachable
    }

    private static async Task<JsonElement> DispatchAsync(IRpcHandler handler, string method,
        string rawParams, Func<Task>? afterDispatch = null)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var requestJson =
            $$"""{"jsonrpc":"2.0","id":1,"method":{{JsonSerializer.Serialize(method)}},"params":{{rawParams}}}""";
        var request = JsonRpcProtocol.TryParseRequest(requestJson)!;

        await handler.HandleAsync(method, client, request, CancellationToken.None);
        if (afterDispatch is not null) await afterDispatch();

        // Same framing as ResponseFor: these go straight to a handler rather than through
        // DispatchAsync, so no heartbeat is running today — but `afterDispatch` exists precisely
        // to let extra traffic onto the stream, so single-value parsing is a trap here too.
        return ResponseFor(output, id: 1);
    }
}
