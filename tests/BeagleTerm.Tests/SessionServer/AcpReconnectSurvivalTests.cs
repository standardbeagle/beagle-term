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
        var listed = await RequestAsync(second, "acp.list");

        var sessions = listed.GetProperty("result").GetProperty("sessions").EnumerateArray().ToList();
        var session = Assert.Single(sessions, s => s.GetProperty("sessionId").GetString() == "survive-1");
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
        await using var _ = conn;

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
        await using var _ = conn;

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
        await using var _ = conn;

        var response = await RequestAsync(conn, "acp.list");

        Assert.Empty(response.GetProperty("result").GetProperty("sessions").EnumerateArray());
    }
}
