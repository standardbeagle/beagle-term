using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// Tests for AcpRpcHandler via the local UDS SessionServer. These cover RPC
/// routing and fail-fast parameter validation that never spawn an agent
/// process; the full create -> prompt -> idle lifecycle (which requires a real
/// or mock agent) is covered by AcpServiceLifecycleTests.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpRpcHandlerTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private DaemonWireClient _wire = null!;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9104);
        await _server.StartLocalAsync();
        _wire = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);
    }

    public async Task DisposeAsync()
    {
        await _wire.DisposeAsync();
        await _server.DisposeAsync();
    }

    /// <summary>
    /// The reply to THIS request, matched by id and bounded — not the next line, which may be a
    /// <c>$/progress</c> heartbeat or a notification, and never an unbounded read that hangs the run.
    /// </summary>
    private Task<JsonElement> SendRequestAsync(string method, object? parameters = null)
        => _wire.RequestAsync(method, parameters);

    private static void AssertInvalidParams(JsonElement response, string? expectedSubstring = null)
    {
        Assert.True(response.TryGetProperty("error", out var error), "Expected an error response");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        if (expectedSubstring is not null)
            Assert.Contains(expectedSubstring, error.GetProperty("message").GetString(),
                StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownAcpMethod_ReturnsMethodNotFound()
    {
        var response = await SendRequestAsync("acp.nonexistent");

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.MethodNotFound, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task AcpInput_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new { content = "hello" });
        AssertInvalidParams(response, "sessionId");
    }

    [Fact]
    public async Task AcpInput_MissingContent_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new { sessionId = "x" });
        AssertInvalidParams(response, "content");
    }

    [Fact]
    public async Task AcpInput_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new
        {
            sessionId = "does-not-exist",
            content = "hello"
        });
        AssertInvalidParams(response, "not found");
    }

    [Fact]
    public async Task AcpClose_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.close", new { });
        AssertInvalidParams(response, "sessionId");
    }

    // Abort and permissionResponse intentionally do NOT reject missing params
    // — they degrade to a no-op { ok = true }. Pin that
    // contract so a future change to add validation is a conscious decision.

    [Fact]
    public async Task AcpAbort_MissingSessionId_ReturnsOkNoOp()
    {
        var response = await SendRequestAsync("acp.abort", new { });

        Assert.False(response.TryGetProperty("error", out _), "abort must not reject missing sessionId");
        Assert.True(response.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task AcpPermissionResponse_MissingParams_ReturnsOkNoOp()
    {
        var response = await SendRequestAsync("acp.permissionResponse", new { });

        Assert.False(response.TryGetProperty("error", out _), "permissionResponse must not reject missing params");
        Assert.True(response.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    // ---- created-before-configOptions ------------------------------------------------------

    /// <summary>
    /// A remote session must receive <c>acp.created</c> before <c>acp.configOptions</c>.
    ///
    /// <para>
    /// The frontend binds its sessionId on created and drops messages for sessions it does not
    /// know yet, which is why <see cref="BeagleTerm.Acp.AcpService"/> raises SessionCreated first
    /// and says so in a comment. A local channel inherits that order by being wired straight to
    /// the events. This handler sends created only after CreateSessionAsync RETURNS, while the
    /// options are raised from inside it — so they used to overtake created on the wire, and the
    /// user-visible result was that a local opencode session had model dropdowns and the same
    /// session over SSH had none.
    /// </para>
    /// </summary>
    [SkippableFact]
    public async Task AcpCreate_SendsCreatedBeforeConfigOptions()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        _wire.Send("acp.create", new
        {
            sessionId = "order-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });

        // Wait for both notifications, then read the order they arrived in.
        await _wire.WaitForNotificationAsync("acp.created");
        await _wire.WaitForNotificationAsync("acp.configOptions");
        var seen = _wire.Notifications()
            .Select(e => e.GetProperty("method").GetString()!)
            .ToList();

        Assert.True(
            seen.IndexOf("acp.created") < seen.IndexOf("acp.configOptions"),
            $"acp.configOptions overtook acp.created — the frontend drops options for an unbound "
            + $"session, so this is a silently missing model picker. Order: {string.Join(", ", seen)}");
    }

    /// <summary>
    /// Session updates reach the client verbatim, including variants nobody wrote a case for.
    ///
    /// <para>
    /// Real agents send more than the published variant list: opencode 1.18.18 emits
    /// <c>usage_update</c>, which appears in no spec page. The typed events this replaced named one
    /// concept each, so every such variant was dropped silently — along with <c>plan</c>,
    /// <c>available_commands_update</c> and every non-terminal <c>tool_call_update</c>, which is
    /// most of what a user needs while an agent works.
    /// </para>
    /// </summary>
    [SkippableFact]
    public async Task AcpUpdate_ForwardsToolCallsVerbatim()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        _wire.Send("acp.create", new
        {
            sessionId = "upd-1",
            correlationId = "corr-upd",
            command,
            cwd = AppContext.BaseDirectory,
        });

        // Prompt the mock into a tool call once the session exists.
        await _wire.WaitForNotificationAsync("acp.created");
        _wire.Send("acp.input", new { sessionId = "upd-1", content = "/tool" });

        var seenKinds = new List<string>();
        while (!seenKinds.Contains("tool_call"))
        {
            var el = await _wire.WaitForNotificationAsync("acp.update");
            if (el.TryGetProperty("params", out var p) && p.TryGetProperty("kind", out var kind))
            {
                seenKinds.Add(kind.GetString() ?? "");
                // The raw update travels with it — merging by id needs the fields, not just a name.
                Assert.True(p.TryGetProperty("update", out _), "acp.update carried no update body");
            }
        }

        Assert.Contains("tool_call", seenKinds);
    }

    /// <summary>The mock agent, or null when Node/the fixture path is unusable.</summary>
    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;

        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(5000);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }

        return $"node {script}";
    }
}
