using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.RpcValidation;

/// <summary>
/// Tests the health RPC handler's readiness probing behavior.
/// The health endpoint must probe whether a new PowerShell runspace can be created
/// (non-destructive: create, open, close, dispose) and return status "ok" or "degraded".
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class HealthHandlerTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9101);
        await _server.StartLocalAsync();

        _stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
    }

    public async Task DisposeAsync()
    {
        _writer.Dispose();
        _reader.Dispose();
        _stream.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<JsonElement> SendRequestAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        var request = parameters != null
            ? JsonRpcProtocol.SerializeRequest(id, method, parameters)
            : JsonRpcProtocol.SerializeRequest(id, method);
        await _writer.WriteLineAsync(request);

        var responseLine = await _reader.ReadLineAsync();
        Assert.NotNull(responseLine);
        return JsonDocument.Parse(responseLine!).RootElement;
    }

    /// <summary>
    /// A fresh server with no runspace exhaustion should report status "ok".
    /// The response must include "status" and "pid" fields.
    /// </summary>
    [Fact]
    public async Task Health_FreshServer_ReturnsOk()
    {
        var response = await SendRequestAsync("health");

        Assert.True(response.TryGetProperty("result", out var result),
            "Expected a result in health response");
        Assert.Equal("ok", result.GetProperty("status").GetString());
        Assert.True(result.TryGetProperty("pid", out var pid),
            "Expected pid in health response");
        Assert.True(pid.GetInt32() > 0);
        // What this computer calls itself: the GUI names the host by it (ComputerName).
        Assert.Equal(BeagleTerm.Utilities.ComputerName.Current, result.GetProperty("hostName").GetString());
    }

    /// <summary>
    /// Recovery depends on transcript persistence, which drops writes under pressure. Health
    /// must report whether persistence is on and how many writes were lost.
    /// </summary>
    [Fact]
    public async Task Health_Response_ReportsPersistence()
    {
        var response = await SendRequestAsync("health");

        var persistence = response.GetProperty("result").GetProperty("persistence");
        Assert.Equal(JsonValueKind.True, persistence.GetProperty("enabled").ValueKind);
        Assert.Equal(0, persistence.GetProperty("droppedWrites").GetInt64());
    }

    /// <summary>
    /// The health response must include the "status" field so that callers can
    /// distinguish between "ok" (ready) and "degraded" (alive but not serving).
    /// </summary>
    [Fact]
    public async Task Health_Response_HasStatusField()
    {
        var response = await SendRequestAsync("health");

        var result = response.GetProperty("result");
        var status = result.GetProperty("status").GetString();

        Assert.True(status == "ok" || status == "degraded",
            $"Expected status 'ok' or 'degraded', got '{status}'");
    }

    /// <summary>
    /// When the server is healthy, the response must NOT include the "reason" field
    /// (reason is only present in degraded responses).
    /// </summary>
    [Fact]
    public async Task Health_OkResponse_DoesNotIncludeReason()
    {
        var response = await SendRequestAsync("health");

        var result = response.GetProperty("result");
        Assert.Equal("ok", result.GetProperty("status").GetString());
        Assert.False(result.TryGetProperty("reason", out _),
            "Ok response should not include a 'reason' field");
    }

    /// <summary>
    /// The response carries the session-manager counts. status "ok" proves a NEW runspace can
    /// open; it says nothing about how many managers the daemon is already holding, which was
    /// exactly the degradation mode that looked healthy until sm.connect started failing.
    /// </summary>
    [Fact]
    public async Task Health_Response_IncludesSessionManagerCounts()
    {
        var response = await SendRequestAsync("health");

        var result = response.GetProperty("result");
        Assert.True(result.TryGetProperty("sessionManagers", out var count),
            "health must report the session-manager count");
        Assert.True(count.GetInt32() >= 0);
        Assert.True(result.TryGetProperty("detachedSessionManagers", out var detached),
            "health must report the detached session-manager count");
        Assert.True(detached.GetInt32() >= 0);
    }

    /// <summary>
    /// The memory figures ride alongside, additively: the managed heap against the working set is
    /// what tells a managed leak from memory the process holds and no longer uses.
    /// </summary>
    [Fact]
    public async Task Health_Response_IncludesMemory()
    {
        var response = await SendRequestAsync("health");

        var memory = response.GetProperty("result").GetProperty("memory");
        Assert.True(memory.GetProperty("workingSetBytes").GetInt64() > 0);
        Assert.True(memory.GetProperty("heapSizeBytes").GetInt64() >= 0);
        Assert.True(memory.GetProperty("liveHosts").GetInt64() >= 0);
        // Still there: the new section replaces nothing.
        Assert.True(response.GetProperty("result").TryGetProperty("resources", out _));
    }
}

/// <summary>
/// Tests the ProbeReadiness method directly for both ok and degraded scenarios.
/// </summary>
public class ProbeReadinessTests
{
    /// <summary>
    /// On a healthy system, ProbeReadiness returns ("ok", null).
    /// </summary>
    [Fact]
    public void ProbeReadiness_HealthySystem_ReturnsOk()
    {
        var (status, reason) = BeagleTerm.SessionServer.SessionServer.ProbeReadiness();

        Assert.Equal("ok", status);
        Assert.Null(reason);
    }

    /// <summary>
    /// ProbeReadiness returns a status string that is either "ok" or "degraded",
    /// never null or empty.
    /// </summary>
    [Fact]
    public void ProbeReadiness_ReturnsValidStatus()
    {
        var (status, _) = BeagleTerm.SessionServer.SessionServer.ProbeReadiness();

        Assert.False(string.IsNullOrEmpty(status));
        Assert.True(status == "ok" || status == "degraded",
            $"Expected 'ok' or 'degraded', got '{status}'");
    }
}
