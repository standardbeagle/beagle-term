using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// The tmux contract for <c>/acp</c>, end to end against a real (mock) agent process.
///
/// <para>
/// <c>AcpRpcHandler.CleanupClient</c> used to call <c>_acp.CloseSession</c> for every session a
/// disconnecting client owned, so a GUI reload, a page refresh or a VPN blip killed the running
/// agent — while the PTY sessions and PTY processes on the same daemon survived by design,
/// because those paths detach instead. These tests pin the corrected behaviour at the level a
/// user experiences it: drop the connection, come back on a new one, find the agent still there
/// with everything it said while you were gone.
/// </para>
/// <para>
/// The agent is <c>Fixtures/mock-acp.js</c> — the same fixture the lifecycle tests use — so this
/// exercises the real handler, a real <c>AcpService</c> and a real child process, and skips
/// rather than lying when node is unavailable (see the testing rule in AGENTS.md: infra tests
/// must never silently pass).
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpReconnectSurvivalTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9107);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    /// <summary>One client connection, disposable so a test can drop it the way a GUI does.</summary>
    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }

        /// <summary>
        /// Notifications read while waiting for a reply, kept rather than discarded.
        ///
        /// <para>
        /// Load bearing: <c>acp.input</c> only replies when the TURN ENDS
        /// (<c>AcpService.SendMessageAsync</c> awaits <c>session/prompt</c>), so every delta and
        /// the idle arrive BEFORE its response. A reader that skipped past them to find the reply
        /// would throw away the very output the test is about and then hang waiting for it again.
        /// </para>
        /// </summary>
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));

        // Buffer, never discard, anything that interleaves with the reply — see Conn.Notifications.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.GetInt32() == id)
                return el;
            if (el.TryGetProperty("method", out _)) conn.Notifications.Add(el);
        }
    }

    /// <summary>
    /// Every notification seen on this connection up to and including <paramref name="method"/>,
    /// drawing on what earlier reads already buffered before going back to the socket.
    /// </summary>
    private static async Task<List<JsonElement>> ReadUntilAsync(
        Conn conn, string method, int timeoutSeconds = 30)
    {
        static bool Is(JsonElement e, string m)
            => e.TryGetProperty("method", out var x) && x.GetString() == m;

        if (conn.Notifications.Any(e => Is(e, method)))
            return conn.Notifications;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (!el.TryGetProperty("method", out _)) continue;
            conn.Notifications.Add(el);
            if (Is(el, method)) return conn.Notifications;
        }
    }

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;

        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "node",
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

    [SkippableFact]
    public async Task AnAgentSurvivesTheDisconnectOfTheClientThatStartedIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        var created = await RequestAsync(first, "acp.create", new
        {
            sessionId = "survive-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });
        Assert.False(created.TryGetProperty("error", out _), "create must succeed");

        // The GUI goes away — a reload, a crash, a dropped VPN. This is the moment that used to
        // kill the agent.
        await first.DisposeAsync();

        var second = await ConnectAsync();

        // The daemon learns of the disconnect when its read loop sees EOF, which is not
        // synchronous with the client's dispose; the second client's list can land first. Poll
        // for the detach rather than assert the race — what is pinned is that it HAPPENS, and
        // that the agent is still there when it does.
        JsonElement session = default;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var listed = await RequestAsync(second, "acp.list");
            var sessions = listed.GetProperty("result").GetProperty("sessions").EnumerateArray().ToList();
            session = Assert.Single(sessions, s => s.GetProperty("sessionId").GetString() == "survive-1");
            if (!session.GetProperty("attached").GetBoolean() || DateTime.UtcNow > deadline) break;
            await Task.Delay(50);
        }
        Assert.False(session.GetProperty("attached").GetBoolean(), "it must be detached, not owned by a dead client");
        Assert.False(session.GetProperty("exited").GetBoolean(), "the agent must still be running");
    }

    [SkippableFact]
    public async Task ReattachingReplaysWhatTheAgentSaidWhileTheGuiWasGone()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "replay-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });

        // Ask something, wait until the agent has actually begun answering, then vanish mid-turn.
        // Waiting for the first delta is what makes this deterministic rather than a race with
        // the daemon's read loop: it proves the prompt was dispatched, so the rest of the turn is
        // guaranteed to be produced with nobody listening.
        await first.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(
            Interlocked.Increment(ref _requestId), "acp.input",
            new { sessionId = "replay-1", content = "while-away" }));
        await ReadUntilAsync(first, "acp.delta");
        await first.DisposeAsync();

        var second = await ConnectAsync();
        var attached = await RequestAsync(second, "acp.attach", new
        {
            sessionId = "replay-1",
            correlationId = "corr-2",
        });
        Assert.False(attached.TryGetProperty("error", out _), "attach must succeed");

        // created first, bound to THIS attach's correlation id, then the backlog — the frontend
        // drops notifications for a session it has not been told about, so the order is load
        // bearing, not cosmetic.
        var stream = await ReadUntilAsync(second, "acp.idle");
        var methods = stream
            .Where(e => e.TryGetProperty("method", out _))
            .Select(e => e.GetProperty("method").GetString()!)
            .ToList();

        Assert.Equal("acp.created", methods[0]);
        Assert.Equal("corr-2", stream[0].GetProperty("params").GetProperty("correlationId").GetString());

        var deltas = stream
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
            .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
            .ToList();
        Assert.Contains(deltas, d => d.Contains("while-away", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AReattachedSessionAcceptsInputAgain()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "usable-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });
        await first.DisposeAsync();

        var second = await ConnectAsync();
        await RequestAsync(second, "acp.attach", new { sessionId = "usable-1", correlationId = "corr-2" });

        // Surviving is only half of it — a restored chat the user cannot type into is a
        // screenshot, not a session.
        var sent = await RequestAsync(second, "acp.input",
            new { sessionId = "usable-1", content = "after-reattach" });
        Assert.False(sent.TryGetProperty("error", out _), "input must reach the reattached agent");

        var stream = await ReadUntilAsync(second, "acp.idle");
        var deltas = stream
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
            .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
            .ToList();
        Assert.Contains(deltas, d => d.Contains("after-reattach", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttachingASessionThatDoesNotExist_ReportsNotFound()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.attach", new { sessionId = "never-existed" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("not found", error.GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AttachingWithoutASessionId_ReportsInvalidParams()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.attach", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("sessionId", error.GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListingWithNoSessions_AnswersWithAnEmptyList()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.list");

        Assert.Empty(response.GetProperty("result").GetProperty("sessions").EnumerateArray());
    }

    // --- A turn must never hold the request chain ---------------------------------------------
    // Every acp.* request for a session is dispatched on one serial chain. acp.input used to
    // await the whole turn before replying, and a turn blocks for as long as a permission prompt
    // goes unanswered — so the permission reply, the abort and the close all queued behind the
    // very turn they were needed to unblock. The first turn (from acp.create) was fired without
    // awaiting, which is why this only ever bit the SECOND prompt and looked intermittent.

    private static string PermissionRequestId(IEnumerable<JsonElement> stream)
    {
        var req = stream.First(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.permissionRequest");
        var raw = req.GetProperty("params").GetProperty("request").GetString()!;
        return JsonDocument.Parse(raw).RootElement.GetProperty("requestId").GetString()!;
    }

    private static List<string> Deltas(IEnumerable<JsonElement> stream) => stream
        .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
        .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
        .ToList();

    [SkippableFact]
    public async Task APermissionAskedByASecondTurn_CanBeAnsweredWhileThatTurnIsRunning()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "perm-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });

        // The request that carries the prompt is answered when the agent ACCEPTS it, not when
        // the turn ends — the turn is about to block on us.
        var accepted = await RequestAsync(conn, "acp.input", new { sessionId = "perm-1", content = "/permission" });
        Assert.False(accepted.TryGetProperty("error", out _), "input must be accepted, not awaited to the end");

        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));

        // This is the request that used to queue behind acp.input forever.
        var answered = await RequestAsync(conn, "acp.permissionResponse",
            new { sessionId = "perm-1", requestId, optionId = "allow" });
        Assert.False(answered.TryGetProperty("error", out _), "the answer must be delivered");

        var stream = await ReadUntilAsync(conn, "acp.idle");
        // The mock reports the reply's outcome ("ok" for any non-error reply) — see mock-acp.js.
        Assert.Contains(Deltas(stream), d => d.Contains("PERMISSION: ok", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AbortWhileATurnIsBlockedOnAPermission_EndsTheTurn()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "abort-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "abort-1", content = "/permission" });
        await ReadUntilAsync(conn, "acp.permissionRequest");

        var aborted = await RequestAsync(conn, "acp.abort", new { sessionId = "abort-1" });
        Assert.False(aborted.TryGetProperty("error", out _));

        // The released permission lets the mock finish its turn; idle proves the chain moved.
        await ReadUntilAsync(conn, "acp.idle");
    }

    [SkippableFact]
    public async Task ASecondPromptWhileOneIsRunning_IsRefusedWithoutDisturbingTheFirst()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "busy-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));

        var refused = await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "second" });
        Assert.True(refused.TryGetProperty("error", out var error), "ACP allows one prompt per session");
        Assert.Contains("still answering", error.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "busy-1", requestId, optionId = "allow" });
        var stream = await ReadUntilAsync(conn, "acp.idle");
        Assert.DoesNotContain(Deltas(stream), d => d.Contains("Echo: second", StringComparison.Ordinal));

        // And the session is free again once the first turn ended.
        var next = await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "third" });
        Assert.False(next.TryGetProperty("error", out _));
    }

    [SkippableFact]
    public async Task AnsweringAPermissionThatIsNoLongerWaiting_IsAnError()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "stale-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "stale-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));
        await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "stale-1", requestId, optionId = "allow" });
        await ReadUntilAsync(conn, "acp.idle");

        // A second click on a prompt already answered: the chat has dismissed its dialog, and
        // "ok" would tell it something happened when nothing did.
        var again = await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "stale-1", requestId, optionId = "allow" });
        Assert.True(again.TryGetProperty("error", out var error));
        Assert.Contains("no longer waiting", error.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    // --- Reattach restates what is live ---------------------------------------------------------
    // The replay is history: a permission request in it was answered long ago, an idle in it
    // ended a turn that may since have restarted. acp.attached, after the replay, is the one
    // statement of the present — whether a turn is running, and which prompts still wait.

    [SkippableFact]
    public async Task ReattachingMidTurn_RestatesTheOpenPermissionAndTheRunningTurn()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "live-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(first, "acp.input", new { sessionId = "live-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(first, "acp.permissionRequest"));
        await first.DisposeAsync();

        var second = await ConnectAsync();
        await using var secondLifetime = second;
        await RequestAsync(second, "acp.attach", new { sessionId = "live-1", correlationId = "corr-2" });
        var stream = await ReadUntilAsync(second, "acp.attached");

        var attached = stream.Last(e => e.GetProperty("method").GetString() == "acp.attached").GetProperty("params");
        Assert.Equal("corr-2", attached.GetProperty("correlationId").GetString());
        Assert.True(attached.GetProperty("busy").GetBoolean(), "the turn is still blocked on the prompt");
        Assert.Contains(requestId, attached.GetProperty("pendingPermissionIds").EnumerateArray().Select(e => e.GetString()));

        // The replayed request precedes it — history first, then the present.
        var order = stream.Select(e => e.GetProperty("method").GetString()).ToList();
        Assert.True(order.IndexOf("acp.permissionRequest") < order.IndexOf("acp.attached"));

        // And the new owner can answer it.
        var answered = await RequestAsync(second, "acp.permissionResponse", new { sessionId = "live-1", requestId, optionId = "allow" });
        Assert.False(answered.TryGetProperty("error", out _));
        await ReadUntilAsync(second, "acp.idle");
    }

    [SkippableFact]
    public async Task ReattachingAnIdleSession_ReportsNothingPending()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "idle-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(first, "acp.input", new { sessionId = "idle-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(first, "acp.permissionRequest"));
        await RequestAsync(first, "acp.permissionResponse", new { sessionId = "idle-1", requestId, optionId = "allow" });
        await ReadUntilAsync(first, "acp.idle");
        await first.DisposeAsync();

        var second = await ConnectAsync();
        await using var secondLifetime = second;
        await RequestAsync(second, "acp.attach", new { sessionId = "idle-1", correlationId = "corr-2" });
        var stream = await ReadUntilAsync(second, "acp.attached");

        // The answered prompt is replayed (it is history) but not restated as live.
        Assert.Contains(stream, e => e.GetProperty("method").GetString() == "acp.permissionRequest");
        var attached = stream.Last(e => e.GetProperty("method").GetString() == "acp.attached").GetProperty("params");
        Assert.False(attached.GetProperty("busy").GetBoolean());
        Assert.Empty(attached.GetProperty("pendingPermissionIds").EnumerateArray());
    }

    [SkippableFact]
    public async Task AnAgentThatDiesDuringItsHandshake_ReportsAUserFacingError()
    {
        // `node -e "process.exit(3)"` exits before answering initialize — the shape of a CLI
        // that is installed but broken. The error names nothing about the host.
        Skip.If(MockAcpCommand() is null, "Node is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "dead-1", correlationId = "corr-1",
            command = "node -e process.exit(3)", cwd = AppContext.BaseDirectory,
        });

        Assert.True(created.TryGetProperty("error", out _), "the handshake must fail rather than hang");
        var listed = await RequestAsync(conn, "acp.list");
        Assert.DoesNotContain(listed.GetProperty("result").GetProperty("sessions").EnumerateArray(),
            s => s.GetProperty("sessionId").GetString() == "dead-1");
    }

    [SkippableFact]
    public async Task ACommandThatDoesNotExist_IsNamedInTheError()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "missing-1", correlationId = "corr-1",
            command = "no-such-acp-agent-xyz", cwd = AppContext.BaseDirectory,
        });

        Assert.True(created.TryGetProperty("error", out var error));
        // The command is the user's own text: naming it is the entire message.
        Assert.Contains("no-such-acp-agent-xyz", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWorkingDirectoryThatDoesNotExist_IsNamedInTheError()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var missing = Path.Combine(AppContext.BaseDirectory, "no-such-dir-" + Guid.NewGuid().ToString("N"));
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "nodir-1", correlationId = "corr-1", command = "node", cwd = missing,
        });

        Assert.True(created.TryGetProperty("error", out var error));
        Assert.Contains("does not exist", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }
}
