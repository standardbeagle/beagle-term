using System.Text.Json.Nodes;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// The rules BeagleTerm starts opencode with. What opencode makes of them is played here as opencode 1.19.6 does it:
/// general rules, then the agent's, ours merged in last, and the last rule that matches decides.
/// </summary>
public sealed class OpencodeRulesTests
{
    /// <summary>What opencode decides for <paramref name="input"/> of <paramref name="tool"/>, started with our rules over <paramref name="config"/>.</summary>
    private static string Decides(string config, string tool, string input, string agent = "build", params string[] mcp)
    {
        var user = JsonNode.Parse(config)!.AsObject();
        var ours = JsonNode.Parse(OpencodeRules.Compose(config, null, mcp)!)!.AsObject();
        var verdict = "allow";   // opencode's own default
        foreach (var rules in new[] { user["permission"], user["agent"]?[agent]?["permission"], ours["agent"]?[agent]?["permission"] })
        {
            foreach (var (name, value) in rules is JsonObject o ? o : [])
            {
                if (!Like(tool, name)) continue;
                if (value is JsonObject patterns) foreach (var (pattern, action) in patterns) { if (Like(input, pattern)) verdict = (string)action!; }
                else verdict = (string)value!;
            }
        }
        return verdict;
    }

    private static bool Like(string text, string pattern) =>
        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, text, ignoreCase: false);

    [Theory]
    [InlineData("bash", "npm test")]
    [InlineData("edit", "src/a.ts")]
    [InlineData("webfetch", "https://example.org")]
    [InlineData("websearch", "words")]
    [InlineData("task", "general")]
    [InlineData("notes_write", "*")]
    [InlineData("beagleterm_run_command", "*")]
    public void WithNoRulesOfTheUsers_WhatActs_IsAsked(string tool, string input) =>
        Assert.Equal("ask", Decides("""{"mcp":{"notes":{"type":"local"}}}""", tool, input, mcp: "beagleterm"));

    [Theory]
    [InlineData("read", "a.ts")]
    [InlineData("grep", "words")]
    public void Reading_IsLeftAlone(string tool, string input) => Assert.Equal("allow", Decides("{}", tool, input));

    /// <summary>What the user wrote in opencode's configuration holds: every deny, and what they chose to allow.</summary>
    [Theory]
    [InlineData("""{"permission":{"bash":{"echo two":"deny"}}}""", "bash", "echo two", "deny")]
    [InlineData("""{"permission":{"bash":{"echo two":"deny"}}}""", "bash", "echo one", "ask")]
    [InlineData("""{"permission":{"bash":{"*":"allow","rm *":"deny"}}}""", "bash", "rm -r x", "deny")]
    [InlineData("""{"permission":{"bash":{"rm *":"deny","*":"allow"}}}""", "bash", "rm -r x", "allow")]
    [InlineData("""{"permission":{"bash":{"git *":"allow"}},"agent":{"build":{"permission":{"bash":{"git push *":"deny"}}}}}""", "bash", "git push origin", "deny")]
    [InlineData("""{"permission":{"bash":{"git *":"allow"}},"agent":{"build":{"permission":{"bash":{"git push *":"deny"}}}}}""", "bash", "git status", "allow")]
    [InlineData("""{"permission":{"edit":"deny"}}""", "edit", "a.ts", "deny")]
    [InlineData("""{"permission":{"*":"deny"}}""", "bash", "ls", "deny")]
    [InlineData("""{"permission":{"*":"allow"}}""", "bash", "ls", "allow")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"notes_delete":"deny"}}""", "notes_delete", "*", "deny")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"notes_*":"deny"}}""", "notes_delete", "*", "deny")]
    public void TheUsersOwnRules_Hold(string config, string tool, string input, string verdict) =>
        Assert.Equal(verdict, Decides(config, tool, input));

    [Fact]
    public void EveryAgentTheUserTalksTo_Asks_AndPlanModeLosesNoRefusal()
    {
        const string Config = """{"agent":{"writer":{"mode":"primary"},"looker":{"mode":"subagent"},"general":{"permission":{}}}}""";
        var agents = JsonNode.Parse(OpencodeRules.Compose(Config, null)!)!["agent"]!.AsObject();
        Assert.Equal(["build", "plan", "writer"], agents.Select(a => a.Key).Order());
        var plan = agents["plan"]!["permission"]!.AsObject();
        Assert.False(plan.ContainsKey("edit*"));
        Assert.Equal("""{"*":"ask","general":"deny"}""", plan["task*"]!.ToJsonString());
    }

    [Fact]
    public void WhatTheVariableHeldAlready_IsKept()
    {
        var content = JsonNode.Parse(OpencodeRules.Compose("{}", """{"model":"a/b","agent":{"build":{"steps":3}},/* mine */}""")!)!;
        Assert.Equal("a/b", (string)content["model"]!);
        Assert.Equal(3, (int)content["agent"]!["build"]!["steps"]!);
        Assert.Equal("ask", (string)content["agent"]!["build"]!["permission"]!["bash*"]!["*"]!);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("not json", null)]
    [InlineData("[]", null)]
    [InlineData("{}", "{broken")]
    public void WhatCannotBeRead_GivesNoRules(string resolved, string? own) => Assert.Null(OpencodeRules.Compose(resolved, own));
}
