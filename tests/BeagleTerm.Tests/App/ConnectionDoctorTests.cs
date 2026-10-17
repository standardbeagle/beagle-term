using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for the ConnectionDoctor diagnostic flow: validates message handler
/// routing, input validation, diagnostic result structure, and progress delivery.
/// Live SSH/WSL connectivity tests are in the Integration folder.
/// </summary>
public class ConnectionDoctorTests
{
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly WorkspaceMessageHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;

    public ConnectionDoctorTests()
    {
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);
        _handler = new WorkspaceMessageHandler(
            _sender, null!, null!,
            new TransportResolver(new NullBridgeManager(), new NullBridgeManager()),
            new ConcurrentDictionary<string, int?>(),
            new ConcurrentDictionary<string, long>(),
            new ConcurrentDictionary<string, byte>());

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

    private void AssertDoctorError(string expectedSubstring)
    {
        var errors = GetMessages()
            .Where(m => m.Type == "workspace:doctor:error" || m.Type == "workspace:error")
            .ToList();
        Assert.NotEmpty(errors);
        var error = errors[0].Payload.GetProperty("error").GetString()!;
        Assert.Contains(expectedSubstring, error);
    }

    // ---- Handler registration ----

    [Fact]
    public void Register_IncludesDoctorAndFixRoutes()
    {
        Assert.True(_routes.ContainsKey("workspace:doctor"));
        Assert.True(_routes.ContainsKey("workspace:doctor:fix"));
    }

    // ---- workspace:doctor input validation ----

    [Fact]
    public async Task Doctor_EmptyHost_SendsError()
    {
        await Dispatch("workspace:doctor", new { host = "" });
        AssertDoctorError("requires a host URI");
    }

    [Fact]
    public async Task Doctor_NullHost_SendsError()
    {
        await Dispatch("workspace:doctor", new { });
        AssertDoctorError("requires a host URI");
    }

    [Fact]
    public async Task Doctor_InvalidScheme_SendsError()
    {
        await Dispatch("workspace:doctor", new { host = "http://badhost" });
        // TransportConfig.Parse throws ArgumentException for unknown aliases
        // which TryParseTransport catches and sends as workspace:error
        var msgs = GetMessages();
        Assert.NotEmpty(msgs);
    }

    [Fact]
    public async Task Doctor_WorkspaceHost_SendsDoctorMessages()
    {
        // Use localhost with a port that fails fast: it accepts and resets, where a refused port
        // costs Windows ~2s of SYN retries. This verifies the handler catches the exception and
        // sends doctor messages.
        using var unreachable = new BeagleTerm.Tests.Helpers.RejectingLoopbackPort();
        await Dispatch("workspace:doctor", new { host = $"workspace://testuser@127.0.0.1:{unreachable.Port}" });

        var msgs = GetMessages();
        var doctorMsgs = msgs.Where(m =>
            m.Type.StartsWith("workspace:doctor:")).ToList();
        Assert.NotEmpty(doctorMsgs);

        // First doctor message should be a check for the ssh stage (failing fast)
        // or an error/done message from the handler's catch block.
        var firstDoctor = doctorMsgs[0];
        Assert.True(
            firstDoctor.Type == "workspace:doctor:check" ||
            firstDoctor.Type == "workspace:doctor:done" ||
            firstDoctor.Type == "workspace:doctor:error",
            $"Expected a doctor message type, got: {firstDoctor.Type}");
    }

    // ---- workspace:doctor:fix input validation ----

    [Fact]
    public async Task DoctorFix_EmptyHost_SendsError()
    {
        await Dispatch("workspace:doctor:fix", new { host = "", fixAction = "redeploy" });
        AssertDoctorError("requires a host URI");
    }

    [Fact]
    public async Task DoctorFix_MissingFixAction_SendsError()
    {
        await Dispatch("workspace:doctor:fix", new { host = "workspace://user@host" });
        AssertDoctorError("requires a fixAction");
    }

    [Fact]
    public async Task DoctorFix_EmptyFixAction_SendsError()
    {
        await Dispatch("workspace:doctor:fix", new { host = "workspace://user@host", fixAction = "" });
        AssertDoctorError("requires a fixAction");
    }

    // ---- DiagnosticResult structure ----

    [Fact]
    public void DiagnosticResult_BasicConstruction()
    {
        var result = new DiagnosticResult("ssh", DiagnosticStatus.Ok, "Connected");
        Assert.Equal("ssh", result.Stage);
        Assert.Equal(DiagnosticStatus.Ok, result.Status);
        Assert.Equal("Connected", result.Message);
        Assert.Null(result.Fix);
        Assert.Null(result.FixAction);
    }

    [Fact]
    public void DiagnosticResult_WithFix()
    {
        var result = new DiagnosticResult("deploy", DiagnosticStatus.Warning,
            "Version mismatch", "Redeploy server", "redeploy");
        Assert.Equal("deploy", result.Stage);
        Assert.Equal(DiagnosticStatus.Warning, result.Status);
        Assert.Equal("Redeploy server", result.Fix);
        Assert.Equal("redeploy", result.FixAction);
    }

    [Fact]
    public void DiagnosticStatus_HasExpectedValues()
    {
        Assert.Equal(0, (int)DiagnosticStatus.Ok);
        Assert.Equal(1, (int)DiagnosticStatus.Warning);
        Assert.Equal(2, (int)DiagnosticStatus.Error);
    }

    // ---- SyncProgress integration ----

    [Fact]
    public void SyncProgress_DeliversDiagnosticResults()
    {
        var delivered = new List<DiagnosticResult>();
        var progress = new SyncProgress<DiagnosticResult>(r => delivered.Add(r));

        var r1 = new DiagnosticResult("ssh", DiagnosticStatus.Ok, "Connected");
        var r2 = new DiagnosticResult("arch", DiagnosticStatus.Ok, "x86_64");
        progress.Report(r1);
        progress.Report(r2);

        Assert.Equal(2, delivered.Count);
        Assert.Equal("ssh", delivered[0].Stage);
        Assert.Equal("arch", delivered[1].Stage);
    }

    // ---- Architecture mapping ----

    [Fact]
    public void MapArchToRid_X86_64()
    {
        Assert.Equal("linux-x64", WorkspaceConnection.MapArchToRid("x86_64"));
    }

    [Fact]
    public void MapArchToRid_Aarch64()
    {
        Assert.Equal("linux-arm64", WorkspaceConnection.MapArchToRid("aarch64"));
    }

    [Fact]
    public void MapArchToRid_Unsupported_Throws()
    {
        Assert.Throws<PlatformNotSupportedException>(
            () => WorkspaceConnection.MapArchToRid("mips64"));
    }

    // ---- ServerDeployment compatibility checks ----

    [Fact]
    public void IsDotNetCompatible_Version10_ReturnsTrue()
    {
        Assert.True(Utilities.ServerDeployment.IsDotNetCompatible("10.0.100"));
    }

    [Fact]
    public void IsDotNetCompatible_Version8_ReturnsFalse()
    {
        Assert.False(Utilities.ServerDeployment.IsDotNetCompatible("8.0.300"));
    }

    [Fact]
    public void IsDotNetCompatible_Missing_ReturnsFalse()
    {
        Assert.False(Utilities.ServerDeployment.IsDotNetCompatible("MISSING"));
    }

    [Fact]
    public void IsDotNetCompatible_Empty_ReturnsFalse()
    {
        Assert.False(Utilities.ServerDeployment.IsDotNetCompatible(""));
    }

    // ---- Daemon status: one snippet, one interpretation, verbatim strings ----
    // The doctor's value IS these strings + fix action ids. They are asserted literally so a
    // future de-duplication cannot quietly reword them.

    [Fact]
    public void DaemonStatusScript_ResolvesSocketAndChecksOwningPid()
    {
        // The socket/PID staleness check exists exactly once and both transports run it.
        Assert.Contains("XDG_RUNTIME_DIR", ConnectionDoctor.DaemonStatusScript);
        Assert.Contains("/tmp/beagle-term-$(id -un)", ConnectionDoctor.DaemonStatusScript);
        Assert.Contains("SOCK=\"$_BD/session-server.sock\"", ConnectionDoctor.DaemonStatusScript);
        Assert.Contains("kill -0 \"$_PID\"", ConnectionDoctor.DaemonStatusScript);
    }

    [Fact]
    public void DoctorScripts_AreBuiltFromTheConnectPathsOwnLayoutAndStaleRule()
    {
        // The doctor kept private copies of both and they drifted: its status called a socket
        // with no pid file STALE, and its cleanup then removed that socket unconditionally —
        // the removal the connect path stopped doing because it orphaned live daemons.
        Assert.StartsWith(RemoteConnectionBase.RemoteSocketPathPrologue, ConnectionDoctor.DaemonStatusScript);
        Assert.StartsWith(RemoteConnectionBase.RemoteSocketPathPrologue, ConnectionDoctor.CleanSocketScript);
        Assert.Contains(RemoteConnectionBase.RemoteStaleSocketCleanupScript, ConnectionDoctor.CleanSocketScript);
    }

    [Fact]
    public void CleanSocketScript_NeverRemovesASocketUnconditionally()
    {
        // Every `rm` of the socket itself is behind the stale rule's evidence; the only
        // unconditional removal is of the leftovers once the socket is already gone.
        var afterStaleRule = ConnectionDoctor.CleanSocketScript[
            (ConnectionDoctor.CleanSocketScript.IndexOf(
                RemoteConnectionBase.RemoteStaleSocketCleanupScript, StringComparison.Ordinal)
             + RemoteConnectionBase.RemoteStaleSocketCleanupScript.Length)..];
        Assert.DoesNotContain("rm -f \"$SOCK\"", afterStaleRule);
        Assert.Contains("echo KEPT", afterStaleRule);
    }

    [Fact]
    public void DaemonStatusScript_ASocketWithoutAPidFile_IsUnverifiedNotStale()
    {
        var script = ConnectionDoctor.DaemonStatusScript;
        var unverified = script.IndexOf("[ -z \"$_PID\" ]; then echo UNVERIFIED", StringComparison.Ordinal);
        var stale = script.IndexOf("echo STALE", StringComparison.Ordinal);
        Assert.True(unverified >= 0, "a missing pid file must be reported as UNVERIFIED");
        Assert.True(unverified < stale, "the missing-pid case must be decided before STALE can be");
    }

    [Fact]
    public void InterpretDaemonStatus_Unverified_DoesNotOfferToRemoveTheSocket()
    {
        var r = ConnectionDoctor.InterpretDaemonStatus("UNVERIFIED");
        Assert.Equal("daemon", r.Stage);
        Assert.Equal(DiagnosticStatus.Warning, r.Status);
        Assert.NotEqual("clean-socket", r.FixAction);
    }

    [Fact]
    public void InterpretDaemonStatus_Running_ReportsPid()
    {
        var r = ConnectionDoctor.InterpretDaemonStatus("RUNNING:4242");
        Assert.Equal("daemon", r.Stage);
        Assert.Equal(DiagnosticStatus.Ok, r.Status);
        Assert.Equal("Daemon running (PID 4242)", r.Message);
        Assert.Null(r.Fix);
        Assert.Null(r.FixAction);
    }

    [Fact]
    public void InterpretDaemonStatus_Stale_OffersCleanSocket()
    {
        var r = ConnectionDoctor.InterpretDaemonStatus("STALE");
        Assert.Equal("daemon", r.Stage);
        Assert.Equal(DiagnosticStatus.Warning, r.Status);
        Assert.Equal("Stale socket found (daemon crashed); socket needs cleanup", r.Message);
        Assert.Equal("Clean stale socket and restart daemon", r.Fix);
        Assert.Equal("clean-socket", r.FixAction);
    }

    [Fact]
    public void InterpretDaemonStatus_Stopped_OffersRestartDaemon()
    {
        var r = ConnectionDoctor.InterpretDaemonStatus("STOPPED");
        Assert.Equal("daemon", r.Stage);
        Assert.Equal(DiagnosticStatus.Warning, r.Status);
        Assert.Equal("Daemon not running", r.Message);
        Assert.Equal("Start daemon (will happen automatically on next connect)", r.Fix);
        Assert.Equal("restart-daemon", r.FixAction);
    }

    [Fact]
    public void InterpretDaemonStatus_UnknownOutput_TreatedAsStopped()
    {
        // Anything that is not RUNNING:/STALE falls through to "not running" — including
        // an empty line from a shell that produced no output.
        var r = ConnectionDoctor.InterpretDaemonStatus("");
        Assert.Equal("Daemon not running", r.Message);
        Assert.Equal("restart-daemon", r.FixAction);
    }

    // ---- Recording transport (shared with WorkspaceMessageHandlerTests pattern) ----

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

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
