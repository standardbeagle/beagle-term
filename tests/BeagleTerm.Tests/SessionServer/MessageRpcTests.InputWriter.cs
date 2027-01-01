using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// <see cref="TerminalInputWriter"/>'s policy matrix, called directly: the one path every terminal write
/// takes (process.input, send-keys, typed messages, daemon notes, the mailbox ping). The callers' own
/// suites pin their wire replies; these pin each guard on its own.
/// </summary>
public partial class MessageRpcTests
{
    private static InputPolicy Gated(ActivityGate gate, DraftRule draft = DraftRule.None, bool screen = true,
        bool agent = false, bool owner = false) => new(screen, gate, agent, owner, draft);

    private static Task<InputOutcome> WriteAsync(Rig rig, ManagedProcess target, InputPolicy policy, string text = "hi",
        bool submit = true, InputCaller? caller = null) =>
        rig.Processes.Input.WriteAsync(target, InputPayload.Line(text, submit), policy, caller, CancellationToken.None)
            .WaitAsync(Bound);

    private static InputCaller CallerOf(Peer peer, ManagedProcess target, params string[] forced) => new(
        peer.Client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(3, "msg.send", new { }))!,
        null, new HashSet<string>(forced, StringComparer.Ordinal), new OwnershipGuard.Subject(target.Id, target.Model.Name));

    [Theory]
    [InlineData("IdleOnly", ActivityClassifier.Idle, true)]
    [InlineData("IdleOnly", ActivityClassifier.NeedsInput, false)]
    [InlineData("IdleOnly", ActivityClassifier.Working, false)]
    [InlineData("IdleOrNeedsInput", ActivityClassifier.Idle, true)]
    [InlineData("IdleOrNeedsInput", ActivityClassifier.NeedsInput, true)]
    [InlineData("IdleOrNeedsInput", ActivityClassifier.Working, false)]
    [InlineData("Any", ActivityClassifier.Working, true)]
    [InlineData("Unchecked", ActivityClassifier.Working, true)]
    public async Task Writer_ActivityGate_LetsAWriteThroughOnlyInTheStatesItNames(string gateName, string state, bool written)
    {
        var gate = Enum.Parse<ActivityGate>(gateName);
        var rig = NewRig(mateCommand: "installer"); // no agent: what its question takes is for the gate alone to say
        rig.Mate.ReportActivity(state, null, DateTime.UtcNow);
        var o = await WriteAsync(rig, rig.Mate, Gated(gate));
        Assert.Equal(written, o.Written);
        if (written) Assert.Equal("hi\r", rig.MatePty.Typed);
        else
        {
            Assert.Equal(InputOutcome.Busy, o.Reason);
            Assert.Equal(state, o.State);
            Assert.Equal("", rig.MatePty.Typed);
        }
    }

    [Fact]
    public async Task Writer_ALineForAScreen_IsRefusedForAPipesProcess_WhileRawInputReachesIt()
    {
        var rig = NewRig();
        Assert.Equal(InputOutcome.NoTerminal, (await WriteAsync(rig, rig.Chat, Gated(ActivityGate.Any))).Reason);
        Assert.True((await WriteAsync(rig, rig.Chat, Gated(ActivityGate.Unchecked, screen: false))).Written);
    }

    [Fact]
    public async Task Writer_AgentPromptRule_RefusesAShell_AndTakesAnAgentWithPromptRules()
    {
        var rig = NewRig();
        ProcessTokens.Issue("p-lead");
        ProcessTokens.Issue("p-mate");
        rig.Lead.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        Assert.Equal(InputOutcome.NotAnAgent, (await WriteAsync(rig, rig.Lead, InputPolicy.MailboxPing)).Reason);
        Assert.Equal("", rig.LeadPty.Typed);
        Assert.True((await WriteAsync(rig, rig.Mate, InputPolicy.MailboxPing)).Written);
    }

    [Fact]
    public async Task Writer_OwnershipRule_RefusesAWindowHeldTerminal_AndAsksOnlyWhenTheCallerForcesUser()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var policy = Gated(ActivityGate.IdleOrNeedsInput, owner: true);

        var refused = await WriteAsync(rig, rig.Mate, policy, caller: CallerOf(rig.Cli, rig.Mate));
        Assert.Equal(InputOutcome.UserHeld, refused.Reason);
        Assert.Null(refused.HolderClientId); // the window's id never goes to a non-window caller
        Assert.Equal(rig.Window.Client.Id, refused.Holder);

        // force "user" asks; with no consent surface wired there is nobody to answer, and that is a no.
        var asked = await WriteAsync(rig, rig.Mate, policy, caller: CallerOf(rig.Cli, rig.Mate, OwnershipGuard.ForceUser));
        Assert.Equal("user-no-answer", asked.Reason);
        Assert.Equal("", rig.MatePty.Typed);

        // The holder itself types freely; a daemon write (no caller) is not an ownership question.
        Assert.True((await WriteAsync(rig, rig.Mate, policy, caller: CallerOf(rig.Window, rig.Mate))).Written);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow); // that write was an answer: idle again
        Assert.True((await WriteAsync(rig, rig.Mate, InputPolicy.DaemonNote)).Written);
    }

    [Theory]
    [InlineData("None", true, false)]          // not waited for at all
    [InlineData("WaitThenType", true, true)]   // waited out, then typed after the user's text
    [InlineData("WaitThenSkip", false, true)]  // waited out, and skipped: their text is still there
    public async Task Writer_DraftRule_DecidesWhatAWalkedAwayDraftDoes(string ruleName, bool written, bool waits)
    {
        var rule = Enum.Parse<DraftRule>(ruleName);
        var rig = NewRig();
        var time = DraftClock(rig);
        rig.Mate.Draft.ObserveUser("half"u8);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var write = rig.Processes.Input.WriteAsync(rig.Mate, InputPayload.Line("hi", submit: true),
            Gated(ActivityGate.IdleOnly, rule), null, CancellationToken.None);
        Assert.Equal(!waits, write.IsCompleted);
        time.Advance(UserDraft.DefaultWait + TimeSpan.FromSeconds(1));
        var o = await write.WaitAsync(Bound);

        Assert.Equal(written, o.Written);
        Assert.Equal(waits, o.Draft.Held);
        if (!written) Assert.Equal(InputOutcome.DraftPresent, o.Reason);
        Assert.Equal(written ? "hi\r" : "", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Writer_WaitIfSubmits_HoldsOnlyInputThatPressesEnter()
    {
        var rig = NewRig();
        var time = DraftClock(rig);
        rig.Mate.Draft.ObserveUser("half"u8);

        var keys = await rig.Processes.Input.WriteAsync(rig.Mate, InputPayload.Raw(B64("abc")), InputPolicy.AgentKeys,
            null, CancellationToken.None).WaitAsync(Bound);
        Assert.True(keys.Written);
        Assert.False(keys.Draft.Held);

        var enter = rig.Processes.Input.WriteAsync(rig.Mate, InputPayload.Raw(B64("\r")), InputPolicy.AgentKeys,
            null, CancellationToken.None);
        Assert.False(enter.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(3));
        rig.Mate.Draft.ObserveUser("\r"u8);
        var o = await enter.WaitAsync(Bound);
        Assert.True(o.Written);
        Assert.Equal(3000, (long)o.Draft.Waited.TotalMilliseconds);
    }

    [Fact]
    public async Task Writer_ALine_IsOneLineWithNoControlCharacters_CappedBeforeItsEnter()
    {
        var rig = NewRig();
        var payload = InputPayload.Line("a\nb\u001b[0m\u0003c", submit: true, maxChars: 5);
        Assert.True((await rig.Processes.Input.WriteAsync(rig.Mate, payload, Gated(ActivityGate.Unchecked), null,
            CancellationToken.None).WaitAsync(Bound)).Written);
        Assert.Equal("a b[0\r", rig.MatePty.Typed);
        Assert.Equal("x y", Encoding.UTF8.GetString(Convert.FromBase64String(InputPayload.Line("x\ty", submit: false).Base64)));
    }

    [Fact]
    public async Task Writer_ADeferredPayload_IsMadeOnlyAfterTheGuards_AndNullWritesNothing()
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var made = 0;
        var busy = await rig.Processes.Input.WriteAsync(rig.Mate, () => { made++; return InputPayload.Line("x", true); },
            Gated(ActivityGate.IdleOnly), null, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(InputOutcome.Busy, busy.Reason);
        Assert.Equal(0, made);

        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var none = await rig.Processes.Input.WriteAsync(rig.Mate, () => null, Gated(ActivityGate.IdleOnly), null,
            CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(InputOutcome.NothingToWrite, none.Reason);
        Assert.Equal("", rig.MatePty.Typed);
    }

    // ---- a remote window's keys (RemoteUserKeys) --------------------------------------------------

    private static Task<InputOutcome> RemoteKeysAsync(Rig rig, string text, InputCaller caller) =>
        rig.Processes.Input.WriteAsync(rig.Mate, InputPayload.Raw(B64(text)), InputPolicy.RemoteUserKeys, caller,
            CancellationToken.None);

    [Fact]
    public void KeysFrom_GivesTheLocalWindowUserKeys_ARemoteWindowRemoteUserKeys_AndAnyoneElseAgentKeys()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        Assert.Same(InputPolicy.UserKeys, InputPolicy.KeysFrom(rig.Window.Client));
        Assert.Same(InputPolicy.RemoteUserKeys, InputPolicy.KeysFrom(rig.Other.Client));
        Assert.Same(InputPolicy.AgentKeys, InputPolicy.KeysFrom(rig.Cli.Client));
        Assert.False(InputPolicy.RemoteUserKeys.FromUser);
        Assert.Equal("input.remote", InputPolicy.RemoteUserKeys.LogName);
    }

    /// <summary>
    /// A device's keys (a phone, through the web host — or a local window relaying one with device: true) are held
    /// to the device rules; Full terminal lifts only the agent-only rule. A flag never widens anything: an agent
    /// asking for device or fullTerminal still gets AgentKeys.
    /// </summary>
    [Fact]
    public void KeysFrom_ADevice_IsAgentOnly_UnlessFullTerminal_AndTheFlagsOnlyNarrow()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        Assert.Same(InputPolicy.RemoteUserKeys, InputPolicy.KeysFrom(rig.Window.Client, device: true));
        Assert.Same(InputPolicy.RemoteFullTerminalKeys, InputPolicy.KeysFrom(rig.Window.Client, device: true, fullTerminal: true));
        Assert.Same(InputPolicy.RemoteFullTerminalKeys, InputPolicy.KeysFrom(rig.Other.Client, fullTerminal: true));
        Assert.Same(InputPolicy.AgentKeys, InputPolicy.KeysFrom(rig.Cli.Client, device: true, fullTerminal: true));
        Assert.True(InputPolicy.RemoteUserKeys.AgentOnly);
        Assert.False(InputPolicy.RemoteFullTerminalKeys.AgentOnly);
        Assert.True(InputPolicy.RemoteUserKeys.RefuseSecretPrompt);
        Assert.True(InputPolicy.RemoteFullTerminalKeys.RefuseSecretPrompt);
        Assert.Equal(DraftRule.RefuseIfPresent, InputPolicy.RemoteFullTerminalKeys.Draft);
    }

    [Fact]
    public async Task RemoteUserKeys_IntoAPlainShell_AreRefused_FullTerminalTypesThem()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));

        var shell = await rig.Processes.Input.WriteAsync(rig.Lead, InputPayload.Raw(B64("ls")), InputPolicy.RemoteUserKeys,
            CallerOf(rig.Other, rig.Lead), CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(InputOutcome.NotAnAgent, shell.Reason);
        Assert.Equal("", rig.LeadPty.Typed);

        var full = await rig.Processes.Input.WriteAsync(rig.Lead, InputPayload.Raw(B64("ls")), InputPolicy.RemoteFullTerminalKeys,
            CallerOf(rig.Other, rig.Lead), CancellationToken.None).WaitAsync(Bound);
        Assert.True(full.Written);
        Assert.Equal("ls", rig.LeadPty.Typed);
    }

    /// <summary>
    /// A terminal the desktop window holds takes a remote window's keys only with that holder named in force:
    /// no consent question (the user is the one typing, on another device), and force "user" is no shortcut.
    /// </summary>
    [Fact]
    public async Task RemoteUserKeys_IntoAHeldTerminal_PassOnlyWithTheHolderNamed()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        var phone = rig.Other;

        var held = await RemoteKeysAsync(rig, "y", CallerOf(phone, rig.Mate)).WaitAsync(Bound);
        Assert.Equal(InputOutcome.Held, held.Reason);
        Assert.Equal(rig.Window.Client.Id, held.Holder);

        var forcedUser = await RemoteKeysAsync(rig, "y", CallerOf(phone, rig.Mate, OwnershipGuard.ForceUser)).WaitAsync(Bound);
        Assert.Equal(InputOutcome.Held, forcedUser.Reason);
        Assert.Equal("", rig.MatePty.Typed);

        var named = await RemoteKeysAsync(rig, "y", CallerOf(phone, rig.Mate, rig.Window.Client.Id)).WaitAsync(Bound);
        Assert.True(named.Written);
        Assert.Equal("y", rig.MatePty.Typed);
    }

    [Fact]
    public async Task RemoteUserKeys_IntoAnUnheldTerminal_AreTyped_AndTheHolderIsNotTheQuestion()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        Assert.True((await RemoteKeysAsync(rig, "ls", CallerOf(rig.Other, rig.Mate)).WaitAsync(Bound)).Written);
        Assert.Equal("ls", rig.MatePty.Typed);
    }

    /// <summary>
    /// A device's keys never land beside a line someone is typing at the computer: not an Enter that would submit
    /// it, and not an Esc or ^C that would clear it either. Nothing is written, and the draft is untouched.
    /// </summary>
    [Fact]
    public async Task RemoteUserKeys_AreRefused_WhileTheDesktopHasADraft()
    {
        var rig = NewRig(windowDeclared: true);
        Assert.True(rig.Other.Client.TryDeclareWindow(WindowOrigin.Remote));
        DraftClock(rig);
        rig.Mate.Draft.ObserveUser("half"u8);

        foreach (var key in new[] { "abc", "\r", "\x1b", "\x03" })
        {
            var o = await RemoteKeysAsync(rig, key, CallerOf(rig.Other, rig.Mate)).WaitAsync(Bound);
            Assert.Equal(InputOutcome.DraftPresent, o.Reason);
        }
        Assert.Equal("", rig.MatePty.Typed);
        Assert.Equal(4, rig.Mate.Draft.Length);
    }
}
