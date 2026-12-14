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
        using var cts = TestTimeouts.HangToken();
        while (true)
        {
            Task wake;
            lock (_gate)
            {
                for (var i = after; i < _seen.Count; i++)
                    if (_seen[i].Method == method && (match is null || match(_seen[i].Params)))
                        return (_seen[i].Params, i);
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
            cwd = Path.GetTempPath(),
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
        await SendAsync(chat, """/term {"command":"printf","args":["hello\\nworld\\n"]}""");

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
        await SendAsync(chat, """/term {"command":"touch","args":["/tmp/acp-term-must-not-exist"],"skipPermission":true}""");

        // terminal/create with no approved call: the client asks, naming the command, as an execute call.
        var asked = await AnswerPermissionAsync(chat, "reject");
        var toolCall = asked.GetProperty("toolCall");
        Assert.Equal("execute", toolCall.GetProperty("kind").GetString());
        Assert.Contains("touch", toolCall.GetProperty("title").GetString());

        var result = MessageText(await ResultAsync(chat));
        Assert.StartsWith("TERMINAL: create failed", result);
        Assert.Contains("did not allow", result);
        Assert.Empty(All("acp.terminal"));
        Assert.False(File.Exists("/tmp/acp-term-must-not-exist"));
    }

    [SkippableFact]
    public async Task Output_over_the_limit_drops_the_earliest_and_says_truncated()
    {
        var (chat, _) = await OpenChatAsync("term-limit");
        await SendAsync(chat, """/term {"command":"printf","args":["0123456789abcdef"],"outputByteLimit":6}""");
        await AnswerPermissionAsync(chat, "allow-once");

        var result = MessageText(await ResultAsync(chat));
        Assert.Equal("TERMINAL: exit=0 signal=null truncated=true status=yes output=\"abcdef\"", result);
    }

    [SkippableFact]
    public async Task Stop_kills_the_command_the_agent_waits_on_and_the_terminal_is_attachable_while_it_runs()
    {
        var (chat, _) = await OpenChatAsync("term-stop");
        await SendAsync(chat, """/term {"command":"sleep","args":["60"]}""");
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
        await SendAsync(chat, """/term {"command":"sleep","args":["60"]}""");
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
                FileName = "node",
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
