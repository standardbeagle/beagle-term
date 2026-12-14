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

    [Theory]
    [InlineData("edit", true)]
    [InlineData("delete", true)]
    [InlineData("move", true)]
    [InlineData("execute", false)]
    [InlineData("fetch", false)]
    [InlineData("read", false)]
    [InlineData(null, false)]       // an untyped tool call might be anything: it is asked
    public void AcceptEdits_AnswersFileChangesOnly(string? kind, bool answered)
    {
        var choice = AcpPermissionPolicy.AutoAnswer(AcpPermissionLevel.AcceptEdits, Request(kind, KindedOptions));
        Assert.Equal(answered, choice is not null);
        if (answered) Assert.Equal("once", choice!.OptionId);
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

    [Fact]
    public void AllowAll_SelectsABypassModeWhereTheAgentHasOne()
    {
        AcpConfigOption[] claudeLike =
        [
            new()
            {
                Id = "session-mode", Category = "mode", CurrentValue = "default",
                Options = [new() { Value = "default" }, new() { Value = "acceptEdits" }, new() { Value = "bypassPermissions" }],
            },
        ];
        Assert.Equal(("session-mode", "bypassPermissions"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AllowAll, claudeLike));
        Assert.Equal(("session-mode", "acceptEdits"), AcpPermissionPolicy.ModeFor(AcpPermissionLevel.AcceptEdits, claudeLike));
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
