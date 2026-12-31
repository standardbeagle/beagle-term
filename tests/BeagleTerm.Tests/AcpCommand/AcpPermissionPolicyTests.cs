using System.Text.Json;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// The permission levels' rules: which request each level answers, with which option, and which agent mode it asks
/// for. Pure logic — the auto-answer through a real agent is <c>AcpPermissionLevelLifecycleTests</c>.
/// </summary>
public class AcpPermissionPolicyTests
{
    private static JsonElement Request(string? kind, string options) => JsonDocument.Parse(
        "{\"sessionId\":\"s\",\"toolCall\":{\"toolCallId\":\"tc\",\"title\":\"Edit a.txt\""
        + (kind is null ? "" : $",\"kind\":\"{kind}\"") + "},\"options\":" + options + "}").RootElement;

    private const string KindedOptions =
        """[{"optionId":"reject","name":"Reject","kind":"reject_once"},{"optionId":"always","name":"Always","kind":"allow_always"},{"optionId":"once","name":"Allow","kind":"allow_once"}]""";

    [Theory]
    [InlineData("ask", AcpPermissionLevel.Ask)]
    [InlineData("accept-edits", AcpPermissionLevel.AcceptEdits)]
    [InlineData("allow-all", AcpPermissionLevel.AllowAll)]
    [InlineData(" Allow-All ", AcpPermissionLevel.AllowAll)]
    public void Parse_ReadsTheWireSpelling(string text, AcpPermissionLevel level)
    {
        Assert.Equal(level, AcpPermissionPolicy.Parse(text));
        Assert.Equal(level, AcpPermissionPolicy.Parse(AcpPermissionPolicy.Wire(level)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yolo")]
    [InlineData("allow_all")]
    [InlineData("2")]
    public void Parse_NeverGuesses(string? text) => Assert.Null(AcpPermissionPolicy.Parse(text));

    [Theory]
    [InlineData("edit")]
    [InlineData("execute")]
    [InlineData(null)]
    public void Ask_AnswersNothing(string? kind) =>
        Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.Ask, Request(kind, KindedOptions)));

    /// <summary>
    /// Accept edits answers for the project's own files only. agy makes those edits itself and ASKS before one outside
    /// the project (probed 2026-12-14); a yes to every edit request took that question away from the user.
    /// </summary>
    [Theory]
    [InlineData("edit", "src/a.ts", true)]
    [InlineData("edit", "../elsewhere/outside.txt", false)]
    [InlineData("edit", "/etc/hosts", false)]
    [InlineData("edit", ".env", false)]
    [InlineData("edit", ".git/config", false)]
    [InlineData("edit", "AGENTS.md", false)]
    [InlineData("edit", null, false)]              // it does not say which file
    [InlineData("delete", "src/a.ts", false)]
    [InlineData("move", "src/a.ts", false)]
    [InlineData("execute", "src/a.ts", false)]
    [InlineData("read", "src/a.ts", false)]
    [InlineData(null, "src/a.ts", false)]
    public void AcceptEdits_AnswersEditsToTheProjectsOwnFilesOnly(string? kind, string? path, bool answered)
    {
        using var dir = TestTempDir.Create("accept");
        var root = dir.File("proj");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var request = JsonSerializer.SerializeToElement(new
        {
            toolCall = new { toolCallId = "tc", kind, title = "Edit a project file", rawInput = path is null ? null : new { Path = path } },
            options = JsonDocument.Parse(KindedOptions).RootElement,
        });
        var choice = AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AcceptEdits, request, root);
        Assert.Equal(answered, choice is not null);
        if (answered) Assert.Equal("once", choice!.OptionId);
        Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AcceptEdits, request));      // no folder to judge by
    }

    /// <summary>Allow-ONCE, never allow-always: an always would make the agent stop asking, and lowering the level would then do nothing.</summary>
    [Theory]
    [InlineData("edit")]
    [InlineData("execute")]
    [InlineData(null)]
    public void AllowAll_AnswersEverything_WithTheAllowOnceOption(string? kind)
    {
        var choice = AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, Request(kind, KindedOptions));
        Assert.NotNull(choice);
        Assert.Equal("once", choice!.OptionId);
        Assert.Equal("allow_once", choice.Kind);
    }

    [Fact]
    public void AnAgentThatOffersOnlyAllowAlways_IsAnsweredWithIt() =>
        Assert.Equal("always", AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, Request("execute",
            """[{"optionId":"no","kind":"reject_once"},{"optionId":"always","kind":"allow_always"}]"""))!.OptionId);

    [Theory]
    [InlineData("allow")]
    [InlineData("allow_once")]
    [InlineData("approve")]
    public void AnAgentThatSendsNoKinds_IsAnsweredByItsAllowOptionsId(string id) =>
        Assert.Equal(id, AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, Request(null,
            $$"""[{"optionId":"deny","name":"Deny"},{"optionId":"{{id}}","name":"Go"}]"""))!.OptionId);

    /// <summary>A request with nothing that reads as an allow is the user's: BeagleTerm never answers it with a guess.</summary>
    [Theory]
    [InlineData("""[{"optionId":"deny","kind":"reject_once"}]""")]
    [InlineData("""[{"optionId":"proceed-with-caution"}]""")]
    [InlineData("""[]""")]
    public void NoAllowOption_IsAsked(string options) =>
        Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, Request("execute", options)));

    [Fact]
    public void NoRequest_IsAsked() => Assert.Null(AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, null));

    // --- questions and plans ----------------------------------------------------------------------------------------

    /// <summary>What the user is asked to decide, not to permit: no level answers it.</summary>
    public static TheoryData<string, string> Decisions => new()
    {
        { "Cursor's question, one choice per button", """{"toolCall":{"toolCallId":"ask_1_q0","kind":"other"},"options":[{"optionId":"blue","name":"Blue","kind":"allow_once"},{"optionId":"green","name":"Green","kind":"allow_once"},{"optionId":"__ask_question_skip__","name":"Skip","kind":"reject_once"}]}""" },
        { "Codex's finished plan", """{"toolCall":{"toolCallId":"plan-review:1","kind":"switch_mode"},"options":[{"optionId":"implement_plan","kind":"allow_once"},{"optionId":"revise_plan","kind":"reject_once"}]}""" },
        { "an MCP server's message, passed on by Codex", """{"toolCall":{"toolCallId":"elicitation:1","kind":"other"},"options":[{"optionId":"accept","kind":"allow_once"},{"optionId":"decline","kind":"reject_once"}]}""" },
    };

    [Theory]
    [MemberData(nameof(Decisions))]
    public void AQuestionOrAPlan_IsAnsweredByNoLevel(string what, string request)
    {
        var asked = JsonDocument.Parse(request).RootElement;
        foreach (var level in Enum.GetValues<AcpPermissionLevel>())
            Assert.True(AcpPermissionPolicy.AutoAnswer(level, asked, Path.GetTempPath()) is null, $"{what}, at {level}");
        Assert.Null(AcpPermissionPolicy.AllowOnceOption(asked));
    }

    /// <summary>Codex asks for more rights with two ways to allow it once: still a permission, as it can be given for good.</summary>
    [Fact]
    public void TwoWaysToAllowOnce_BesideAnAllowAlways_AreAPermission() =>
        Assert.Equal("allow_permissions_turn", AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AllowAll, Request("other",
            """[{"optionId":"allow_permissions_turn","kind":"allow_once"},{"optionId":"allow_permissions_turn_strict_auto_review","kind":"allow_once"},{"optionId":"allow_permissions_session","kind":"allow_always"},{"optionId":"reject_permissions","kind":"reject_once"}]"""))!.OptionId);

    // --- modes ------------------------------------------------------------------------------------------------------

    /// <summary>What real agy 1.5.30 reports at session/new (probed 2026-12-13).</summary>
    private static AcpConfigOption[] AgyModes(string current) =>
    [
        new() { Id = "model", Category = "model", CurrentValue = "m", Options = [new() { Value = "m" }] },
        new()
        {
            Id = "mode", Name = "Mode", Category = "mode", CurrentValue = current,
            Options = [new() { Value = "default", Name = "Default" }, new() { Value = "accept-edits", Name = "Accept edits" },
                       new() { Value = "plan", Name = "Plan" }],
        },
    ];

    [Fact]
    public void AcceptEdits_SelectsTheAgentsAcceptEditsMode() =>
        Assert.Equal(("mode", "accept-edits"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("default")));

    private static AcpAgentDefinition Agent(string id) => AcpAgentRegistry.Find(id)!;

    /// <summary>
    /// agy's accept-edits mode changes CI files and creates a .bashrc unasked, so at Accept edits agy is kept where it
    /// asks, and brought back there (a resumed chat, one whose user chose the mode); the user's own plan is left alone.
    /// </summary>
    [Fact]
    public void AcceptEdits_KeepsAgyInTheModeWhereItAsks()
    {
        var agy = Agent("agy");
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("default"), agy));
        Assert.Equal(("mode", "default"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("accept-edits"), agy));
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("plan"), agy));
        Assert.Equal("Accept edits", AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.AcceptEdits, AgyModes("accept-edits"), agy));
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.AcceptEdits, AgyModes("default"), agy));
    }

    /// <summary>Only agy, and only Accept edits: every other agent and level answers as it does with no agent named.</summary>
    [Fact]
    public void OtherAgentsAndLevels_AreAsTheyWere()
    {
        Assert.Equal(["agy"], AcpAgentRegistry.Agents.Where(a => a.OwnAcceptEditsGoesTooFar).Select(a => a.Id));
        foreach (var agent in AcpAgentRegistry.Agents)
            foreach (var level in Enum.GetValues<AcpPermissionLevel>())
                foreach (var mode in new[] { "default", "accept-edits", "plan" })
                {
                    if (agent.Id == "agy" && level == AcpPermissionLevel.AcceptEdits) continue;
                    Assert.Equal(AcpPermissionPolicy.ModeFor(level, AgyModes(mode)), AcpPermissionPolicy.ModeFor(level, AgyModes(mode), agent));
                    Assert.Equal(AcpPermissionPolicy.SkipsQuestions(level, AgyModes(mode)), AcpPermissionPolicy.SkipsQuestions(level, AgyModes(mode), agent));
                }
        Assert.Equal(("mode", "accept-edits"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("default"), Agent("copilot")));
    }

    [Fact]
    public void AModeAlreadySelected_IsNotSentAgain() =>
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, AgyModes("accept-edits")));

    [Fact]
    public void Ask_TakesTheAgentBackToDefault_OutOfTheModeALevelChose() =>
        Assert.Equal(("mode", "default"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.Ask, AgyModes("accept-edits")));

    /// <summary>The user's own plan mode is theirs: choosing Ask must not quietly leave it.</summary>
    [Fact]
    public void Ask_NeverUndoesTheUsersOwnMode() =>
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.Ask, AgyModes("plan")));

    /// <summary>agy has no bypass mode: Allow all is BeagleTerm's auto-answer alone, and the mode is left as it is.</summary>
    [Fact]
    public void AllowAll_WithNoBypassMode_ChangesNoMode() =>
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AllowAll, AgyModes("default")));

    private static AcpConfigOption[] Modes(string current, params string[] values) =>
        [new() { Id = "m", Category = "mode", CurrentValue = current, Options = values.Select(v => new AcpConfigOptionChoice { Value = v }).ToList() }];

    /// <summary>
    /// No level ever puts an agent in its own bypass mode: it would stop asking, so Allow all would record nothing and
    /// lowering the level would be the agent's to refuse. An agent that is already in one is asked to leave it.
    /// </summary>
    [Theory]
    [InlineData("bypassPermissions", "default,acceptEdits,plan,bypassPermissions", "default")]      // Claude Code's adapter
    [InlineData("full-access", "read-only,auto,full-access", "read-only")]                          // codex
    [InlineData("auto", "read-only,auto,full-access", "read-only")]
    [InlineData("auto", "default,accept-edits,auto,plan", "default")]                               // agy, where it offers auto
    [InlineData("autopilot", "agent,plan,autopilot", "agent")]                                      // Copilot
    [InlineData("default", "default,acceptEdits,plan,bypassPermissions", null)]
    [InlineData("plan", "default,acceptEdits,plan,bypassPermissions", null)]
    [InlineData("build", "build,plan", null)]                                                       // opencode
    [InlineData("agent", "agent,plan,ask", null)]                                                   // Cursor
    public void NoLevel_SelectsABypassMode_AndEveryLevelLeavesOne(string current, string all, string? leaves)
    {
        foreach (var level in Enum.GetValues<AcpPermissionLevel>())
        {
            var change = AcpPermissionPolicy.ModeFor(level, Modes(current, all.Split(',')));
            if (level == AcpPermissionLevel.AcceptEdits && all.Contains("ccept", StringComparison.Ordinal) && current != "plan")
            {
                Assert.Contains("ccept", change!.Value.Value);
                continue;
            }
            Assert.Equal(leaves, change?.Value);
        }
    }

    [Fact]
    public void AModeThatSkipsQuestions_IsNamed_AndIsTheUsersToChoose()
    {
        var claude = Modes("acceptEdits", "default", "acceptEdits", "plan", "bypassPermissions");
        Assert.Equal("acceptEdits", AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.Ask, claude));
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.AcceptEdits, claude));
        Assert.Equal("yolo", AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.AllowAll, Modes("yolo", "default", "yolo")));
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.Ask, Modes("plan", "default", "plan")));
        foreach (var (value, skips) in new[] { ("bypassPermissions", true), ("acceptEdits", true), ("default", false), ("plan", false) })
            Assert.Equal(skips, AcpPermissionPolicy.IsSkippingMode(claude, "m", value));
        Assert.True(AcpPermissionPolicy.IsSkippingMode(claude, "m", "bypass-permissions"));      // a spelling the agent might take
        Assert.False(AcpPermissionPolicy.IsSkippingMode(claude, "model", "yolo"));
        // What a phone may not choose: a bypass, but accept-edits is its to pick, as that level is.
        Assert.True(AcpPermissionPolicy.IsSkippingMode(claude, "m", "bypassPermissions", bypassOnly: true));
        Assert.False(AcpPermissionPolicy.IsSkippingMode(claude, "m", "acceptEdits", bypassOnly: true));
    }

    /// <summary>What codex-acp 2.3.0 reports. In `agent` it judges its commands itself; in `workspace-write` it edits and runs in the folder.</summary>
    private static AcpConfigOption[] CodexModes(string current, params string[] without) =>
        [new() { Id = "mode", Category = "mode", CurrentValue = current, Options = new[] { ("read-only", "Read-only"), ("workspace-write", "Workspace access"), ("agent", "Auto review"), ("agent-full-access", "Full access") }
            .Where(m => !without.Contains(m.Item1)).Select(m => new AcpConfigOptionChoice { Value = m.Item1, Name = m.Item2 }).ToList() }];

    [Theory]
    [InlineData(AcpPermissionLevel.Ask)]
    [InlineData(AcpPermissionLevel.AcceptEdits)]
    [InlineData(AcpPermissionLevel.Review)]
    public void Codex_IsPutInTheModeWhereItAsks(AcpPermissionLevel level)
    {
        foreach (var mode in new[] { "agent", "workspace-write", "agent-full-access" })
        {
            Assert.Equal(("mode", "read-only"), AcpPermissionPolicy.ModeFor(level, CodexModes(mode), Agent("codex")));
            Assert.NotNull(AcpPermissionPolicy.SkipsQuestions(level, CodexModes(mode), Agent("codex")));
        }
        Assert.Null(AcpPermissionPolicy.ModeFor(level, CodexModes("read-only"), Agent("codex")));
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(level, CodexModes("read-only"), Agent("codex")));
        // Without that mode there is nowhere to go, and the chat says so.
        Assert.Null(AcpPermissionPolicy.ModeFor(level, CodexModes("agent", without: "read-only"), Agent("codex")));
        Assert.Equal("Auto review", AcpPermissionPolicy.SkipsQuestions(level, CodexModes("agent", without: "read-only"), Agent("codex")));
    }

    /// <summary>The same word is where Cursor and Copilot do ask.</summary>
    [Theory]
    [InlineData("cursor")]
    [InlineData("copilot")]
    public void Agent_IsWhereCursorAndCopilotAsk(string agent)
    {
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.Ask, Modes("agent", "agent", "plan"), Agent(agent)));
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.Ask, Modes("agent", "agent", "plan"), Agent(agent)));
    }

    /// <summary>Copilot names its modes by address (1.x, `docs/design/copilot-cli-channel/spec.md`).</summary>
    [Fact]
    public void AModeNamedByItsAddress_IsKnownByTheWordAtItsEnd()
    {
        const string At = "https://agentclientprotocol.com/protocol/session-modes#";
        Assert.Equal(("m", At + "agent"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.Ask, Modes(At + "autopilot", At + "agent", At + "plan", At + "autopilot"), Agent("copilot")));
        Assert.Null(AcpPermissionPolicy.SkipsQuestions(AcpPermissionLevel.Ask, Modes(At + "agent", At + "agent", At + "autopilot"), Agent("copilot")));
    }

    /// <summary>Copilot's own switch, which Autopilot turns on and leaving Autopilot leaves on: a bypass beside the mode.</summary>
    [Fact]
    public void CopilotsOwnAllowAll_IsTurnedOff_AndNamedWhileItIsOn()
    {
        AcpConfigOption[] With(string mode, string allowAll) =>
        [
            .. Modes(mode, "agent", "plan", "autopilot"),
            new() { Id = "allow_all", Name = "Allow all", Category = "permissions", CurrentValue = allowAll, Options = [new() { Value = "off" }, new() { Value = "auto" }, new() { Value = "on", Name = "On" }] },
        ];
        foreach (var level in Enum.GetValues<AcpPermissionLevel>())
        {
            Assert.Equal([("allow_all", "off")], AcpPermissionPolicy.SettingsFor(level, With("agent", "on"), Agent("copilot")));
            Assert.Equal([("m", "agent"), ("allow_all", "off")], AcpPermissionPolicy.SettingsFor(level, With("autopilot", "auto"), Agent("copilot")));
            Assert.Empty(AcpPermissionPolicy.SettingsFor(level, With("agent", "off"), Agent("copilot")));
            Assert.Equal("Allow all: On", AcpPermissionPolicy.SkipsQuestions(level, With("agent", "on"), Agent("copilot")));
            Assert.Null(AcpPermissionPolicy.SkipsQuestions(level, With("agent", "off"), Agent("copilot")));
        }
        foreach (var bypassOnly in new[] { true, false })
        {
            Assert.True(AcpPermissionPolicy.IsSkippingMode(With("agent", "off"), "allow_all", "auto", Agent("copilot"), bypassOnly));
            Assert.False(AcpPermissionPolicy.IsSkippingMode(With("agent", "on"), "allow_all", "off", Agent("copilot"), bypassOnly));
            // Codex's own-judgement mode is as little a phone's or an agent's to choose as a bypass.
            Assert.True(AcpPermissionPolicy.IsSkippingMode(CodexModes("read-only"), "mode", "agent", Agent("codex"), bypassOnly));
            Assert.False(AcpPermissionPolicy.IsSkippingMode(CodexModes("agent"), "mode", "read-only", Agent("codex"), bypassOnly));
        }
    }

    [Fact]
    public void AnAgentWithNoModeSetting_IsAskedForNoMode() =>
        Assert.Null(AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits,
            [new AcpConfigOption { Id = "model", Category = "model", Options = [new() { Value = "a" }] }]));

    [Fact]
    public void AnApprovalRecord_CarriesDisplayFieldsOnly_AndABoundedTitle()
    {
        var request = JsonDocument.Parse(
            "{\"toolCall\":{\"toolCallId\":\"tc-9\",\"title\":\"" + new string('x', 1000)
            + "\",\"kind\":\"execute\",\"rawInput\":{\"command\":\"secret\"}},\"options\":[]}").RootElement;
        var record = AcpAutoApproval.For("r1", request, new AcpPermissionOptionChoice("once", "Allow", "allow_once"), AcpPermissionLevel.AllowAll);
        Assert.Equal("tc-9", record.ToolCallId);
        Assert.Equal("execute", record.ToolKind);
        Assert.True(record.Title!.Length <= AcpAutoApproval.MaxTitleChars + 1);
        var wire = JsonSerializer.Serialize(record.Wire("s1"));
        Assert.DoesNotContain("secret", wire);
        Assert.Contains("\"level\":\"allow-all\"", wire);
    }
}
