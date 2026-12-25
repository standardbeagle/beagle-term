using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// A paired phone's input (W5, docs/design/web-client/DESIGN.md): what the session server lets a device type, and
/// how. The decisions are the daemon's — a device is held to an agent's terminal unless Full terminal, never types
/// into a secret prompt, and its compose box is the user's own words, typed now — a terminal is never queued by
/// BeagleTerm (a busy TUI queues a typed line itself) — and never beside an unsent line at the computer.
/// </summary>
public partial class MessageRpcTests
{
    private static async Task<(ManagedProcess Agent, ChunkPty Pty)> AgentShowingAsync(Rig rig, FakeTimeProvider time, string screen,
        string command = "claude")
    {
        var pty = new ChunkPty(time);
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-dev-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm-7", Kind = ProcessKind.Pty,
            Command = command, Name = command, StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null) { ProcessTable = () => [] };
        agent.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(agent);
        pty.Feed(screen);
        // The row the cursor ends on, as text (the escapes before it clear the screen and home the cursor).
        var last = System.Text.RegularExpressions.Regex.Replace(screen.Split('\n')[^1], @"\x1b\[[0-9;]*[A-Za-z]", "");
        await Until(() => agent.Pump.TryScreenTailAndCursor(1, 400).CursorLine?.TrimEnd() == last.TrimEnd(),
            "the screen shows its last line");
        return (agent, pty);
    }

    private static System.Text.Json.JsonElement DeliveryTo(System.Text.Json.JsonElement reply, string processId) =>
        Result(reply).GetProperty("results").EnumerateArray().Single(d => d.GetProperty("processId").GetString() == processId);

    [Theory]
    [InlineData("Password: ")]
    [InlineData("Enter passphrase for key '/home/u/.ssh/id_ed25519': ")]
    [InlineData("[sudo] password for andy: ")]
    [InlineData("Verification code: ")]
    public async Task DeviceKeys_IntoASecretPrompt_AreRefused_AndNothingIsTyped(string prompt)
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var time = WriterClock(rig);
        var (agent, pty) = await AgentShowingAsync(rig, time, "\x1b[2J\x1b[H" + prompt);

        foreach (var policy in new[] { InputPolicy.RemoteUserKeys, InputPolicy.RemoteFullTerminalKeys })
        {
            var o = await rig.Processes.Input.WriteAsync(agent, InputPayload.Raw(B64("hunter2\r")), policy,
                CallerOf(rig.Other, agent), CancellationToken.None).WaitAsync(Bound);
            Assert.Equal(InputOutcome.SecretPrompt, o.Reason);
        }
        Assert.Equal("", pty.Typed);
    }

    [Theory]
    [InlineData("Do you want to proceed? [y/N] ")]
    [InlineData("> ")]
    [InlineData("The password was rotated yesterday.")]
    [InlineData("password reset: done")]
    public void SecretPrompt_IsAPromptForOne_NotAMentionOfOne(string line) =>
        Assert.False(ActivityClassifier.IsSecretPrompt(line));

    [Theory]
    [InlineData("Password: ")]
    [InlineData("Password: ****")]
    [InlineData("Passphrase: ####")]
    [InlineData("Enter your API key: \u2022\u2022\u2022")]
    public void SecretPrompt_IsStillOne_WithASignForEachLetterGiven(string line) =>
        Assert.True(ActivityClassifier.IsSecretPrompt(line));

    [Fact]
    public async Task DeviceMessage_IsRefusedAMailbox_AndATypedOneIsTheUsersOwnWords()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);

        // A phone has no mailbox to read an answer from: compose is typed, nothing else.
        var mailbox = await CallAsync(rig, rig.Other, "msg.send", new { to = agent.Model.Id, text = "hi", mode = "mailbox" });
        Assert.Equal("bad-mode", Reason(mailbox));

        var send = CallAsync(rig, rig.Other, "msg.send", new { to = agent.Model.Id, text = "run the tests", mode = "typed" });
        await Until(() => pty.Writes.Length >= 1, "the line is written");
        // No "[from …]" header: the user typed it, on another device.
        Assert.Equal("run the tests", pty.Writes[0].Text);
        await ShowBoxAsync(agent, pty, "run the tests");
        await AdvanceUntil(time, () => pty.Writes.Length == 2, "the Enter");
        await ShowBoxAsync(agent, pty, "");
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
    }

    [Fact]
    public async Task DeviceMessage_IntoABusyAgent_IsTypedNow_NotHeldForItsPrompt()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);
        agent.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        // The phone's compose box, as the GUI relays it (ScreenHandler): typed, interrupt, never whenReady.
        var send = CallAsync(rig, rig.Other, "msg.send",
            new { to = agent.Model.Id, text = "and the docs", mode = "typed", interrupt = true });
        await Until(() => pty.Writes.Length >= 1, "the line is written while the agent is working");
        Assert.Equal("and the docs", pty.Writes[0].Text);
        await ShowBoxAsync(agent, pty, "and the docs");
        await AdvanceUntil(time, () => pty.Writes.Length == 2, "the Enter");
        await ShowBoxAsync(agent, pty, ""); // the TUI took it into its own queue
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.False(d.TryGetProperty("queued", out var q) && q.ValueKind == System.Text.Json.JsonValueKind.True);
    }

    [Fact]
    public async Task DeviceMessage_BesideAnUnsentLineAtTheComputer_IsRefusedAtOnce_AndNothingIsTyped()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);
        agent.UseDraftForTest(new UserDraft(time));
        agent.WriteInput(B64("half a thou"), fromUser: true);
        var typedBefore = pty.Typed;

        var reply = await CallAsync(rig, rig.Other, "msg.send",
            new { to = agent.Model.Id, text = "from the phone", mode = "typed", interrupt = true }).WaitAsync(Bound);
        var d = Delivery(reply, agent.Model.Id);
        Assert.False(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(InputOutcome.DraftPresent, d.GetProperty("reason").GetString());
        Assert.Equal(typedBefore, pty.Typed);
    }

    [Fact]
    public async Task DeviceMessage_IntoAPlainShell_IsRefused_UnlessFullTerminal()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        WriterClock(rig);

        var reply = await CallAsync(rig, rig.Other, "msg.send", new { to = rig.Lead.Model.Id, text = "ls", mode = "typed" });
        var d = DeliveryTo(reply, rig.Lead.Model.Id);
        Assert.False(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(InputOutcome.NotAnAgent, d.GetProperty("reason").GetString());
        Assert.Equal("", rig.LeadPty.Typed);
    }

    /// <summary>"Run a command" on the phone: nobody watches the line go in, so a start-up file's question must not get it as its answer.</summary>
    [Fact]
    public async Task ALineForThePrompt_IsRefusedAtAStartUpQuestion_AndTypedOnceAtThePrompt()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var time = WriterClock(rig);
        var (shell, pty) = await AgentShowingAsync(rig, time, "\x1b[2J\x1b[HWould you like to update? [Y/n] ", "bash");
        var atPrompt = new ShellTty(true, "bash", OwnForeground: true, WaitsForInput: true);
        var tty = atPrompt with { Canonical = true, Echo = true, MapsEnter = true };
        shell.ShellTtyReader = _ => tty;
        async Task<System.Text.Json.JsonElement> SendAsync()
        {
            rig.Other.Sink.SetLength(0);
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(9, "process.input",
                new { processId = shell.Model.Id, data = B64("npm test\r"), device = true, fullTerminal = true, atPrompt = true }))!;
            await rig.Processes.HandleAsync("process.input", rig.Other.Client, request, CancellationToken.None);
            return System.Text.Json.JsonDocument.Parse(Encoding.UTF8.GetString(rig.Other.Sink.ToArray()).Split('\n')[0]).RootElement.Clone();
        }
        static string? Code(System.Text.Json.JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("code").GetString();

        Assert.Equal(InputOutcome.Question, Code(await SendAsync()));

        // Answered; the start-up file works on, with nothing on the row.
        tty = tty with { OthersInGroup = true, WaitsForInput = false };
        pty.Feed("n\r\nLoading\r\n");
        await Until(() => shell.Pump.TryScreenTailAndCursor(1, 400).CursorLine?.Trim() == "", "the row is empty");
        Assert.Equal(InputOutcome.NotAtPrompt, Code(await SendAsync()));
        Assert.Equal("", pty.Typed);

        tty = atPrompt;
        pty.Feed("user@host:~$ ");
        await Until(() => shell.ShellPrompt() == ShellPromptState.AtPrompt, "the prompt shows");
        Assert.True(Result(await SendAsync()).GetProperty("written").GetBoolean());
        Assert.Equal("npm test\r", pty.Typed);
    }

    [Fact]
    public async Task ALocalWindow_RelayingADevice_IsHeldToTheDeviceRules()
    {
        var rig = NewRig(windowDeclared: true);
        WriterClock(rig);
        var reply = await CallAsync(rig, rig.Window, "msg.send",
            new { to = rig.Lead.Model.Id, text = "ls", mode = "typed", device = true });
        var d = DeliveryTo(reply, rig.Lead.Model.Id);
        Assert.Equal(InputOutcome.NotAnAgent, d.GetProperty("reason").GetString());
        Assert.Equal("", rig.LeadPty.Typed);
    }
}
