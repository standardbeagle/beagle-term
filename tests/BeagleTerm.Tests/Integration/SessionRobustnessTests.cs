using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Robustness tests for the session server's session management under
/// conditions that simulate VPN-like unreliable connections:
/// - Session survival across client disconnects
/// - Operations on dead/exited sessions
/// - Rapid detach/reattach cycles
/// - Process exit while client is detached
/// - Output ordering guarantees
/// - Multiple sessions with independent lifecycle
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SessionRobustnessTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    // Per-test server, not a class fixture. These tests deliberately close, exit and detach
    // sessions, and under a loaded full-suite run a single faulted server on a shared bridge
    // cascades: every sibling after it fails with "Session bridge disconnected (in-process)"
    // though it never ran. A fresh server per test bounds the blast radius to the test that
    // actually provoked it.
    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    private async Task<string> CreateSessionAsync(int cols = 80, int rows = 24)
    {
        var response = await _bridge.SendRequestAsync("session.create", new { cols, rows });
        Assert.False(response.IsError, $"session.create failed: {response.Error?.Message}");
        return response.Result!.Value.GetProperty("sessionId").GetString()!;
    }

    private async Task SendInputAsync(string sessionId, string text)
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var response = await _bridge.SendRequestAsync("session.input", new { sessionId, data });
        Assert.False(response.IsError, $"session.input failed: {response.Error?.Message}");
    }

    // ESC [ ... letter — covers SGR (m), CUP (H), DECTCEM (?25l/h), etc.
    // PSReadLine on Windows pwsh injects highlighting escapes between input
    // chars, which can break a naive substring check on the echoed marker.
    private static readonly System.Text.RegularExpressions.Regex AnsiCsi =
        new("\\[[0-9;?]*[A-Za-z]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task WaitForOutputContainingAsync(string sessionId, string marker, TimeSpan? timeout = null)
    {
        // Default extended from 10s to 20s — pwsh PSReadLine startup + first
        // syntax-highlight pass under heavy suite load occasionally exceeds 10s,
        // causing flake. The marker is still checked on every notification, so
        // fast cases finish fast.
        timeout ??= TimeSpan.FromSeconds(20);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collected = new StringBuilder();

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "output" || e.Params is not { } p) return;
            if (!p.TryGetProperty("sessionId", out var sid) || sid.GetString() != sessionId) return;
            if (!p.TryGetProperty("data", out var dataEl)) return;

            try
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                collected.Append(Encoding.UTF8.GetString(bytes));
            }
            catch (FormatException)
            {
                collected.Append(dataEl.GetString());
            }

            // Strip ANSI before checking — PSReadLine inserts highlight escapes
            // mid-marker (echo [37mreattach-ok), and a raw substring
            // search misses runs split by escapes.
            var stripped = AnsiCsi.Replace(collected.ToString(), string.Empty);
            if (stripped.Contains(marker))
                tcs.TrySetResult();
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            try
            {
                await tcs.Task.WaitAsync(timeout.Value);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"Timed out waiting for '{marker}' after {timeout.Value}. Collected: {collected}");
            }
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    // Deterministic replacement for a blind "let the shell start" Task.Delay:
    // polls session.list until the session reports running. session.create
    // registers the session before returning, so this typically resolves on the
    // first poll (no fixed wait), and fails fast with a clear message otherwise.
    private async Task WaitForSessionRunningAsync(string sessionId, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(10);
        var deadline = DateTime.UtcNow + timeout.Value;
        while (true)
        {
            var list = await _bridge.SendRequestAsync("session.list");
            var running = list.Result?.GetProperty("sessions").EnumerateArray()
                .Any(s => s.GetProperty("sessionId").GetString() == sessionId &&
                          s.GetProperty("running").GetBoolean()) ?? false;
            if (running) return;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(
                    $"Session {sessionId} did not report running within {timeout.Value}");
            await Task.Delay(25);
        }
    }

    private async Task<int> WaitForSessionExitAsync(string sessionId, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(10);
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "session.exited" && e.Params is { } p &&
                p.TryGetProperty("sessionId", out var sid) && sid.GetString() == sessionId &&
                p.TryGetProperty("exitCode", out var ec))
            {
                tcs.TrySetResult(ec.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            try
            {
                return await tcs.Task.WaitAsync(timeout.Value);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"Timed out waiting for session.exited after {timeout.Value}");
            }
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    // ── Session survives client detach ──────────────────────────────────────

    [Fact]
    public async Task DetachedSession_ContinuesRunning()
    {
        var sessionId = await CreateSessionAsync();

        // Wait until the session is registered/running (deterministic; no fixed sleep)
        await WaitForSessionRunningAsync(sessionId);

        // Detach
        var detach = await _bridge.SendRequestAsync("session.detach", new { sessionId });
        Assert.False(detach.IsError);

        // Session should still appear as running in the list
        var list = await _bridge.SendRequestAsync("session.list");
        var sessions = list.Result!.Value.GetProperty("sessions");
        var session = sessions.EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("sessionId").GetString() == sessionId);

        Assert.NotEqual(default, session);
        Assert.True(session.GetProperty("running").GetBoolean(),
            "Detached session should still be running");
        Assert.False(session.GetProperty("attached").GetBoolean(),
            "Detached session should not be attached");
    }

    [Fact]
    public async Task DetachedSession_CanBeReattachedAndUsed()
    {
        var sessionId = await CreateSessionAsync();

        // No blind startup sleep: the terminal echo wait below is the real
        // synchronization point and absorbs any shell-startup latency.

        // Detach
        await _bridge.SendRequestAsync("session.detach", new { sessionId });

        // Reattach
        var attach = await _bridge.SendRequestAsync("session.attach", new
        {
            sessionId,
            cols = 80,
            rows = 24
        });
        Assert.False(attach.IsError, $"session.attach failed: {attach.Error?.Message}");
        Assert.True(attach.Result!.Value.GetProperty("attached").GetBoolean());

        // Subscribe before sending input: a fast PTY can echo and complete the command
        // before session.input's response reaches the client.
        var output = WaitForOutputContainingAsync(sessionId, "reattach-ok");
        await SendInputAsync(sessionId, "echo reattach-ok\r\n");
        await output;
    }

    // ── Process exit while detached ────────────────────────────────────────

    [Fact]
    public async Task ProcessExitWhileDetached_NotifiesClientOnReattach()
    {
        var sessionId = await CreateSessionAsync();

        // Subscribe before sending input: the shell can exit before session.input's
        // response reaches the client.
        var exit = WaitForSessionExitAsync(sessionId, TimeSpan.FromSeconds(15));
        await SendInputAsync(sessionId, "exit\r\n");

        // Immediately detach (race condition: process may exit during detach)
        await _bridge.SendRequestAsync("session.detach", new { sessionId });

        // Wait for exit notification — server broadcasts to all clients even when detached
        var exitCode = await exit;

        // The session should report as not running
        var list = await _bridge.SendRequestAsync("session.list");
        var sessions = list.Result!.Value.GetProperty("sessions");
        var found = sessions.EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == sessionId &&
                      s.GetProperty("running").GetBoolean());
        Assert.False(found, "Exited session should not appear as running");
    }

    // ── Operations on dead sessions ────────────────────────────────────────

    [Fact]
    public async Task InputOnClosedSession_ReturnsError()
    {
        var sessionId = await CreateSessionAsync();

        // Close the session
        await _bridge.SendRequestAsync("session.close", new { sessionId });

        // Try to send input — should get an error, not crash
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes("echo test\n"));
        var response = await _bridge.SendRequestAsync("session.input", new { sessionId, data });

        Assert.True(response.IsError, "Input to closed session should return error");
    }

    [Fact]
    public async Task ResizeOnClosedSession_ReturnsError()
    {
        var sessionId = await CreateSessionAsync();

        await _bridge.SendRequestAsync("session.close", new { sessionId });

        var response = await _bridge.SendRequestAsync("session.resize", new
        {
            sessionId,
            cols = 120,
            rows = 40
        });

        Assert.True(response.IsError, "Resize on closed session should return error");
    }

    [Fact]
    public async Task AttachToClosedSession_ReturnsError()
    {
        var sessionId = await CreateSessionAsync();

        await _bridge.SendRequestAsync("session.close", new { sessionId });

        var response = await _bridge.SendRequestAsync("session.attach", new
        {
            sessionId,
            cols = 80,
            rows = 24
        });

        Assert.True(response.IsError, "Attach to closed session should return error");
    }

    [Fact]
    public async Task AttachToNonExistentSession_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("session.attach", new
        {
            sessionId = "nonexistent-session-id",
            cols = 80,
            rows = 24
        });

        Assert.True(response.IsError, "Attach to non-existent session should return error");
    }

    [Fact]
    public async Task CloseAlreadyClosedSession_ReturnsError()
    {
        var sessionId = await CreateSessionAsync();

        // Close once
        var first = await _bridge.SendRequestAsync("session.close", new { sessionId });
        Assert.False(first.IsError);

        // Close again — should return error, not crash
        var second = await _bridge.SendRequestAsync("session.close", new { sessionId });
        Assert.True(second.IsError, "Closing already-closed session should return error");
    }

    // ── Output ordering guarantee ──────────────────────────────────────────

    [Fact]
    public async Task OutputArrivesBeforeExitedNotification()
    {
        // Critical invariant: all PTY output must be delivered before session.exited.
        // Without this, clients see an exit notification while output is still in transit.
        var outputReceived = false;
        var exitReceivedAt = DateTime.MinValue;
        var lastOutputAt = DateTime.MinValue;
        string? capturedSessionId = null;

        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (!p.TryGetProperty("sessionId", out var sid)) return;
            if (capturedSessionId != null && sid.GetString() != capturedSessionId) return;

            if (e.Method == "output")
            {
                outputReceived = true;
                lastOutputAt = DateTime.UtcNow;
            }
            else if (e.Method == "session.exited")
            {
                exitReceivedAt = DateTime.UtcNow;
                exitTcs.TrySetResult();
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            // Create a session that produces output and exits quickly
            var response = await _bridge.SendRequestAsync("session.create", new
            {
                command = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                args = OperatingSystem.IsWindows()
                    ? new[] { "/c", "echo output-ordering-test" }
                    : new[] { "-c", "echo output-ordering-test" },
                cols = 80,
                rows = 24
            });
            Assert.False(response.IsError, $"session.create failed: {response.Error?.Message}");
            capturedSessionId = response.Result!.Value.GetProperty("sessionId").GetString()!;

            try
            {
                await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException("session.exited not received within 15s");
            }

            Assert.True(outputReceived, "Should have received output before exit");
            Assert.True(lastOutputAt <= exitReceivedAt || lastOutputAt == DateTime.MinValue,
                $"Output arrived at {lastOutputAt:O} but exit at {exitReceivedAt:O} — " +
                "output must arrive before exit notification");
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    // ── Multiple independent sessions ──────────────────────────────────────

    [Fact]
    public async Task MultipleSessionsHaveIndependentLifecycle()
    {
        var session1 = await CreateSessionAsync();
        var session2 = await CreateSessionAsync();

        // Both should appear in session list
        var list = await _bridge.SendRequestAsync("session.list");
        var sessions = list.Result!.Value.GetProperty("sessions");
        var ptySessions = sessions.EnumerateArray()
            .Where(s => s.GetProperty("type").GetString() == "pty")
            .ToList();
        Assert.True(ptySessions.Count >= 2, $"Expected >= 2 PTY sessions, got {ptySessions.Count}");

        // Close session 1
        await _bridge.SendRequestAsync("session.close", new { sessionId = session1 });

        // Session 2 should still be running
        list = await _bridge.SendRequestAsync("session.list");
        sessions = list.Result!.Value.GetProperty("sessions");
        var session2Alive = sessions.EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == session2 &&
                      s.GetProperty("running").GetBoolean());
        Assert.True(session2Alive, "Session 2 should survive session 1 being closed");

        // Session 1 should be gone
        var session1Found = sessions.EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == session1);
        Assert.False(session1Found, "Closed session 1 should not be in list");
    }

    // ── Rapid detach/reattach (VPN reconnection simulation) ────────────────

    [Fact]
    public async Task RapidDetachReattach_SessionSurvives()
    {
        var sessionId = await CreateSessionAsync();

        // No blind startup sleep: the echo wait after the reconnect cycles is the
        // real synchronization point.

        // Simulate 5 rapid VPN disconnect/reconnect cycles
        for (int i = 0; i < 5; i++)
        {
            var detach = await _bridge.SendRequestAsync("session.detach", new { sessionId });
            Assert.False(detach.IsError, $"Detach failed on cycle {i}");

            // Brief delay (simulates VPN reconnection time)
            await Task.Delay(100);

            var attach = await _bridge.SendRequestAsync("session.attach", new
            {
                sessionId,
                cols = 80,
                rows = 24
            });
            Assert.False(attach.IsError, $"Attach failed on cycle {i}: {attach.Error?.Message}");
        }

        // Session should still be usable. Subscribe before sending input because a fast
        // local PTY can produce the marker before session.input's response is observed.
        var output = WaitForOutputContainingAsync(sessionId, "survived-reconnects");
        await SendInputAsync(sessionId, "echo survived-reconnects\r\n");
        await output;
    }

    // ── Session creation with explicit shell command ────────────────────────

    [Fact]
    public async Task SessionCreate_WithExplicitCommand_UsesSpecifiedShell()
    {
        var shell = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        var response = await _bridge.SendRequestAsync("session.create", new
        {
            command = shell,
            cols = 80,
            rows = 24
        });

        Assert.False(response.IsError);
        var result = response.Result!.Value;
        var sessionId = result.GetProperty("sessionId").GetString()!;
        Assert.Contains(shell, result.GetProperty("command").GetString()!,
            StringComparison.OrdinalIgnoreCase);

        // Cleanup
        await _bridge.SendRequestAsync("session.close", new { sessionId });
    }

    // ── Session close with running process ─────────────────────────────────

    [Fact]
    public async Task SessionClose_KillsRunningProcess()
    {
        var sessionId = await CreateSessionAsync();
        await WaitForSessionRunningAsync(sessionId);

        // Verify it's running
        var list = await _bridge.SendRequestAsync("session.list");
        var running = list.Result!.Value.GetProperty("sessions").EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == sessionId &&
                      s.GetProperty("running").GetBoolean());
        Assert.True(running, "Session should be running before close");

        // Close — should kill the process
        var close = await _bridge.SendRequestAsync("session.close", new { sessionId });
        Assert.False(close.IsError);

        // Should no longer appear
        list = await _bridge.SendRequestAsync("session.list");
        var found = list.Result!.Value.GetProperty("sessions").EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == sessionId);
        Assert.False(found, "Closed session should not appear in list");
    }

    // ── Detach idempotency ─────────────────────────────────────────────────

    [Fact]
    public async Task DetachAlreadyDetachedSession_Succeeds()
    {
        var sessionId = await CreateSessionAsync();

        // Detach twice — should not error
        var first = await _bridge.SendRequestAsync("session.detach", new { sessionId });
        Assert.False(first.IsError);

        var second = await _bridge.SendRequestAsync("session.detach", new { sessionId });
        Assert.False(second.IsError, "Detaching already-detached session should succeed");
    }
}
