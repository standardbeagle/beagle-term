using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

// Same namespace as the rest of this directory. BeagleTerm.Tests.Copilot is excluded from the
// fast gate wholesale (it holds the SDK-backed suites); this class is an in-process TCP server
// test like its siblings and runs in the `tman test` tier under Category=Integration.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Tests for CopilotRpcHandler via the local TCP SessionServer.
/// These test the RPC routing and error handling; actual SDK calls require
/// a running Copilot CLI and are covered by CopilotServiceIntegrationTests.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class CopilotRpcHandlerTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private DaemonWireClient _wire = null!;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9102);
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
    /// <c>$/progress</c> heartbeat, and never an unbounded read that hangs the run.
    /// </summary>
    private Task<JsonElement> SendRequestAsync(string method, object? parameters = null)
        => _wire.RequestAsync(method, parameters);

    [Fact]
    public async Task UnknownCopilotMethod_ReturnsMethodNotFound()
    {
        var response = await SendRequestAsync("copilot.nonexistent");

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.MethodNotFound, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new { content = "hello" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_MissingContent_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new { sessionId = "nonexistent" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new
        {
            sessionId = "does-not-exist",
            content = "hello"
        });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("not found", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CopilotAbort_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.abort", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotAbort_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.abort", new { sessionId = "unknown" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotKill_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.kill", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotKill_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.kill", new { sessionId = "unknown" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }
}

/// <summary>
/// Pins the attach ordering the GUI depends on, mirroring the ACP assertion in
/// <c>AcpReconnectSurvivalTests.ReattachingReplaysWhatTheAgentSaidWhileTheGuiWasGone</c>:
/// the synthesized <c>copilot.created</c>, bound to THIS attach's correlation id, must precede
/// the replayed backlog — the frontend binds its sessionId on created and drops notifications
/// for sessions it has not been told about, so the order is load bearing, not cosmetic.
/// The journal is seeded directly so no Copilot SDK/subprocess is involved.
/// </summary>
public sealed class CopilotAttachOrderingTests
{
    [Fact]
    public async Task Attach_EmitsCreatedWithThisAttachsCorrelationId_BeforeTheReplay()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        var buffered = JsonRpcProtocol.SerializeNotification(
            "copilot.delta", new { sessionId = "att-1", content = "while-away" });
        handler.SeedDetachedJournalSessionForTest("att-1", "gpt-4.1", buffered);

        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var request = JsonRpcProtocol.TryParseRequest(
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"att-1","correlationId":"corr-2"}}""")!;
        await handler.HandleAsync("copilot.attach", client, request, CancellationToken.None);

        var lines = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

        // [0] the response, [1] the synthesized created bound to THIS attach, [2] the backlog.
        Assert.True(lines[0].TryGetProperty("id", out var id) && id.GetInt32() == 1,
            "the response must precede everything, so the GUI's request settles first");
        Assert.Equal("copilot.created", lines[1].GetProperty("method").GetString());
        Assert.Equal("corr-2", lines[1].GetProperty("params").GetProperty("correlationId").GetString());
        Assert.Equal("copilot.delta", lines[2].GetProperty("method").GetString());
        Assert.Contains("while-away", lines[2].GetProperty("params").GetProperty("content").GetString());
    }

    /// <summary>
    /// The copilot half of <c>AcpJournalRegressionTests.AnAttachAfterAnAbandonedReplay_…</c>: an
    /// attach that finds this client's earlier replay window still open (abandoned — attaches are
    /// serialised, so it is not running) is announced under its own id, replays, states what is
    /// live, and reopens live delivery.
    /// </summary>
    [Fact]
    public async Task AnAttachAfterAnAbandonedReplay_IsAnnouncedReplayedAndReopensLiveDelivery()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients);
        handler.SeedDetachedJournalSessionForTest("att-2", "gpt-4.1", JsonRpcProtocol.SerializeNotification(
            "copilot.delta", new { sessionId = "att-2", content = "history" }));
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        clients[client.Id] = client;
        handler.OpenAbandonedReplayForTest("att-2", client.Id);

        var request = JsonRpcProtocol.TryParseRequest(
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"att-2","correlationId":"corr-retry"}}""")!;
        await handler.HandleAsync("copilot.attach", client, request, CancellationToken.None);
        handler.SendToOwnerForTest("att-2", "copilot.delta", new { sessionId = "att-2", content = "live" });

        var deadline = DateTime.UtcNow.AddSeconds(5);
        List<string> lines;
        while (true)
        {
            lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (lines.Any(l => l.Contains("\"live\"", StringComparison.Ordinal))) break;
            Assert.True(DateTime.UtcNow < deadline, "never delivered:\n" + string.Join("\n", lines));
            await Task.Delay(20);
        }
        var created = lines.FindIndex(l => l.Contains("copilot.created", StringComparison.Ordinal)
                                           && l.Contains("corr-retry", StringComparison.Ordinal));
        var history = lines.FindIndex(l => l.Contains("\"history\"", StringComparison.Ordinal));
        var attached = lines.FindIndex(l => l.Contains("copilot.attached", StringComparison.Ordinal));
        var live = lines.FindIndex(l => l.Contains("\"live\"", StringComparison.Ordinal));
        Assert.True(created >= 0 && created < history && history < attached && attached < live,
            string.Join("\n", lines));
    }
}

/// <summary>
/// Copilot never marked a session exited — ACP and AI did — so <c>PruneExitedSessions</c> was a
/// no-op for it and a dead chat stayed in the journal for the daemon's lifetime. The shutdown
/// path is driven through its test seam; no SDK/subprocess is involved.
/// </summary>
public sealed class CopilotSessionExitTests
{
    private static async Task<List<JsonElement>> CallAsync(CopilotRpcHandler handler, string json)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var request = JsonRpcProtocol.TryParseRequest(json)!;
        await handler.HandleAsync(request.Method, client, request, CancellationToken.None);

        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task AShutDownSessionIsMarkedExited_AndTheSweepPrunesIt()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-1", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-1", content = "x" }));

        // Nothing has exited yet, so a sweep with a cutoff in the future must keep it.
        Assert.Equal(0, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));

        handler.SimulateSessionShutdownForTest("gone-1");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":1,"method":"copilot.list"}""");
        var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
        Assert.True(entry.GetProperty("exited").GetBoolean(),
            "copilot.list must report the session as exited, not still running");

        // Kept, not dropped, so a reattaching client is told; the sweep is what drops it.
        Assert.Equal(1, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(0, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));
    }

    /// <summary>
    /// A shutdown belongs to the SDK session that raised it. It was handled by id alone, so the
    /// late shutdown of a session already gone — the one its own dispose raises during
    /// <c>copilot.kill</c>, or a killed predecessor's under an id a restart reused — tore down
    /// whatever lived under that id now, and announced a second <c>copilot.exited</c>.
    /// </summary>
    [Fact]
    public async Task AShutdownRaisedByASessionNoLongerLive_LeavesTheIdsCurrentSessionAlone()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedOwnedNullSessionForTest("re-1", "window-a");

        handler.SimulateStaleSessionShutdownForTest("re-1");

        Assert.True(handler.SessionStateForTest("re-1").Live, "the current session's live handle was removed");
        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":1,"method":"copilot.list"}""");
        var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
        Assert.False(entry.GetProperty("exited").GetBoolean());
        Assert.Equal(0, entry.GetProperty("bufferedNotifications").GetInt32());
    }

    /// <summary>
    /// Security rule 3: a turn error the SDK reports names whatever it failed on — a path under
    /// the user's home, a token file, an internal endpoint — and went to the client verbatim. It
    /// goes through the same filter ACP's turn errors do, and the original is logged.
    /// </summary>
    [Fact]
    public async Task ASessionError_ReachesTheClientAsAllowlistedText()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients);
        var output = new MemoryStream();
        await using var owner = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        clients[owner.Id] = owner;
        handler.SeedOwnedNullSessionForTest("err-1", owner.Id);
        handler.MarkCreatedForTest("err-1");

        handler.RaiseSessionEventForTest("err-1", new GitHub.Copilot.SDK.SessionErrorEvent
        {
            Data = new GitHub.Copilot.SDK.SessionErrorData
            {
                ErrorType = "io",
                Message = "EACCES: open '/home/alice/.copilot/token.json'",
            },
        });

        var deadline = DateTime.UtcNow.AddSeconds(5);
        JsonElement error;
        while (true)
        {
            var line = Encoding.UTF8.GetString(output.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Contains("copilot.error", StringComparison.Ordinal));
            if (line is not null) { error = JsonDocument.Parse(line).RootElement.Clone(); break; }
            Assert.True(DateTime.UtcNow < deadline, "copilot.error was never sent");
            await Task.Delay(20);
        }
        var text = error.GetProperty("params").GetProperty("error").GetString();
        Assert.DoesNotContain("alice", text);
        Assert.DoesNotContain("token", text);
        Assert.Equal(BeagleTerm.Acp.AcpService.PublicFailureText(new InvalidOperationException("x")), text);
    }

    [Fact]
    public async Task ShutdownIsReplayedToADetachedOwnerOnAttach()
    {
        // The owner was disconnected when the session died. The exit must be in the transcript
        // it gets back, or the GUI shows a chat that is silently dead.
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-2", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-2", content = "x" }));
        handler.SimulateSessionShutdownForTest("gone-2");

        var lines = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"gone-2","correlationId":"c"}}""");

        Assert.True(lines[0].GetProperty("result").GetProperty("exited").GetBoolean());
        Assert.Contains(lines, l =>
            l.TryGetProperty("method", out var m) && m.GetString() == "copilot.exited");
    }

    [Fact]
    public async Task AFailedCreateReusingALiveIdDoesNotForgetTheLiveSession()
    {
        // Both maps are keyed by a client-chosen id. A create that reuses a live session's id
        // and fails late (client start, CreateSessionAsync) used to roll back unconditionally
        // and Forget the OTHER session: gone from copilot.list, attach said missing, its SDK
        // handle still running. Whether the create fails at client start (no CLI on this box)
        // or at the id collision (CLI present), the live entry must survive.
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("dup-1", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "dup-1", content = "x" }));

        var create = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.create","params":{"sessionId":"dup-1"}}""");
        Assert.True(create[0].TryGetProperty("error", out _), "the create must be refused, not silently succeed");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
        var ids = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Select(s => s.GetProperty("sessionId").GetString()).ToList();
        Assert.Contains("dup-1", ids);
    }

    [Fact]
    public async Task KillingAnAlreadyExitedSessionForgetsItInsteadOfFailing()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-3", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-3", content = "x" }));
        handler.SimulateSessionShutdownForTest("gone-3");

        var kill = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.kill","params":{"sessionId":"gone-3"}}""");
        Assert.True(kill[0].TryGetProperty("result", out _), "closing an exited chat is not an error");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
        Assert.Empty(list[0].GetProperty("result").GetProperty("sessions").EnumerateArray());
    }
}

/// <summary>
/// Copilot had no ownership checks at all: any authenticated client could send into, abort or
/// kill another window's chat by id. These pin the same contract <c>acp.input</c> /
/// <c>acp.abort</c> / <c>acp.close</c> keep (see <c>OwnershipGuard</c>). No SDK is involved:
/// the session is seeded with a live-handle wrapper and no SDK session behind it.
/// </summary>
public sealed class CopilotOwnershipTests
{
    private static ServerClient NewClient(MemoryStream output) =>
        new(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

    private static async Task<List<JsonElement>> CallAsync(CopilotRpcHandler handler, ServerClient client,
        MemoryStream output, string json)
    {
        output.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(json)!;
        await handler.HandleAsync(request.Method, client, request, CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();
    }

    [Theory]
    [InlineData("copilot.send", """{"sessionId":"held-1","content":"hi"}""")]
    [InlineData("copilot.abort", """{"sessionId":"held-1"}""")]
    [InlineData("copilot.kill", """{"sessionId":"held-1"}""")]
    public async Task AnotherClientCannotActOnASessionItDoesNotHold(string method, string rawParams)
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedOwnedNullSessionForTest("held-1", "window-a");
        var output = new MemoryStream();
        await using var intruder = NewClient(output);

        var reply = await CallAsync(handler, intruder, output,
            $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{rawParams}}}""");

        var error = reply[0].GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal("window-a", error.GetProperty("data").GetProperty("holderClientId").GetString());

        // Refused means untouched: still listed, still held by its owner, still running.
        var list = await CallAsync(handler, intruder, output,
            """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
        var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
        Assert.Equal("held-1", entry.GetProperty("sessionId").GetString());
        Assert.True(entry.GetProperty("attached").GetBoolean());
        Assert.False(entry.GetProperty("exited").GetBoolean());
    }

    [Fact]
    public async Task NamingTheHolderInForceOverridesTheRefusal()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedOwnedNullSessionForTest("held-2", "window-a");
        var output = new MemoryStream();
        await using var other = NewClient(output);

        var kill = await CallAsync(handler, other, output,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.kill","params":{"sessionId":"held-2","force":"window-a"}}""");
        Assert.True(kill[^1].TryGetProperty("result", out _));
    }

    /// <summary>
    /// Attach is the takeover the destructive methods were already protected from: a second
    /// window may not take a chat a live window holds without naming it, and the window that
    /// loses one is told — it used to keep showing a conversation it would never hear from again.
    /// </summary>
    [Fact]
    public async Task AttachDoesNotTakeAHeldSession_UntilTheHolderIsNamed_AndThenTellsIt()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients);
        var ownerOutput = new MemoryStream();
        await using var owner = NewClient(ownerOutput);
        clients[owner.Id] = owner;
        handler.SeedOwnedNullSessionForTest("held-3", owner.Id);
        var output = new MemoryStream();
        await using var second = NewClient(output);
        clients[second.Id] = second;

        var refused = await CallAsync(handler, second, output,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"held-3"}}""");
        var error = Assert.Single(refused).GetProperty("error");
        Assert.Equal(AttachTakeover.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal(owner.Id, error.GetProperty("data").GetProperty("holderClientId").GetString());
        Assert.Equal(0, ownerOutput.Length);

        var taken = await CallAsync(handler, second, output,
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"copilot.attach\",\"params\":{\"sessionId\":\"held-3\",\"takeover\":\""
            + owner.Id + "\"}}");
        Assert.True(taken[0].TryGetProperty("result", out _));

        var told = JsonDocument.Parse(Encoding.UTF8.GetString(ownerOutput.ToArray()).Trim()).RootElement;
        Assert.Equal("copilot.displaced", told.GetProperty("method").GetString());
        Assert.Equal("held-3", told.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Equal(second.Id, told.GetProperty("params").GetProperty("byClientId").GetString());
    }

    /// <summary>
    /// A holder whose read loop has ended is no holder, although it stays registered until its
    /// disconnect cleanup finishes (a 5s handler drain plus this surface's own awaited cleanup).
    /// The restore that arrives in that window used to be refused "another client holds this
    /// session" and offered a takeover against a client that would never send another byte.
    /// </summary>
    [Fact]
    public async Task AttachTakesASessionWhoseHolderStoppedReading_WithoutNamingIt()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients);
        var ownerOutput = new MemoryStream();
        await using var owner = NewClient(ownerOutput);
        clients[owner.Id] = owner;
        handler.SeedOwnedNullSessionForTest("held-4", owner.Id);
        owner.MarkReadLoopEnded();

        var output = new MemoryStream();
        await using var restorer = NewClient(output);
        clients[restorer.Id] = restorer;
        var attached = await CallAsync(handler, restorer, output,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"held-4","correlationId":"c"}}""");

        Assert.True(attached[0].TryGetProperty("result", out _), attached[0].GetRawText());
        Assert.Equal(restorer.Id, handler.SessionStateForTest("held-4").Owner);
    }

    /// <summary>
    /// A client disconnect releases a chat panel's session (it is restored later by attach) but
    /// ENDS an ephemeral one: nothing records or restores an <c>/ai</c> one-shot, so detached it
    /// ran on unseen until the daemon restarted — one leaked SDK session per interrupted /ai.
    /// </summary>
    [Fact]
    public async Task ClientDisconnect_EndsAnEphemeralSession_AndOnlyDetachesAChatSession()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedOwnedNullSessionForTest("ai-oneshot", "window-a", ephemeral: true);
        handler.SeedOwnedNullSessionForTest("chat-panel", "window-a");
        handler.SeedOwnedNullSessionForTest("other-window-oneshot", "window-b", ephemeral: true);

        await handler.CleanupClient("window-a").WaitAsync(TimeSpan.FromSeconds(30));

        var oneShot = handler.SessionStateForTest("ai-oneshot");
        Assert.False(oneShot.Live, "the one-shot's live handle survived its client");
        Assert.False(oneShot.Journaled, "the one-shot is still listed, so it can never be swept");

        // Ownership is not lifetime for the chat: released, not ended.
        var chat = handler.SessionStateForTest("chat-panel");
        Assert.True(chat.Live);
        Assert.True(chat.Journaled);
        Assert.Null(chat.Owner);

        // Another client's one-shot is not this disconnect's business.
        var other = handler.SessionStateForTest("other-window-oneshot");
        Assert.True(other.Live);
        Assert.Equal("window-b", other.Owner);
    }

    [Fact]
    public async Task ADetachedSessionIsKillableByAnyone()
    {
        // No holder is the reattach contract, not a hole: an abandoned chat must stay closable.
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("loose-1", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "loose-1", content = "x" }));
        handler.SimulateSessionShutdownForTest("loose-1");
        var output = new MemoryStream();
        await using var anyone = NewClient(output);

        var kill = await CallAsync(handler, anyone, output,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.kill","params":{"sessionId":"loose-1"}}""");
        Assert.True(kill[0].TryGetProperty("result", out _));
    }

    [Fact]
    public async Task AFailedCreateOverAnExitedSessionKeepsItsEntryAndTranscript()
    {
        // A restart of an exited chat whose create then fails (CLI missing, signed out) used to
        // Forget the old entry — deleting its transcript — BEFORE the client was even started.
        var root = Path.Combine(Path.GetTempPath(), $"beagle-copilot-create-{Guid.NewGuid():N}");
        try
        {
            await using var store = new TranscriptStore(root);
            var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>(), store)
            {
                CreateReservedForTest = () => throw new InvalidOperationException("copilot CLI not found"),
            };
            handler.SeedDetachedJournalSessionForTest("restart-1", "gpt-4.1",
                JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "restart-1", content = "keep-me" }));
            handler.SimulateSessionShutdownForTest("restart-1");
            await store.FlushAsync();

            var output = new MemoryStream();
            await using var client = NewClient(output);
            var create = await CallAsync(handler, client, output,
                """{"jsonrpc":"2.0","id":1,"method":"copilot.create","params":{"sessionId":"restart-1"}}""");
            Assert.True(create[0].TryGetProperty("error", out _));

            var list = await CallAsync(handler, client, output,
                """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
            var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
            Assert.Equal("restart-1", entry.GetProperty("sessionId").GetString());
            Assert.True(entry.GetProperty("exited").GetBoolean());

            await store.FlushAsync();
            var transcript = await store.LoadAsync("copilot", "restart-1");
            Assert.NotNull(transcript);
            Assert.Contains(transcript!.Lines, l => l.Contains("keep-me"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AKillWhoseTranscriptDeleteIsRejectedLeavesAnExitedEntry()
    {
        var root = Path.Combine(Path.GetTempPath(), $"beagle-copilot-kill-{Guid.NewGuid():N}");
        try
        {
            await using var store = new TranscriptStore(root, queueCapacity: 3);
            var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>(), store);
            var output = new MemoryStream();
            await using var owner = NewClient(output);
            handler.SeedOwnedNullSessionForTest("kill-1", owner.Id);
            await store.FlushAsync();

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Occupy the single writer, then fill the queue, so the kill's Delete is refused.
            store.UpdateHeader("copilot", "kill-1", header =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return header;
            });
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                store.Append("copilot", "kill-1", "queued");
                store.Append("copilot", "kill-1", "queued-two");
                store.UpdateHeader("copilot", "kill-1", header => { drained.TrySetResult(); return header; });

                var kill = await CallAsync(handler, owner, output,
                    """{"jsonrpc":"2.0","id":1,"method":"copilot.kill","params":{"sessionId":"kill-1"}}""");
                Assert.True(kill[^1].TryGetProperty("error", out _));

                var list = await CallAsync(handler, owner, output,
                    """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
                var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
                Assert.True(entry.GetProperty("exited").GetBoolean(),
                    "a killed session whose transcript delete was refused must list as exited, not running");
                Assert.False(handler.HasRunningAgents);
            }
            finally { release.Set(); }

            await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var retry = await CallAsync(handler, owner, output,
                """{"jsonrpc":"2.0","id":3,"method":"copilot.kill","params":{"sessionId":"kill-1"}}""");
            Assert.True(retry[^1].TryGetProperty("result", out _));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
