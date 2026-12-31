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
    // One tool of an MCP server, whatever its rule says; a wildcard that is not at the end; servers whose names overlap.
    [InlineData("""{"mcp":{"notes":{}},"permission":{"*":"allow","notes_delete":"ask"}}""", "notes_delete", "*", "ask")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"notes_*":"deny","notes_read":"allow"}}""", "notes_read", "*", "allow")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"notes_*":"deny","notes_read":"allow"}}""", "notes_write", "*", "deny")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"*_delete":"deny"}}""", "notes_delete", "*", "deny")]
    [InlineData("""{"mcp":{"notes":{}},"permission":{"note?_delete":"deny"}}""", "notes_delete", "*", "deny")]
    [InlineData("""{"mcp":{"git_hub":{},"git":{}},"permission":{"git_hub_delete":"deny"}}""", "git_hub_delete", "*", "deny")]
    [InlineData("""{"mcp":{"notes":{}},"agent":{"build":{"permission":{"notes_tag1":"allow"}}}}""", "notes_tag1", "*", "allow")]
    [InlineData("""{"mcp":{"notes":{}},"agent":{"build":{"permission":{"notes_tag1":"allow"}}}}""", "notes_tag2", "*", "ask")]
    // Another tool whose name begins as one of ours does.
    [InlineData("""{"permission":{"edit_file":"deny"}}""", "edit_file", "*", "deny")]
    [InlineData("""{"agent":{"build":{"permission":{"task_delete":"deny"}}}}""", "task_delete", "*", "deny")]
    // The same tool in the general rules and in the agent's, with a rule for every tool between them.
    [InlineData("""{"permission":{"bash":{"ls":"allow"}},"agent":{"build":{"permission":{"*":"deny","bash":{"pwd":"allow"}}}}}""", "bash", "ls", "deny")]
    [InlineData("""{"permission":{"bash":{"ls":"allow"}},"agent":{"build":{"permission":{"*":"deny","bash":{"pwd":"allow"}}}}}""", "bash", "pwd", "allow")]
    [InlineData("""{"permission":"deny"}""", "bash", "ls", "deny")]
    public void TheUsersOwnRules_Hold(string config, string tool, string input, string verdict) =>
        Assert.Equal(verdict, Decides(config, tool, input));

    [Fact]
    public void EveryAgentTheUserTalksTo_Asks_AndPlanModeLosesNoRefusal()
    {
        const string Config = """{"agent":{"writer":{"mode":"primary"},"looker":{"mode":"subagent"},"general":{"permission":{}}}}""";
        var agents = JsonNode.Parse(OpencodeRules.Compose(Config, null)!)!["agent"]!.AsObject();
        Assert.Equal(["build", "plan", "writer"], agents.Select(a => a.Key).Order());
        var plan = agents["plan"]!["permission"]!.AsObject();
        Assert.DoesNotContain(plan, rule => Like("edit", rule.Key));
        Assert.Equal("deny", Decides(Config, "task", "general", "plan"));
    }

    /// <summary>
    /// An agent of the user's without a mode is a helper too, and opencode shows a helper's requests to nobody. The user can
    /// talk to it, and it asks; no agent starts it.
    /// </summary>
    [Theory]
    [InlineData("""{"agent":{"reviewer":{}}}""", "deny")]
    [InlineData("""{"agent":{"reviewer":{"mode":"all"}},"permission":{"task":"allow"}}""", "deny")]
    [InlineData("""{"agent":{"reviewer":{"mode":"subagent"}}}""", "ask")]
    public void AnAgentThatAsks_IsNoHelper(string config, string started)
    {
        Assert.Equal(started, Decides(config, "task", "reviewer"));
        if (started == "deny") Assert.Equal("ask", Decides(config, "bash", "ls", "reviewer"));
    }

    /// <summary>The system refuses a longer variable, and with it the whole launch.</summary>
    [Fact]
    public void RulesTooLongForAVariable_AreNotGiven()
    {
        var rules = new JsonObject(Enumerable.Range(0, 9000).Select(i => KeyValuePair.Create($"command number {i} *", (JsonNode?)"deny")));
        Assert.Null(OpencodeRules.Compose(new JsonObject { ["permission"] = new JsonObject { ["bash"] = rules } }.ToJsonString(), null));
    }

    [Fact]
    public void WhatTheVariableHeldAlready_IsKept()
    {
        var content = JsonNode.Parse(OpencodeRules.Compose("{}", """{"model":"a/b","agent":{"build":{"steps":3}},/* mine */}""")!)!;
        Assert.Equal("a/b", (string)content["model"]!);
        Assert.Equal(3, (int)content["agent"]!["build"]!["steps"]!);
        Assert.Contains(content["agent"]!["build"]!["permission"]!.AsObject(), rule => Like("bash", rule.Key));

        // A word for every tool stays one, for the tools that BeagleTerm has no rule for as well.
        const string Every = """{"agent":{"build":{"permission":"deny"}}}""";
        var every = JsonNode.Parse(OpencodeRules.Compose(Every, Every)!)!["agent"]!["build"]!["permission"]!.AsObject();
        Assert.Equal(["deny", "deny"], every.Where(rule => Like("read", rule.Key)).Select(rule => (string)rule.Value!));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("not json", null)]
    [InlineData("[]", null)]
    [InlineData("{}", "{broken")]
    public void WhatCannotBeRead_GivesNoRules(string resolved, string? own) => Assert.Null(OpencodeRules.Compose(resolved, own));
}
