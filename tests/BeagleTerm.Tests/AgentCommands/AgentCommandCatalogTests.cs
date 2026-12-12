using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AgentCommands;
using Xunit;

namespace BeagleTerm.Tests.AgentCommands;

/// <summary>
/// <c>agentcmd.list</c>'s read and parse (<see cref="AgentCommandCatalog"/>): which files are commands, what their
/// names are, and that nothing but a frontmatter description is ever read out of one.
/// </summary>
public sealed class AgentCommandCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-agentcmd-" + Guid.NewGuid().ToString("N")[..8]);
    private string Home => Path.Combine(_root, "home");
    private AgentHomes Homes => AgentHomes.ForHome(Home);

    public AgentCommandCatalogTests() => Directory.CreateDirectory(Home);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Md(string description, string body = "Do the thing with $ARGUMENTS.") =>
        $"---\ndescription: {description}\nallowed-tools: Bash(git:*)\n---\n\n{body}\n";

    private static AgentCommand Find(AgentCommandListResponse r, string name) =>
        r.Available.Single(c => c.Name == name);

    [Theory]
    [InlineData("---\ndescription: Deploy the app\n---\nbody", null, "Deploy the app")]
    [InlineData("---\nname: deploy\ndescription: \"Quoted: with a colon\"\n---\n", "deploy", "Quoted: with a colon")]
    [InlineData("---\ndescription: 'single'\n---\n", null, "single")]
    [InlineData("---\ndescription: >\n  Folded over\n  two lines\nname: x\n---\n", "x", "Folded over two lines")]
    [InlineData("---\ndescription: |\n  A block\n---\n", null, "A block")]
    [InlineData("---\nname: only-name\n---\nThe first line of the body is not a description here.", "only-name", null)]
    [InlineData("No frontmatter at all.\ndescription: not this", null, null)]
    [InlineData("", null, null)]
    public void Frontmatter_NameAndDescriptionOnly(string head, string? name, string? description)
    {
        var (n, d) = AgentCommandCatalog.ParseFrontmatter(head);
        Assert.Equal(name, n);
        Assert.Equal(description, d);
    }

    [Fact]
    public void Frontmatter_ADescriptionIsOneBoundedLine()
    {
        var (_, d) = AgentCommandCatalog.ParseFrontmatter("---\ndescription: a\tb \u0007 " + new string('x', 400) + "\n---\n");
        Assert.NotNull(d);
        Assert.DoesNotContain('\t', d);
        Assert.DoesNotContain('\u0007', d);
        Assert.Equal(AgentCommandCatalog.MaxDescriptionChars, d!.Length);
        Assert.EndsWith("…", d);
    }

    [Fact]
    public void Claude_CommonFirst_ThenTheUsersAndTheProjectsCommandsAndSkills()
    {
        Write("home/.claude/commands/fix-issue.md", Md("Fix a GitHub issue", "SECRET BODY TEXT"));
        Write("home/.claude/commands/frontend/component.md", Md("Make a component"));
        Write("home/.claude/skills/deploy/SKILL.md", "---\nname: ship-it\ndescription: Deploy to production\n---\nbody");
        Write("home/.claude/skills/plain/SKILL.md", "no frontmatter");
        Write("home/work/app/.claude/commands/test.md", Md("Run the project's tests"));
        Write("home/work/app/.claude/skills/lint/SKILL.md", "---\ndescription: Lint it\n---\n");
        Directory.CreateDirectory(Path.Combine(_root, "home/work/app/src"));

        var r = AgentCommandCatalog.List("claude", Path.Combine(_root, "home/work/app/src"), Homes);

        Assert.Equal("claude", r.Agent);
        Assert.Equal(new[] { "clear", "compact", "resume", "model" }, r.Common.Take(4).Select(c => c.Name));
        Assert.All(r.Common, c => Assert.Equal(AgentCommandSources.BuiltIn, c.Source));
        Assert.Equal(new[] { "fix-issue", "frontend:component", "lint", "plain", "ship-it", "test" }, r.Available.Select(c => c.Name));
        Assert.Equal("Fix a GitHub issue", Find(r, "fix-issue").Description);
        Assert.Equal(AgentCommandSources.User, Find(r, "fix-issue").Source);
        Assert.Equal(AgentCommandSources.Project, Find(r, "test").Source);
        Assert.Equal("Deploy to production", Find(r, "ship-it").Description);
        Assert.Null(Find(r, "plain").Description);
        // Nothing but the frontmatter description is read out.
        Assert.DoesNotContain(r.Available, c => c.Description?.Contains("SECRET") == true);
        Assert.False(r.Truncated);
    }

    [Fact]
    public void Claude_AProjectCommandShadowsTheUsersOfTheSameName_AndABuiltInIsListedOnce()
    {
        Write("home/.claude/commands/review-pr.md", Md("Mine"));
        Write("home/.claude/commands/compact.md", Md("Shadowing a built-in"));
        Write("home/work/app/.claude/commands/review-pr.md", Md("The project's"));

        var r = AgentCommandCatalog.List("claude", Path.Combine(Home, "work/app"), Homes);

        var review = Find(r, "review-pr");
        Assert.Equal("The project's", review.Description);
        Assert.Equal(AgentCommandSources.Project, review.Source);
        Assert.Single(r.Common, c => c.Name == "compact");
        Assert.DoesNotContain(r.Available, c => c.Name == "compact");
    }

    [Fact]
    public void Claude_InstalledPlugins_NamespacedCommandsAndNestedSkills_UnlessSwitchedOff()
    {
        var on = Path.Combine(_root, "plugins/tools/1.0");
        var off = Path.Combine(_root, "plugins/other/2.0");
        Write("plugins/tools/1.0/commands/sync.md", Md("Sync things"));
        Write("plugins/tools/1.0/skills/browse/SKILL.md", "---\ndescription: Browse\n---\n");
        Write("plugins/tools/1.0/skills/group/inner/SKILL.md", "---\nname: deep\ndescription: Grouped one level down\n---\n");
        Write("plugins/tools/1.0/skills/group/a/b/SKILL.md", "---\ndescription: Too deep\n---\n");
        Write("plugins/other/2.0/commands/hidden.md", Md("Disabled"));
        Write("home/.claude/plugins/installed_plugins.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 2,
            plugins = new Dictionary<string, object[]>
            {
                ["tools@market"] = [new { scope = "user", installPath = on }],
                ["other@market"] = [new { scope = "user", installPath = off }],
            },
        }));
        Write("home/.claude/settings.json", """{ "enabledPlugins": { "tools@market": true, "other@market": false } }""");

        var r = AgentCommandCatalog.List("claude", null, Homes);

        Assert.Equal(new[] { "tools:browse", "tools:deep", "tools:sync" }, r.Available.Select(c => c.Name));
        Assert.All(r.Available, c => Assert.Equal(AgentCommandSources.Plugin, c.Source));
        Assert.Equal("Grouped one level down", Find(r, "tools:deep").Description);
    }

    [Fact]
    public void MissingDirectories_AndAMalformedPluginsFile_AreNoCommands_NotAnError()
    {
        Write("home/.claude/plugins/installed_plugins.json", "{ not json");
        Write("home/.claude/settings.json", "[]");
        var r = AgentCommandCatalog.List("claude", Path.Combine(_root, "does/not/exist"), Homes);
        Assert.NotEmpty(r.Common);
        Assert.Empty(r.Available);
        Assert.False(r.Truncated);
    }

    [Fact]
    public void NoAgent_IsNoCommands_AndAnUnknownAgentHasNoCommonTable()
    {
        Write("home/.claude/commands/x.md", Md("x"));
        var none = AgentCommandCatalog.List(null, Home, Homes);
        Assert.Null(none.Agent);
        Assert.Empty(none.Common);
        Assert.Empty(none.Available);
        var aider = AgentCommandCatalog.List("aider", Home, Homes);
        Assert.Equal("aider", aider.Agent);
        Assert.Empty(aider.Common);
        Assert.Empty(aider.Available);
    }

    [Fact]
    public void EachAgentKind_HasItsOwnCommonTable()
    {
        Assert.Equal("new", AgentCommandCatalog.List("codex", null, Homes).Common[0].Name);
        Assert.Contains(AgentCommandCatalog.List("agy", null, Homes).Common, c => c.Name == "resume");
        Assert.Contains(AgentCommandCatalog.List("gemini", null, Homes).Common, c => c.Name == "compress");
    }

    [Fact]
    public void Codex_SavedPrompts_AreItsPromptsCommands()
    {
        Write("home/.codex/prompts/explain.md", Md("Explain the code"));
        Write("home/.codex/prompts/nested/skip.md", Md("not read: prompts are flat"));
        var r = AgentCommandCatalog.List("codex", null, Homes);
        Assert.Equal(new[] { "prompts:explain" }, r.Available.Select(c => c.Name));
        Assert.Equal(AgentCommandSources.User, r.Available[0].Source);
    }

    [Fact]
    public void UnsafeNames_AndHiddenFiles_AreSkipped()
    {
        Write("home/.claude/commands/ok.md", Md("ok"));
        Write("home/.claude/commands/has space.md", Md("no"));
        Write("home/.claude/commands/.hidden.md", Md("no"));
        Write("home/.claude/commands/notes.txt", "not markdown");
        var r = AgentCommandCatalog.List("claude", null, Homes);
        Assert.Equal(new[] { "ok" }, r.Available.Select(c => c.Name));
    }

    [Fact]
    public void ALinkedDirectory_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return; // symlinks need a privilege there
        Write("elsewhere/leak.md", Md("outside the tree"));
        Directory.CreateDirectory(Path.Combine(Home, ".claude/commands"));
        Directory.CreateSymbolicLink(Path.Combine(Home, ".claude/commands/linked"), Path.Combine(_root, "elsewhere"));
        File.CreateSymbolicLink(Path.Combine(Home, ".claude/commands/alias.md"), Path.Combine(_root, "elsewhere/leak.md"));
        var r = AgentCommandCatalog.List("claude", null, Homes);
        Assert.Empty(r.Available);
    }

    [Fact]
    public void AListingIsBounded_AndSaysSo()
    {
        for (var i = 0; i < AgentCommandCatalog.MaxFiles + 5; i++)
            Write($"home/.claude/commands/c{i:D4}.md", "---\ndescription: d\n---\n");
        var r = AgentCommandCatalog.List("claude", null, Homes);
        Assert.True(r.Truncated);
        Assert.Equal(AgentCommandCatalog.MaxFiles, r.Available.Count);
    }
}
