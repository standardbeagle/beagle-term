using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests exercising every session.* JSON-RPC method against a real
/// in-process SessionServer with live PTY processes. Each test spins up a fresh
/// server/bridge pair via InProcessSessionServer.CreateAsync().
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class PtySessionIntegrationTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    /// <summary>
    /// Helper: creates a PTY session and returns the sessionId from the response.
    /// </summary>
    private async Task<(string sessionId, JsonElement result)> CreateSessionAsync(
        int cols = 80, int rows = 24)
    {
        var response = await _bridge.SendRequestAsync("session.create", new
        {
            cols,
            rows
        });

        Assert.False(response.IsError,
            $"session.create failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        var sessionId = result.GetProperty("sessionId").GetString()!;
        return (sessionId, result);
    }

    /// <summary>
    /// Creates a session and waits for its first output, subscribing <b>before</b> the create
    /// request is sent.
    ///
    /// <para>
    /// The daemon calls <c>StartReading()</c> on the PTY before it writes the create reply
    /// (<c>SessionRpcHandler.HandleSessionCreate</c>), and the bridge fans notifications out to
    /// whoever is subscribed at that instant — no subscriber means the notification is dropped.
    /// A handler subscribed only after <see cref="CreateSessionAsync"/> returns can therefore
    /// miss the shell's first (and often only) prompt, then wait out the full timeout for output
    /// that already arrived: the recorded failure was "Timed out waiting for notification.
    /// Received (0)". Subscribe first and filter once the reply names the session, exactly as the
    /// fast-exit test does; before the id is known nothing else exists on this server, so early
    /// frames are ours.
    /// </para>
    /// </summary>
    private async Task<(string sessionId, JsonElement result)> CreateSessionAndWaitForOutputAsync(
        int cols = 80, int rows = 24)
    {
        string? sessionId = null;
        var firstOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "output" || e.Params is not { } p) return;
            if (sessionId is not null &&
                (!p.TryGetProperty("sessionId", out var sid) || sid.GetString() != sessionId)) return;
            firstOutput.TrySetResult();
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            var created = await CreateSessionAsync(cols, rows);
            sessionId = created.sessionId;
            try
            {
                await firstOutput.Task.WaitAsync(TestTimeouts.Hang);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"No initial output for session {sessionId} within 20s");
            }
            return created;
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    /// <summary>
    /// Helper: sends base64-encoded text to the session as PTY input.
    /// </summary>
    private async Task SendInputAsync(string sessionId, string text)
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var response = await _bridge.SendRequestAsync("session.input", new
        {
            sessionId,
            data
        });

        Assert.False(response.IsError,
            $"session.input failed: {response.Error?.Message}");
    }

    /// <summary>
    /// Polls <paramref name="condition"/> until it holds or <paramref name="budget"/> elapses.
    /// A condition over the accumulated output is immune to a marker arriving split across two
    /// notifications, which a one-shot TaskCompletionSource keyed on a single chunk is not.
    /// </summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    // --- Tests ---

    [Fact]
    public async Task SessionCreate_ReturnsSessionInfo()
    {
        var (sessionId, result) = await CreateSessionAsync();

        Assert.False(string.IsNullOrEmpty(sessionId));
        Assert.True(result.TryGetProperty("pid", out var pidEl));
        Assert.True(pidEl.GetInt32() > 0);
        Assert.True(result.TryGetProperty("command", out _));
        Assert.True(result.TryGetProperty("cwd", out _));
    }

    [Fact]
    public async Task SessionCreate_ReceivesOutputNotifications()
    {
        var outputReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "output" && e.Params is { } p &&
                p.TryGetProperty("data", out _))
            {
                outputs.Add(e.Params?.GetRawText() ?? "");
                outputReceived.TrySetResult();
            }
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            // Create a session -- the shell should produce some initial output (prompt)
            await CreateSessionAsync();

            try
            {
                await outputReceived.Task.WaitAsync(TestTimeouts.Hang);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"No output notifications received within timeout. " +
                    $"Collected {outputs.Count} outputs.");
            }
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    // Every escape a terminal stream carries, not just the common CSI shapes: CSI with any
    // parameter/intermediate bytes (SGR, CUP, ?25h, ?2004h, >4;1m), OSC up to BEL or ST (window
    // titles), and two-byte ESC sequences. pwsh PSReadLine on Windows splits typed chars with
    // highlight escapes, so a raw substring scan can miss the echoed marker — strip before checking.
    // A re-attach paints the serialized SCREEN, which bash's prompt ends with an OSC title after the
    // `$`; the old `[digits;?letter` pattern left that title in place and the prompt check read its
    // BEL as the last character, failing the Linux re-attach test with the prompt on screen.
    private static readonly System.Text.RegularExpressions.Regex AnsiCsi =
        new("\x1b\\[[0-?]*[ -/]*[@-~]|\x1b\\][^\x07\x1b]*(?:\x07|\x1b\\\\)|\x1b[@-Z\\\\-_]",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    // Shell prompt terminators across everything session.create can spawn: pwsh ends '>',
    // bash/sh '$' (or '#' as root), zsh '%'. Readiness is the last visible character of the
    // ANSI-stripped output, which makes the wait portable — the old bare '>' scan only ever
    // matched PowerShell, so this test could not be readiness-correct on a Linux host.
    private static readonly char[] PromptTerminators = { '>', '$', '#', '%' };

    private static bool HasShellPrompt(string stripped)
    {
        // Drop the trailing whitespace PSReadLine parks after the prompt and a dangling ESC
        // that can survive the CSI strip, then inspect the last visible character.
        var trimmed = stripped.TrimEnd(' ', '\t', '\r', '\n', '\x1b');
        return trimmed.Length > 0 && PromptTerminators.Contains(trimmed[^1]);
    }

    [Fact]
    public async Task SessionInput_WritesToPty()
    {
        // Shell readiness is observed, not inferred: subscribe before create so the first prompt
        // cannot be lost to the reply race (see CreateSessionAndWaitForOutputAsync).
        var (sessionId, _) = await CreateSessionAndWaitForOutputAsync();

        // Subscribe for echo output
        var echoReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collectedData = new TextCollector();

        bool MarkerFound() =>
            AnsiCsi.Replace(collectedData.ToString(), string.Empty)
                .Contains("pty-input-test-marker");

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "output" || e.Params is not { } p) return;
            if (!p.TryGetProperty("sessionId", out var sid) ||
                sid.GetString() != sessionId) return;

            if (p.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.String)
            {
                var str = dataEl.GetString()!;
                try
                {
                    var bytes = Convert.FromBase64String(str);
                    var text = Encoding.UTF8.GetString(bytes);
                    collectedData.Append(text);
                }
                catch (FormatException)
                {
                    collectedData.Append(str);
                }

                if (MarkerFound())
                    echoReceived.TrySetResult();
            }
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            // Send echo command through the PTY.
            // Windows ConPTY / PSReadLine requires \r to execute (not \n alone).
            await SendInputAsync(sessionId, "echo pty-input-test-marker\r\n");

            // Bumped from 10s to 20s — pwsh PSReadLine startup + first
            // syntax-highlight pass under heavy suite load occasionally exceeds
            // 10s. Detection still completes as soon as the marker (post-ANSI-
            // strip) is present, so fast cases stay fast.
            try
            {
                await echoReceived.Task.WaitAsync(TestTimeouts.Hang);
            }
            catch (TimeoutException)
            {
                var snapshot = collectedData.ToString();
                Assert.Fail($"Did not see echo output within timeout. " +
                    $"Collected ({snapshot.Length} chars): " +
                    $"{(snapshot.Length > 500 ? snapshot[..500] : snapshot)}");
            }
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task SessionResize_ChangesSize()
    {
        var (sessionId, _) = await CreateSessionAsync(80, 24);

        var response = await _bridge.SendRequestAsync("session.resize", new
        {
            sessionId,
            cols = 120,
            rows = 40
        });

        Assert.False(response.IsError,
            $"session.resize failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        Assert.Equal(120, result.GetProperty("cols").GetInt32());
        Assert.Equal(40, result.GetProperty("rows").GetInt32());
    }

    [Fact]
    public async Task SessionList_IncludesCreatedSession()
    {
        var (sessionId, _) = await CreateSessionAsync();

        var response = await _bridge.SendRequestAsync("session.list");

        Assert.False(response.IsError,
            $"session.list failed: {response.Error?.Message}");

        var sessions = response.Result!.Value.GetProperty("sessions");
        Assert.Equal(JsonValueKind.Array, sessions.ValueKind);
        Assert.True(sessions.GetArrayLength() >= 1);

        var found = false;
        foreach (var s in sessions.EnumerateArray())
        {
            if (s.GetProperty("sessionId").GetString() == sessionId)
            {
                found = true;
                Assert.True(s.GetProperty("running").GetBoolean());
                break;
            }
        }

        Assert.True(found, $"Session {sessionId} not found in session.list");
    }

    [Fact]
    public async Task SessionRename_UpdatesName()
    {
        var (sessionId, _) = await CreateSessionAsync();

        var response = await _bridge.SendRequestAsync("session.rename", new
        {
            sessionId,
            name = "renamed-test-session"
        });

        Assert.False(response.IsError,
            $"session.rename failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        Assert.Equal("renamed-test-session", result.GetProperty("name").GetString());

        // Verify via session.list
        var listResponse = await _bridge.SendRequestAsync("session.list");
        var sessions = listResponse.Result!.Value.GetProperty("sessions");
        var renamedSession = sessions.EnumerateArray()
            .First(s => s.GetProperty("sessionId").GetString() == sessionId);
        Assert.Equal("renamed-test-session", renamedSession.GetProperty("name").GetString());
    }

    [Fact]
    public async Task SessionDetach_DetachesClient()
    {
        var (sessionId, _) = await CreateSessionAsync();

        var response = await _bridge.SendRequestAsync("session.detach", new
        {
            sessionId
        });

        Assert.False(response.IsError,
            $"session.detach failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        Assert.True(result.GetProperty("detached").GetBoolean());

        // Verify session still exists but is detached
        var listResponse = await _bridge.SendRequestAsync("session.list");
        var sessions = listResponse.Result!.Value.GetProperty("sessions");
        var session = sessions.EnumerateArray()
            .First(s => s.GetProperty("sessionId").GetString() == sessionId);
        Assert.False(session.GetProperty("attached").GetBoolean());
        Assert.True(session.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task SessionAttach_ReattachesToExisting()
    {
        // Subscribe before create so the first prompt cannot be lost to the reply race.
        var (sessionId, _) = await CreateSessionAndWaitForOutputAsync();

        // Detach
        var detachResponse = await _bridge.SendRequestAsync("session.detach", new
        {
            sessionId
        });
        Assert.False(detachResponse.IsError);

        // Subscribe BEFORE attach: the attach handler writes its reply and then paints the screen,
        // so a handler registered only after the reply can miss the very paint it needs as its
        // readiness signal.
        var collectedData = new TextCollector();

        string Stripped() => AnsiCsi.Replace(collectedData.ToString(), string.Empty);
        // Control characters escaped: a raw ESC hides exactly the sequence that defeated the
        // stripper, and the TAIL is where the prompt is judged.
        string Preview()
        {
            var snapshot = collectedData.ToString();
            if (snapshot.Length > 500) snapshot = snapshot[^500..];
            return string.Concat(snapshot.Select(c => c < ' ' ? $"\\x{(int)c:x2}" : c.ToString()));
        }

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "output" || e.Params is not { } p) return;
            if (!p.TryGetProperty("sessionId", out var sid) ||
                sid.GetString() != sessionId) return;

            if (p.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.String)
            {
                var str = dataEl.GetString()!;
                try
                {
                    var bytes = Convert.FromBase64String(str);
                    collectedData.Append(Encoding.UTF8.GetString(bytes));
                }
                catch (FormatException)
                {
                    collectedData.Append(str);
                }
            }
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            // Re-attach
            var attachResponse = await _bridge.SendRequestAsync("session.attach", new
            {
                sessionId,
                cols = 80,
                rows = 24
            });

            Assert.False(attachResponse.IsError,
                $"session.attach failed: {attachResponse.Error?.Message}");

            var result = attachResponse.Result!.Value;
            Assert.True(result.GetProperty("attached").GetBoolean());
            Assert.Equal(sessionId, result.GetProperty("sessionId").GetString());

            // Readiness is observed, not inferred from a delay. The attach paints the current
            // screen, so a prompt arriving here proves the re-attached client is receiving output.
            // The old fixed 200ms raced that paint under load and could send the echo before the
            // client was wired; the echo was then lost and the test waited out its timeout.
            var ready = await WaitUntilAsync(
                () => HasShellPrompt(Stripped()), TestTimeouts.Hang);
            Assert.True(ready,
                $"No prompt after re-attach. Collected ({collectedData.Length} chars): {Preview()}");

            // Verify output resumes after re-attach by running a command and seeing it round-trip.
            // \r\n, not \n: on Windows ConPTY PSReadLine treats a bare LF as AcceptLineAndAddLine,
            // which leaves the shell in a continuation prompt and never executes the line. The old
            // form therefore only proved the keystrokes were rendered, not that output resumed.
            await SendInputAsync(sessionId, "echo reattach-verify\r\n");

            // Match after stripping ANSI: PSReadLine splits the typed text with CSI sequences
            // mid-token, so a raw substring scan can miss the marker (the sibling SessionInput test
            // strips for the same reason).
            var echoed = await WaitUntilAsync(
                () => Stripped().Contains("reattach-verify"), TestTimeouts.Hang);
            Assert.True(echoed,
                $"Output did not resume after re-attach. Collected ({collectedData.Length} chars): {Preview()}");
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task SessionClose_TerminatesSession()
    {
        var (sessionId, _) = await CreateSessionAsync();

        var response = await _bridge.SendRequestAsync("session.close", new
        {
            sessionId
        });

        Assert.False(response.IsError,
            $"session.close failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        Assert.True(result.GetProperty("closed").GetBoolean());

        // Verify session is no longer in the list
        var listResponse = await _bridge.SendRequestAsync("session.list");
        var sessions = listResponse.Result!.Value.GetProperty("sessions");
        var found = sessions.EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == sessionId);
        Assert.False(found, "Closed session should not appear in session.list");
    }

    [Fact]
    public async Task SessionExited_NotifiesOnProcessExit()
    {
        // Subscribe before create so the shell's first output cannot be lost to the reply race.
        var (sessionId, _) = await CreateSessionAndWaitForOutputAsync();

        // Subscribe for session.exited notification
        var exitedTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "session.exited" && e.Params is { } p &&
                p.TryGetProperty("sessionId", out var sid) &&
                sid.GetString() == sessionId)
            {
                exitedTcs.TrySetResult(p);
            }
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            // Send exit command to terminate the shell.
            // Windows ConPTY / PSReadLine requires \r to execute (not \n alone).
            //
            // Two independent races made this flaky:
            //  1. Under load the shell may still be warming up (PSReadLine attaching) when
            //     the first "exit" arrives, so the keystrokes get dropped and the process
            //     never exits — a single tight wait then times out.
            //  2. Once the process DOES exit, the session.exited notification can lag the
            //     actual exit, and any input sent in that window is rejected with
            //     "Session process has exited" — which is confirmation of exit, not a failure.
            //
            // So: re-send "exit" on an interval to defeat (1), but treat a rejected send as
            // proof the process already exited and keep waiting for the notification, never
            // failing on it. Capped at a generous total budget.
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;

            // Best-effort input send that does NOT assert: returns false (with the process
            // already gone) instead of throwing, so re-sends after exit don't fail the test.
            async Task<bool> TrySendExitAsync()
            {
                var resp = await _bridge.SendRequestAsync("session.input", new
                {
                    sessionId,
                    data = Convert.ToBase64String(Encoding.UTF8.GetBytes("exit\r\n"))
                });
                return !resp.IsError;
            }

            await TrySendExitAsync();

            while (!exitedTcs.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                var completed = await Task.WhenAny(exitedTcs.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                if (completed == exitedTcs.Task) break;

                // Re-send in case the earlier keystrokes were dropped during shell warm-up.
                // If the send is rejected, the process already exited — stop re-sending and
                // just wait out the remaining budget for the (lagging) exited notification.
                if (!await TrySendExitAsync())
                    break;
            }

            // Process may have exited without the notification having been observed yet;
            // give the notification a final bounded window to arrive.
            if (!exitedTcs.Task.IsCompleted)
            {
                await Task.WhenAny(exitedTcs.Task, Task.Delay(TestTimeouts.Hang));
            }

            if (!exitedTcs.Task.IsCompleted)
            {
                Assert.Fail(
                    $"Did not receive session.exited notification within {TestTimeouts.Hang}");
            }

            var exitParams = await exitedTcs.Task;
            Assert.True(exitParams.TryGetProperty("exitCode", out var exitCodeEl));
            Assert.Equal(JsonValueKind.Number, exitCodeEl.ValueKind);
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [SkippableFact]
    public async Task FastExitCommand_OutputArrivesBeforeExited()
    {
        // session.create here spawns "sh -c 'seq 1 50'", which requires a real
        // unix shell + seq. Windows has neither (bash.exe is the WSL launcher).
        // Visibly skip rather than silently no-op (project memory rule).
        Skip.IfNot(File.Exists("/bin/sh") || File.Exists("/usr/bin/sh"),
            "Requires /bin/sh + seq (unix). Run on Linux to exercise the " +
            "ProcessExited/output-drain ordering test.");

        // Subscribe BEFORE creating the session — for a fast-exiting command,
        // output and exit notifications may arrive before session.create returns.
        var outputData = new TextCollector();
        var exitReceivedAt = DateTime.MinValue;
        var lastOutputAt = DateTime.MinValue;
        var sessionIdHolder = new string[1]; // mutable ref for closure
        var exitedTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;

            var sid = sessionIdHolder[0];
            if (sid is not null &&
                p.TryGetProperty("sessionId", out var sidEl) &&
                sidEl.GetString() != sid) return;

            if (e.Method == "output" &&
                p.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.String)
            {
                lastOutputAt = DateTime.UtcNow;
                try
                {
                    var bytes = Convert.FromBase64String(dataEl.GetString()!);
                    outputData.Append(Encoding.UTF8.GetString(bytes));
                }
                catch (FormatException)
                {
                    outputData.Append(dataEl.GetString());
                }
            }
            else if (e.Method == "session.exited")
            {
                exitReceivedAt = DateTime.UtcNow;
                exitedTcs.TrySetResult(p);
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            // Create a session with a fast-exiting command that produces known output.
            // This tests the race between ProcessExited and output drain:
            // the server must send ALL output notifications before session.exited.
            var response = await _bridge.SendRequestAsync("session.create", new
            {
                command = "sh",
                args = new[] { "-c", "seq 1 50" },
                cols = 80,
                rows = 24
            });

            Assert.False(response.IsError,
                $"session.create failed: {response.Error?.Message}");

            sessionIdHolder[0] = response.Result!.Value.GetProperty("sessionId").GetString()!;

            try
            {
                await exitedTcs.Task.WaitAsync(TestTimeouts.Hang);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"Did not receive session.exited within timeout. " +
                    $"Output so far ({outputData.Length} chars): " +
                    $"{(outputData.Length > 200 ? outputData.ToString()[..200] : outputData)}");
            }

            var output = outputData.ToString();

            // The output must contain "50" — the last line from seq 1 50.
            // If the server sends session.exited before draining output,
            // the client may miss trailing output and "50" won't appear.
            Assert.Contains("50", output);

            // Also verify output arrived before or at the same time as exit
            Assert.True(lastOutputAt <= exitReceivedAt || lastOutputAt == DateTime.MinValue,
                $"Output arrived AFTER session.exited! " +
                $"lastOutput={lastOutputAt:O} exit={exitReceivedAt:O}");
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    /// <summary>
    /// One connection carries the PowerShell channel and the terminals of its host: a command and a
    /// terminal's output at the same time leave each other whole.
    /// </summary>
    [Fact]
    public async Task ACommandAndATerminal_AtTheSameTime_BothArriveOnOneConnection()
    {
        using var context = await MultiSessionTestHelpers.ConnectAsync(
            new TestSessionBridgeManager(_bridge), new WslTransportConfig { Distro = "same-connection" }, "same-connection");

        var said = new List<string>();
        var terminal = CreateSessionAndWaitForOutputAsync();
        var command = context.ExecuteAsync("Write-Output 'beside-a-terminal'",
            o => { lock (said) said.Add(o.Content); }, _ => { }, _ => { });
        await Task.WhenAll(terminal, command).WaitAsync(TestTimeouts.Hang);

        lock (said) Assert.Contains(said, o => o.Contains("beside-a-terminal"));
        await _bridge.SendRequestAsync("session.close", new { (await terminal).sessionId });
    }
}
