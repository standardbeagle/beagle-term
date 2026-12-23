using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Integration;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Console prompts end to end through a real daemon: <c>sm.exec { prompts: true }</c> → <c>sm.promptOpened</c> →
/// <c>sm.promptAnswer</c> → the command's output, and the secret nowhere a client or a reload can read it.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class ConsolePromptDaemonTests : IAsyncLifetime
{
    private const string Secret = "ghp_FAKE-TOKEN-0123456789";

    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private string _smId = null!;
    private readonly string _sessionKey = "prompt-" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<(string Method, JsonElement Params)> _seen = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _waits = new();

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += OnNotification;
        var connected = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = _sessionKey });
        Assert.False(connected.IsError, connected.Error?.Message);
        _smId = connected.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    public async Task DisposeAsync()
    {
        _bridge.NotificationReceived -= OnNotification;
        await _server.DisposeAsync();
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;
        var copy = p.Clone();
        _seen.Enqueue((e.Method, copy));
        if (copy.TryGetProperty("executionId", out var ex) && ex.GetString() is { } id)
            Wait(e.Method, id).TrySetResult(copy);
    }

    private TaskCompletionSource<JsonElement> Wait(string method, string executionId) =>
        _waits.GetOrAdd(method + "/" + executionId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task<string> Exec(string command, bool prompts = true)
    {
        var resp = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = _smId, bashMode = false, prompts });
        Assert.False(resp.IsError, resp.Error?.Message);
        return resp.Result!.Value.GetProperty("executionId").GetString()!;
    }

    private string Everything => string.Join("\n", _seen.Select(s => s.Method + " " + s.Params.GetRawText()));

    /// <summary>The user's script, against no network: the token reaches the command, and nothing records it.</summary>
    [Fact]
    public async Task SecureReadHost_IsAnswered_AndTheSecretNeverLeavesTheCommand()
    {
        var execId = await Exec(
            // The command must not name the secret (its text is history); it proves receipt by a hash.
            "$t = Read-Host -AsSecureString \"token\"; $p = [Net.NetworkCredential]::new('', $t).Password; " +
            "\"len=$($p.Length) sha=$([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($p))))\"");

        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var prompt = opened.GetProperty("prompt");
        var field = prompt.GetProperty("fields")[0];
        Assert.True(field.GetProperty("secure").GetBoolean());
        Assert.Equal("token", field.GetProperty("label").GetString());

        // A prompt open on the daemon is listed for a window that reloaded.
        var listed = await _bridge.SendRequestAsync("sm.prompts", new { sessionId = _smId });
        Assert.Single(listed.Result!.Value.GetProperty("prompts").EnumerateArray());

        var answered = await _bridge.SendRequestAsync("sm.promptAnswer", new
        {
            sessionId = _smId,
            promptId = prompt.GetProperty("promptId").GetString(),
            values = new Dictionary<string, string> { [field.GetProperty("name").GetString()!] = Secret },
        });
        Assert.False(answered.IsError, answered.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Secret)));
        Assert.Contains($"len={Secret.Length} sha={sha}", Everything);
        var closed = await Wait("sm.promptClosed", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("token: [hidden input]", closed.GetProperty("display").GetString());

        // Nothing a client received carries it; nor does the timeline a reload or a recovered transcript is rebuilt from.
        Assert.DoesNotContain(Secret, Everything);
        var history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionId = _smId });
        var text = history.Result!.Value.GetRawText();
        Assert.Contains("[hidden input]", text);
        Assert.DoesNotContain(Secret, text);
        await _server.Server.FlushTranscriptsForTestsAsync();
        Assert.DoesNotContain(Secret, _server.Server.ReadAllTranscriptsForTests());
    }

    [Fact]
    public async Task CancelAtThePrompt_StopsTheCommand_AsCancelledByUser()
    {
        var execId = await Exec("$x = Read-Host 'name'; 'after'");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var cancel = await _bridge.SendRequestAsync("sm.promptAnswer", new
        {
            sessionId = _smId,
            promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString(),
            cancel = true,
        });
        Assert.False(cancel.IsError, cancel.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        var error = await Wait("sm.error", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("Cancelled by user", error.GetProperty("error").GetString());
        Assert.DoesNotContain("\"after\"", Everything);
    }

    [Fact]
    public async Task NobodyAnswering_StopsTheCommandAfterTheBudget()
    {
        _server.Server.ConsolePrompts.AnswerBudget = TimeSpan.FromMilliseconds(300);
        try
        {
            var execId = await Exec("Read-Host 'name'");
            var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
            Assert.True(complete.GetProperty("cancelled").GetBoolean());
            var error = await Wait("sm.error", execId).Task.WaitAsync(TestTimeouts.Hang);
            Assert.Contains("Nobody answered the prompt", error.GetProperty("error").GetString());
        }
        finally
        {
            _server.Server.ConsolePrompts.AnswerBudget = BeagleTerm.SessionServer.ConsolePromptBroker.DefaultAnswerBudget;
        }
    }

    /// <summary>
    /// Holds a command's stop back until the test lets it go, so the command is always over before it. Holding a callback
    /// on the command's token up instead is not enough: a command that is over takes its token with it, and a callback
    /// that had not begun by then is never called.
    /// </summary>
    private sealed class HeldStop
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Task> _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HeldStop(BeagleTerm.SessionServer.SessionServer server) =>
            server.SendStopForTest = cts =>
            {
                var delivery = DeliverAsync(cts);
                _sent.TrySetResult(delivery);
                return delivery;
            };

        /// <summary>The daemon sent the stop, which has not arrived.</summary>
        public bool Sent => _sent.Task.IsCompleted;

        /// <summary>Lets the stop go, and says whether it still found the command there.</summary>
        public async Task<bool> ArrivesAsync()
        {
            _release.TrySetResult();
            var delivery = await _sent.Task.WaitAsync(TestTimeouts.Hang);
            try { await delivery.WaitAsync(TestTimeouts.Hang); }
            catch (ObjectDisposedException) { return false; }
            return true;
        }

        private async Task DeliverAsync(CancellationTokenSource cts)
        {
            await _release.Task.WaitAsync(TestTimeouts.Hang);
            await cts.CancelAsync();
        }
    }

    [Theory]
    [InlineData(true, "Cancelled by user")]
    [InlineData(false, "Nobody answered the prompt")]
    public async Task ACommandEndedAtItsPrompt_IsCancelled_EvenWhenItEndsBeforeTheStopArrives(bool byUser, string why)
    {
        // The clock is the test's, so the budget passes only once the stop is held.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        _server.Server.ConsolePrompts.UseClockForTest(clock);
        var stop = new HeldStop(_server.Server);
        var execId = await Exec("Read-Host 'name'; 'after'");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        if (byUser)
        {
            var cancel = await _bridge.SendRequestAsync("sm.promptAnswer", new
            {
                sessionId = _smId,
                promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString(),
                cancel = true,
            });
            Assert.False(cancel.IsError, cancel.Error?.Message);
        }
        else
        {
            await LetTheBudgetPass(clock, stop);
        }

        // Finished while the stop is still held.
        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(complete.GetProperty("cancelled").GetBoolean(), complete.GetRawText());
        Assert.Equal(-1, complete.GetProperty("exitCode").GetInt32());
        var error = await Wait("sm.error", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Contains(why, error.GetProperty("error").GetString());
        Assert.DoesNotContain("\"after\"", Everything);

        // The next command runs, so this one is over and forgotten; its stop then finds nothing to stop.
        var next = await Exec("'next'");
        var nextComplete = await Wait("sm.complete", next).Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(nextComplete.GetProperty("cancelled").GetBoolean(), nextComplete.GetRawText());
        Assert.False(await stop.ArrivesAsync());
        Assert.Single(_seen, s => s.Method == "sm.complete" && s.Params.GetProperty("executionId").GetString() == execId);
    }

    /// <summary>Again until it is heard: the budget starts a moment after the prompt is announced.</summary>
    private Task LetTheBudgetPass(Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, HeldStop stop) => Until(() =>
    {
        clock.Advance(_server.Server.ConsolePrompts.AnswerBudget);
        return Task.FromResult(stop.Sent);
    });

    /// <summary>
    /// The window goes away with the prompt open. The prompt stays open (another window or the phone may answer it), and
    /// when nobody does, the timeline a returning window reads says so, with the stop held up here too.
    /// </summary>
    [Fact]
    public async Task ACommandWhoseWindowLeftAtItsPrompt_IsRecordedAsUnanswered()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        _server.Server.ConsolePrompts.UseClockForTest(clock);
        var stop = new HeldStop(_server.Server);
        var execId = await Exec("Read-Host 'name'; 'after'");
        await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        await _server.FirstClientLeavesAsync();
        Assert.Single(_server.Server.ConsolePrompts.OpenFor(_smId));

        await LetTheBudgetPass(clock, stop);

        // The window comes back, under the key its shell has.
        var back = await _server.ConnectAnotherAsync();
        var connected = await Result(back, "sm.connect", new { connectionKind = "local", sessionKey = _sessionKey });
        Assert.Equal(_smId, connected.GetProperty("sessionManagerId").GetString());
        var history = "";
        await Until(async () =>
        {
            history = (await Result(back, "sm.getHistory", new { sessionId = _smId })).GetRawText();
            return history.Contains("\"complete\"", StringComparison.OrdinalIgnoreCase);
        });
        Assert.Contains("Nobody answered the prompt", history);
    }

    private static async Task<JsonElement> Result(ISessionBridge bridge, string method, object args)
    {
        var reply = await bridge.SendRequestAsync(method, args);
        Assert.False(reply.IsError, reply.Error?.Message);
        return reply.Result!.Value;
    }

    private static async Task Until(Func<Task<bool>> met)
    {
        using var bound = new CancellationTokenSource(TestTimeouts.Hang);
        while (!await met()) await Task.Delay(20, bound.Token);
    }

    /// <summary>The command itself stopped (<c>sm.cancel</c>) with its prompt open: cancelled, with no reason to give.</summary>
    [Fact]
    public async Task ACommandStoppedAtItsPrompt_IsCancelled_AndClosesThePrompt()
    {
        var execId = await Exec("Read-Host 'name'; 'after'");
        await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var stopped = await _bridge.SendRequestAsync("sm.cancel", new { sessionId = _smId, executionId = execId });
        Assert.False(stopped.IsError, stopped.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(complete.GetProperty("cancelled").GetBoolean(), complete.GetRawText());
        await Wait("sm.promptClosed", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.DoesNotContain("Cancelled by user", Everything);
        Assert.DoesNotContain("Nobody answered", Everything);
    }

    /// <summary>A command that fails by itself right after its prompt was answered is a failure, never a cancel.</summary>
    [Fact]
    public async Task ACommandThatFailsAfterAnAnsweredPrompt_IsReportedAsFailed()
    {
        var execId = await Exec("$n = Read-Host 'name'; throw \"broken by $n\"");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var prompt = opened.GetProperty("prompt");
        var answered = await _bridge.SendRequestAsync("sm.promptAnswer", new
        {
            sessionId = _smId,
            promptId = prompt.GetProperty("promptId").GetString(),
            values = new Dictionary<string, string> { [prompt.GetProperty("fields")[0].GetProperty("name").GetString()!] = "ada" },
        });
        Assert.False(answered.IsError, answered.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(complete.GetProperty("cancelled").GetBoolean(), complete.GetRawText());
        Assert.NotEqual(0, complete.GetProperty("exitCode").GetInt32());
        var error = await Wait("sm.error", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("broken by ada", error.GetProperty("error").GetString());
    }

    /// <summary>A caller that cannot draw a prompt (no <c>prompts</c> flag: MCP, bctl, an older window) fails at once.</summary>
    [Fact]
    public async Task ACallerThatCannotAnswer_FailsAtOnce()
    {
        var execId = await Exec("$x = Read-Host 'name'; 'after'", prompts: false);
        await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("not run from a BeagleTerm console block", Everything);
        Assert.DoesNotContain(_seen, s => s.Method == "sm.promptOpened");
    }

    [Fact]
    public async Task AnAnswerToAPromptThatIsGone_IsRefused()
    {
        var resp = await _bridge.SendRequestAsync("sm.promptAnswer", new { sessionId = _smId, promptId = "nope", cancel = true });
        Assert.True(resp.IsError);
        Assert.Equal("prompt-gone", resp.Error!.Data!.Value.GetProperty("reason").GetString());
    }

    // ---- answered from the phone (the web host's remote window) -----------------------------------------------

    /// <summary>The web host as the daemon sees it: a remote window, declared on each request it relays.</summary>
    private static Dictionary<string, object?> AsPhone(Dictionary<string, object?> args)
    {
        args["window"] = true;
        args["remote"] = true;
        args["device"] = true;
        return args;
    }

    [Fact]
    public async Task APlainPrompt_AnsweredOnThePhone_ContinuesTheCommand_AndTheDesktopHearsItClosedOnTheWeb()
    {
        var phone = await _server.ConnectAnotherAsync();
        var execId = await Exec("$n = Read-Host 'name'; \"hello-$($n.ToUpperInvariant())\"");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString()!;

        // The phone reads what is asked by the id its host notice names.
        var got = await phone.SendRequestAsync("sm.promptGet", AsPhone(new() { ["promptId"] = promptId }));
        Assert.False(got.IsError, got.Error?.Message);
        Assert.False(got.Result!.Value.GetProperty("prompt").GetProperty("sensitive").GetBoolean());

        var answered = await phone.SendRequestAsync("sm.promptAnswer", AsPhone(new()
        {
            ["promptId"] = promptId,
            ["values"] = new Dictionary<string, string> { ["name"] = "ada" },
        }));
        Assert.False(answered.IsError, answered.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        Assert.Contains("hello-ADA", Everything);
        var closed = await Wait("sm.promptClosed", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("answered", closed.GetProperty("outcome").GetString());
        Assert.Equal("web", closed.GetProperty("on").GetString());

        // The desktop's answer, a moment late, is told where it went — not an error about a missing prompt.
        var late = await _bridge.SendRequestAsync("sm.promptAnswer", new
        {
            sessionId = _smId,
            promptId,
            values = new Dictionary<string, string> { ["name"] = "late" },
        });
        Assert.True(late.IsError);
        Assert.Equal("answered", late.Error!.Data!.Value.GetProperty("reason").GetString());
        Assert.Equal("web", late.Error.Data.Value.GetProperty("on").GetString());
        Assert.Contains("on the web client", late.Error.Message);
        var after = await phone.SendRequestAsync("sm.promptGet", AsPhone(new() { ["promptId"] = promptId }));
        Assert.Equal("answered", after.Result!.Value.GetProperty("ended").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task APromptAnsweredOnTheDesktop_RefusesThePhonesAnswer_SayingWhere()
    {
        var phone = await _server.ConnectAnotherAsync();
        var execId = await Exec("$c = $Host.UI.PromptForChoice('Deploy', 'Go ahead?', @('&Yes', '&No'), 1); \"picked-$c\"");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString()!;

        // The desktop app's bridge answers as the local window it is (window: true), which is what the record names.
        var desk = await _bridge.SendRequestAsync("sm.promptAnswer", new { sessionId = _smId, promptId, choices = new[] { 0 }, window = true });
        Assert.False(desk.IsError, desk.Error?.Message);
        var refused = await phone.SendRequestAsync("sm.promptAnswer", AsPhone(new() { ["promptId"] = promptId, ["choices"] = new[] { 1 } }));
        Assert.True(refused.IsError);
        Assert.Equal("answered", refused.Error!.Data!.Value.GetProperty("reason").GetString());
        Assert.Equal("desktop", refused.Error.Data.Value.GetProperty("on").GetString());

        await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("picked-0", Everything);
    }

    /// <summary>
    /// A secret typed on the phone: refused on the socket unless the web host vouches for a fresh WebAuthn assertion
    /// (approvedBy); with it the command gets the value, and nothing a client, the history or the transcript holds has it.
    /// </summary>
    [Fact]
    public async Task ASecretPrompt_FromThePhone_NeedsAVerifiedDevice_AndTheSecretIsKeptNowhere()
    {
        var phone = await _server.ConnectAnotherAsync();
        var phoneSaw = new ConcurrentQueue<string>();
        phone.NotificationReceived += (_, e) => phoneSaw.Enqueue(e.Method + " " + e.Params?.GetRawText());
        var execId = await Exec(
            "$t = Read-Host -AsSecureString 'token'; $p = [Net.NetworkCredential]::new('', $t).Password; " +
            "\"len=$($p.Length) sha=$([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($p))))\"");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString()!;
        var field = opened.GetProperty("prompt").GetProperty("fields")[0].GetProperty("name").GetString()!;

        var got = await phone.SendRequestAsync("sm.promptGet", AsPhone(new() { ["promptId"] = promptId }));
        Assert.True(got.Result!.Value.GetProperty("prompt").GetProperty("sensitive").GetBoolean());

        var unverified = await phone.SendRequestAsync("sm.promptAnswer", AsPhone(new()
        {
            ["promptId"] = promptId,
            ["values"] = new Dictionary<string, string> { [field] = Secret },
        }));
        Assert.True(unverified.IsError);
        Assert.Equal("verification-required", unverified.Error!.Data!.Value.GetProperty("reason").GetString());
        Assert.DoesNotContain(Secret, unverified.Error.Message);

        var verified = await phone.SendRequestAsync("sm.promptAnswer", AsPhone(new()
        {
            ["promptId"] = promptId,
            ["values"] = new Dictionary<string, string> { [field] = Secret },
            ["approvedBy"] = new Dictionary<string, object?> { ["deviceId"] = "d_phone01", ["method"] = "webauthn" },
        }));
        Assert.False(verified.IsError, verified.Error?.Message);

        var complete = await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Secret)));
        Assert.Contains($"len={Secret.Length} sha={sha}", Everything);
        var closed = await Wait("sm.promptClosed", execId).Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("web", closed.GetProperty("on").GetString());

        Assert.DoesNotContain(Secret, Everything);
        Assert.DoesNotContain(phoneSaw, n => n.Contains(Secret, StringComparison.Ordinal));
        var history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionId = _smId });
        Assert.DoesNotContain(Secret, history.Result!.Value.GetRawText());
        await _server.Server.FlushTranscriptsForTestsAsync();
        Assert.DoesNotContain(Secret, _server.Server.ReadAllTranscriptsForTests());
        Assert.DoesNotContain(Secret, BeagleTerm.SessionServer.ServerLog.ReadAllForTests());
    }

    [Fact]
    public async Task AClientThatIsNoWindow_CannotAnswerAnotherClientsPrompt()
    {
        var stranger = await _server.ConnectAnotherAsync();
        var execId = await Exec("$x = Read-Host 'name'; 'after'");
        var opened = await Wait("sm.promptOpened", execId).Task.WaitAsync(TestTimeouts.Hang);
        var promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString()!;
        var refused = await stranger.SendRequestAsync("sm.promptAnswer", new { promptId, cancel = true });
        Assert.True(refused.IsError);
        Assert.Equal("not-owner", refused.Error!.Data!.Value.GetProperty("reason").GetString());
        await _bridge.SendRequestAsync("sm.promptAnswer", new { sessionId = _smId, promptId, cancel = true });
        await Wait("sm.complete", execId).Task.WaitAsync(TestTimeouts.Hang);
    }
}
