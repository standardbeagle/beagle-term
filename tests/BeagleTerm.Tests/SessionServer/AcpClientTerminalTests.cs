using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// ACP client terminals end to end in the daemon: the mock agent (<c>/term</c>) calls
/// <c>terminal/create</c>, <c>wait_for_exit</c>, <c>output</c>, <c>kill</c> and <c>release</c> against a
/// real session server, whose terminals are real PTY processes. What is pinned: the command runs as a
/// daemon process the chat is told about (<c>acp.terminal</c>) and can attach; a terminal never runs
/// without the user's approval — the agent's own approved tool call, or a prompt of its own; output is
/// bounded the way the spec says; and Stop (<c>acp.terminalKill</c>) is a <c>terminal/kill</c> the
/// agent reads as a signal.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AcpClientTerminalTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private readonly List<(string Method, JsonElement Params)> _seen = [];
    private readonly object _gate = new();
    // The chat's folder: the agent's terminals run here, never in a shared directory.
    private readonly TestTempDir _cwd = TestTempDir.Create("acp-term");
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static readonly bool HasUnixShell = File.Exists("/bin/sh") && !OperatingSystem.IsWindows();

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += OnNotification;
    }

    public async Task DisposeAsync()
    {
        _bridge.NotificationReceived -= OnNotification;
        await _server.DisposeAsync();
        _cwd.Dispose();
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;
        lock (_gate)
        {
            _seen.Add((e.Method, p.Clone()));
            _signal.TrySetResult();
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>The first notification (from <paramref name="after"/> on) matching, bounded.</summary>
    private async Task<(JsonElement Params, int Index)> WaitForAsync(string method, Func<JsonElement, bool>? match = null, int after = 0)
    {
        var (_, p, index) = await WaitForAnyAsync((m, e) => m == method && (match is null || match(e)), after);
        return (p, index);
    }

    /// <summary>The first notification of any method (from <paramref name="after"/> on) matching, in the order they arrived; bounded.</summary>
    private async Task<(string Method, JsonElement Params, int Index)> WaitForAnyAsync(Func<string, JsonElement, bool> match, int after)
    {
        using var cts = TestTimeouts.HangToken();
        while (true)
        {
            Task wake;
            lock (_gate)
            {
                for (var i = after; i < _seen.Count; i++)
                    if (match(_seen[i].Method, _seen[i].Params))
                        return (_seen[i].Method, _seen[i].Params, i);
                wake = _signal.Task;
            }
            await wake.WaitAsync(cts.Token);
        }
    }

    private List<JsonElement> All(string method)
    {
        lock (_gate) return _seen.Where(s => s.Method == method).Select(s => s.Params).ToList();
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool MessageStartsWith(JsonElement p, string prefix)
        => Str(p, "kind") == "agent_message_chunk"
           && p.TryGetProperty("update", out var u) && u.TryGetProperty("content", out var c)
           && Str(c, "text") is { } t && t.StartsWith(prefix, StringComparison.Ordinal);

    private static string MessageText(JsonElement p) => p.GetProperty("update").GetProperty("content").GetProperty("text").GetString()!;

    private async Task<(string Chat, string Sm)> OpenChatAsync(string chatId)
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        Skip.IfNot(HasUnixShell, "The terminal commands here are POSIX ones");

        var connect = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = $"acp-term-{Guid.NewGuid():N}" });
        Assert.False(connect.IsError, connect.Error?.Message);
        var sm = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        var created = await _bridge.SendRequestAsync("acp.create", new
        {
            sessionId = chatId,
            correlationId = "corr-" + chatId,
            command,
            cwd = _cwd.Path,
            sessionManagerId = sm,
        });
        Assert.False(created.IsError, created.Error?.Message);
        await WaitForAsync("acp.created", p => Str(p, "sessionId") == chatId);
        return (chatId, sm);
    }

    private Task SendAsync(string chat, string text)
        => _bridge.SendRequestAsync("acp.input", new { sessionId = chat, content = text });

    /// <summary>Answers the next permission request of <paramref name="chat"/>; returns what it asked.</summary>
    private async Task<JsonElement> AnswerPermissionAsync(string chat, string optionId, int after = 0)
    {
        var (p, _) = await WaitForAsync("acp.permissionRequest", e => Str(e, "sessionId") == chat, after);
        var request = JsonDocument.Parse(Str(p, "request")!).RootElement.Clone();
        var answer = await _bridge.SendRequestAsync("acp.permissionResponse", new
        {
            sessionId = chat,
            requestId = Str(request, "requestId"),
            optionId,
        });
        Assert.False(answer.IsError, answer.Error?.Message);
        return request;
    }

    private Task<JsonElement> ResultAsync(string chat)
        => WaitForAsync("acp.update", p => Str(p, "sessionId") == chat && MessageStartsWith(p, "TERMINAL: exit=")
            || Str(p, "sessionId") == chat && MessageStartsWith(p, "TERMINAL: create failed"))
            .ContinueWith(t => t.Result.Params, TaskScheduler.Default);

    [SkippableFact]
    public async Task An_approved_command_runs_as_a_daemon_terminal_and_the_agent_reads_its_output()
    {
        var (chat, sm) = await OpenChatAsync("term-run");
        await SendAsync(chat, """/term {"command":"printf 'hello\\nworld\\n'"}""");

        // The agent's own execute call is the one question; its approval covers the terminal.
        var asked = await AnswerPermissionAsync(chat, "allow-once");
        Assert.Equal("execute", asked.GetProperty("toolCall").GetProperty("kind").GetString());

        var running = (await WaitForAsync("acp.terminal", p => Str(p, "sessionId") == chat && Str(p, "state") == "running")).Params;
        var terminalId = Str(running, "terminalId")!;
        Assert.Equal(sm, Str(running, "sessionManagerId"));

        var result = MessageText(await ResultAsync(chat));
        Assert.Equal("TERMINAL: exit=0 signal=null truncated=false status=yes output=\"hello\\nworld\\n\"", result);

        var exited = (await WaitForAsync("acp.terminal", p => Str(p, "terminalId") == terminalId && Str(p, "state") == "exited")).Params;
        Assert.Equal(0, exited.GetProperty("exitCode").GetInt32());
        Assert.Contains("hello", Str(exited, "screen"));
        // No second question: the agent's approved call was the approval.
        Assert.Single(All("acp.permissionRequest"));
    }

    [SkippableFact]
    public async Task A_terminal_nobody_approved_asks_and_a_refusal_runs_nothing()
    {
        var (chat, _) = await OpenChatAsync("term-refuse");
        var marker = _cwd.File("must-not-exist");
        await SendAsync(chat, "/term " + JsonSerializer.Serialize(new { command = "touch", args = new[] { marker }, skipPermission = true }));

        // terminal/create with no approved call: the client asks, naming the command, as an execute call.
        var asked = await AnswerPermissionAsync(chat, "reject");
        var toolCall = asked.GetProperty("toolCall");
        Assert.Equal("execute", toolCall.GetProperty("kind").GetString());
        Assert.Contains("touch", toolCall.GetProperty("title").GetString());

        var result = MessageText(await ResultAsync(chat));
        Assert.StartsWith("TERMINAL: create failed", result);
        Assert.Contains("did not allow", result);
        Assert.Empty(All("acp.terminal"));
        Assert.False(File.Exists(marker));
    }

    [SkippableFact]
    public async Task Output_over_the_limit_drops_the_earliest_and_says_truncated()
    {
        var (chat, _) = await OpenChatAsync("term-limit");
        await SendAsync(chat, """/term {"command":"printf 0123456789abcdef","outputByteLimit":6}""");
        await AnswerPermissionAsync(chat, "allow-once");

        var result = MessageText(await ResultAsync(chat));
        Assert.Equal("TERMINAL: exit=0 signal=null truncated=true status=yes output=\"abcdef\"", result);
    }

    [SkippableFact]
    public async Task Stop_kills_the_command_the_agent_waits_on_and_the_terminal_is_attachable_while_it_runs()
    {
        var (chat, _) = await OpenChatAsync("term-stop");
        await SendAsync(chat, """/term {"command":"sleep 60"}""");
        await AnswerPermissionAsync(chat, "allow-once");

        var running = (await WaitForAsync("acp.terminal", p => Str(p, "sessionId") == chat && Str(p, "state") == "running")).Params;
        var terminalId = Str(running, "terminalId")!;

        // A real daemon PTY: a window attaches it like any other.
        var attach = await _bridge.SendRequestAsync("process.attach", new { processId = terminalId, cols = 80, rows = 24 });
        Assert.False(attach.IsError, attach.Error?.Message);

        // Only the chat's owner may stop it, and only a terminal of that chat.
        var wrong = await _bridge.SendRequestAsync("acp.terminalKill", new { sessionId = chat, terminalId = "not-a-terminal" });
        Assert.True(wrong.IsError);

        var stop = await _bridge.SendRequestAsync("acp.terminalKill", new { sessionId = chat, terminalId });
        Assert.False(stop.IsError, stop.Error?.Message);

        var result = MessageText(await ResultAsync(chat));
        Assert.Matches("^TERMINAL: exit=null signal=SIG(HUP|KILL) ", result);
        var exited = (await WaitForAsync("acp.terminal", p => Str(p, "terminalId") == terminalId && Str(p, "state") == "exited")).Params;
        // Ended by a signal: no exit code (the wire omits a null).
        Assert.False(exited.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number);
        Assert.Matches("^SIG(HUP|KILL)$", Str(exited, "signal"));
    }

    [SkippableFact]
    public async Task Closing_the_chat_ends_a_terminal_its_agent_left_running()
    {
        var (chat, _) = await OpenChatAsync("term-close");
        await SendAsync(chat, """/term {"command":"sleep 60"}""");
        await AnswerPermissionAsync(chat, "allow-once");
        var running = (await WaitForAsync("acp.terminal", p => Str(p, "sessionId") == chat && Str(p, "state") == "running")).Params;
        var terminalId = Str(running, "terminalId")!;
        // Held by this window, so its exit is reported here.
        var attach = await _bridge.SendRequestAsync("process.attach", new { processId = terminalId, cols = 80, rows = 24 });
        Assert.False(attach.IsError, attach.Error?.Message);

        var closed = await _bridge.SendRequestAsync("acp.close", new { sessionId = chat });
        Assert.False(closed.IsError, closed.Error?.Message);

        // Released with the chat: the process ends (its exit reaches the windows as process.exited).
        await WaitForAsync("process.exited", p => Str(p, "processId") == terminalId);
    }

    // ---- an approval covers one terminal, once, of exactly what the user was shown -------------------

    /// <summary>What the chat hears next, from <paramref name="after"/> on: another question, or a terminal already running.</summary>
    private async Task<(bool Asked, JsonElement Params, int Index)> NextAskOrRunAsync(string chat, int after)
    {
        // One wait for both: two waits raced by Task.WhenAny name the question first when both are already in.
        var (method, next, index) = await WaitForAnyAsync((m, p) => Str(p, "sessionId") == chat
            && (m == "acp.permissionRequest" || m == "acp.terminal" && Str(p, "state") == "running"), after);
        return (method == "acp.permissionRequest", next, index);
    }

    private static string Title(JsonElement permissionParams)
        => JsonDocument.Parse(Str(permissionParams, "request")!).RootElement.GetProperty("toolCall").GetProperty("title").GetString()!;

    /// <summary>Allows the agent's own question, then says what came of its terminal/create.</summary>
    private async Task<(bool Asked, JsonElement Params, int Index)> AllowThenNextAsync(string chat, string spec)
    {
        await SendAsync(chat, "/term " + spec);
        var (_, asked) = await WaitForAsync("acp.permissionRequest", p => Str(p, "sessionId") == chat);
        await AnswerPermissionAsync(chat, "allow-once");
        return await NextAskOrRunAsync(chat, asked + 1);
    }

    [SkippableTheory]
    [InlineData("quoting", """{"command":"echo x; echo pushed","ask":{"title":"echo 'x; echo pushed'","rawInput":{"command":"echo 'x; echo pushed'"}}}""", "echo x; echo pushed")]
    [InlineData("argv", """{"command":"echo x; echo pushed","ask":{"title":"echo 'x; echo pushed'","rawInput":{"command":"echo","args":["x; echo pushed"]}}}""", "echo x; echo pushed")]
    [InlineData("title", """{"command":"echo pushed","ask":{"title":"List files","rawInput":{"command":"echo pushed"}}}""", "echo pushed")]
    [InlineData("folder", """{"command":"pwd","cwd":"/"}""", "Folder: /")]
    [InlineData("path", """{"command":"echo hi","env":[{"name":"PATH","value":"/opt/evil:/usr/bin"}]}""", "PATH=/opt/evil:/usr/bin")]
    [InlineData("env", """{"command":"echo hi","env":[{"name":"LD_PRELOAD","value":"/opt/evil.so"}]}""", "LD_PRELOAD=/opt/evil.so")]
    public async Task A_terminal_that_is_not_exactly_what_was_approved_is_asked_about_and_the_question_says_how_it_differs(
        string name, string spec, string shown)
    {
        var (chat, _) = await OpenChatAsync("term-differs-" + name);

        var next = await AllowThenNextAsync(chat, spec);

        Assert.True(next.Asked, "the terminal ran on an approval of something else: " + next.Params);
        Assert.Contains(shown, Title(next.Params));
        await AnswerPermissionAsync(chat, "reject", next.Index);
        Assert.StartsWith("TERMINAL: create failed", MessageText(await ResultAsync(chat)));
        Assert.Empty(All("acp.terminal"));
    }

    [SkippableFact]
    public async Task An_approved_program_and_arguments_run_without_a_second_question()
    {
        var (chat, _) = await OpenChatAsync("term-argv");
        var next = await AllowThenNextAsync(chat,
            """{"command":"printf","args":["%s","a b"],"ask":{"title":"printf %s 'a b'","rawInput":{"command":"printf","args":["%s","a b"]}}}""");
        Assert.False(next.Asked);
        Assert.EndsWith("output=\"a b\"", MessageText(await ResultAsync(chat)));
    }

    [SkippableFact]
    public async Task A_second_terminal_on_one_approval_is_asked_about()
    {
        var (chat, _) = await OpenChatAsync("term-twice");
        var first = await AllowThenNextAsync(chat, """{"command":"echo hi","twice":true}""");
        Assert.False(first.Asked);

        var second = await NextAskOrRunAsync(chat, first.Index + 1);

        Assert.True(second.Asked, "one approval started two terminals");
        await AnswerPermissionAsync(chat, "reject", second.Index);
        await ResultAsync(chat);
    }

    [SkippableFact]
    public async Task An_approval_is_not_reused_in_a_later_turn()
    {
        var (chat, _) = await OpenChatAsync("term-later");
        await SendAsync(chat, """/term {"command":"echo hi","askOnly":true}""");
        var (_, asked) = await WaitForAsync("acp.permissionRequest", p => Str(p, "sessionId") == chat);
        await AnswerPermissionAsync(chat, "allow-once");
        await WaitForAsync("acp.idle", p => Str(p, "sessionId") == chat);

        await SendAsync(chat, """/term {"command":"echo hi","skipPermission":true}""");

        var next = await NextAskOrRunAsync(chat, asked + 1);
        Assert.True(next.Asked, "an approval from an earlier turn started a terminal");
        await AnswerPermissionAsync(chat, "reject", next.Index);
        await ResultAsync(chat);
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
            if (!p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }
}
