using System.Text;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Work;
using Xunit;

namespace BeagleTerm.Tests.Work;

/// <summary>
/// What a dock item is and how it is first drawn. One rule in the session server (<see cref="WorkKindRule"/>): a window
/// draws the answer and has no list of program names of its own.
/// </summary>
public sealed class WorkKindRuleTests
{
    private static WorkKind Describe(string line, IReadOnlyList<DockLine>? configured = null, bool fullScreen = false, bool job = false) =>
        WorkKindRule.Describe(new WorkFacts(line, FullScreen: fullScreen, IsJob: job), configured);

    private static IReadOnlyList<DockLine> Lines(string kdl)
    {
        var parsed = ProjectConfigParser.Parse([new ProjectConfigFile("t.kdl", kdl, Encoding.UTF8.GetByteCount(kdl))]);
        Assert.Empty(parsed.Errors);
        return parsed.Dock;
    }

    [Theory]
    // Worth a glance while it runs.
    [InlineData("htop", "monitor", "mini")]
    [InlineData("/usr/bin/btop --utf-force", "monitor", "mini")]
    [InlineData("tail -f /var/log/app.log", "monitor", "mini")]
    [InlineData("kubectl logs -f api", "monitor", "mini")]
    [InlineData("docker stats", "monitor", "mini")]
    [InlineData("pnpm eslint src --watch", "lint", "mini")]
    // The Checks table files a compile as a build; the two never disagree about one command.
    [InlineData("npx tsc --noEmit --watch", "build", "mini")]
    [InlineData("dotnet test BeagleTerm.sln", "test", "mini")]
    [InlineData("pytest -x", "test", "mini")]
    [InlineData("cargo build --release", "build", "mini")]
    [InlineData("./scripts/import-orders.sh --all", "script", "mini")]
    [InlineData("python3 tools/import.py", "script", "mini")]
    [InlineData("pwsh -NoProfile -File scripts/seed.ps1", "script", "mini")]
    // Quiet until it breaks.
    [InlineData("pnpm dev", "server", "icon")]
    [InlineData("npm run dev:web", "server", "icon")]
    [InlineData("vite --host", "server", "icon")]
    [InlineData("python3 -m http.server 8000", "server", "icon")]
    [InlineData("docker compose up", "server", "icon")]
    [InlineData("uvicorn app:app --reload", "server", "icon")]
    [InlineData("dotnet run --project src/Api", "server", "icon")]
    [InlineData("tman run --name backend --replace", "server", "icon")]
    [InlineData("curl -sO https://example.test/file", "command", "icon")]
    public void A_command_is_known_for_what_it_is(string line, string kind, string view)
    {
        var w = Describe(line);
        Assert.Equal((kind, view), (w.Kind, w.View));
    }

    [Theory]
    [InlineData("bash -lc 'pnpm dev'", "server")]
    [InlineData("cd web && pnpm dev", "server")]
    [InlineData("CI=1 env FOO=2 dotnet test", "test")]
    [InlineData("pwsh -NoProfile -Command dotnet test", "test")]
    [InlineData("npx --yes vite", "server")]
    [InlineData("sudo htop", "monitor")]
    // A launcher nobody listed, by the command after its dashes; other uses of the dashes stay what they are.
    [InlineData("run-elsewhere --kind test --name t -- 'dotnet test'", "test")]
    [InlineData("run-elsewhere -- pnpm dev", "server")]
    [InlineData("pnpm dev -- --port 3000", "server")]
    [InlineData("git log -- notes.sh", "command")]
    public void Wrappers_are_looked_through(string line, string kind) => Assert.Equal(kind, Describe(line).Kind);

    [Fact]
    public void A_full_screen_program_nobody_listed_is_a_monitor()
    {
        Assert.Equal("command", Describe("sparkle").Kind);
        var w = Describe("sparkle", fullScreen: true);
        Assert.Equal(("monitor", "mini"), (w.Kind, w.View));
    }

    [Fact]
    public void An_editor_is_a_terminal_not_a_monitor() => Assert.Equal("terminal", Describe("vim notes.txt", fullScreen: true).Kind);

    [Fact]
    public void An_agent_outranks_what_its_command_line_says()
    {
        var w = WorkKindRule.Describe(new WorkFacts("node", ["/opt/agent/cli.js"], Agent: "claude", FullScreen: true, HasTerminal: true));
        Assert.Equal(("agent", "mini"), (w.Kind, w.View));
    }

    [Fact]
    public void A_job_is_a_job_unless_its_command_says_more()
    {
        Assert.Equal(("job", "icon"), (Describe("Backup-Database -Name orders", job: true).Kind, Describe("Backup-Database", job: true).View));
        Assert.Equal("test", Describe("dotnet test", job: true).Kind);
        Assert.Equal("job", WorkKindRule.Describe(new WorkFacts(null, IsJob: true)).Kind);
    }

    [Fact]
    public void A_shell_alone_is_a_terminal() => Assert.Equal("terminal", WorkKindRule.Describe(new WorkFacts("bash", HasTerminal: true)).Kind);

    [Theory]
    [InlineData("pnpm run dev --port 3000", "pnpm dev")]
    [InlineData("dotnet test --filter X", "dotnet test")]
    [InlineData("python3 /home/someone/tools/import.py --key abc", "python3 import.py")]
    [InlineData("/opt/tools/import.sh --all", "import.sh")]
    [InlineData("htop", "htop")]
    // What follows a flag may be its value, and a path or a number says nothing worth keeping.
    [InlineData("curl -H Authorization https://example.test", "curl")]
    [InlineData("deploy abc123def", "deploy")]
    public void The_key_a_choice_is_kept_under_holds_no_path_flag_or_value(string line, string key) => Assert.Equal(key, Describe(line).Key);

    [Fact]
    public void A_configured_line_decides_the_kind_and_the_view()
    {
        var lines = Lines("""
            dock "kw" "serve" kind="server"
            dock "kw" "watch" kind="test"
            dock "htop" view="icon"
            dock "pnpm" "dev" view="mini"
            """);
        Assert.Equal(("server", "icon"), (Describe("kw serve", lines).Kind, Describe("kw serve", lines).View));
        Assert.Equal(("test", "mini"), (Describe("kw watch", lines).Kind, Describe("kw watch", lines).View));
        Assert.Equal(("monitor", "icon"), (Describe("htop", lines).Kind, Describe("htop", lines).View));
        Assert.Equal(("server", "mini"), (Describe("pnpm dev", lines).Kind, Describe("pnpm dev", lines).View));
        Assert.Equal("command", Describe("kw other", lines).Kind);
    }

    [Theory]
    [InlineData("dock \"k9s\"", "needs kind=, view= or both")]
    [InlineData("dock view=\"mini\"", "1 to 8 words")]
    [InlineData("dock \"*\" view=\"mini\"", "cannot be *")]
    [InlineData("dock \"k9s\" view=\"large\"", "mini or icon")]
    [InlineData("dock \"k9s\" kind=\"thing\"", "kind= takes one of")]
    [InlineData("dock \"k9s\" views=\"mini\"", "unknown property")]
    public void A_wrong_dock_line_is_an_error_and_the_file_adds_nothing(string kdl, string message)
    {
        var text = "dock \"htop\" view=\"icon\"\n" + kdl;
        var parsed = ProjectConfigParser.Parse([new ProjectConfigFile("t.kdl", text, Encoding.UTF8.GetByteCount(text))]);
        Assert.Contains(message, Assert.Single(parsed.Errors).Message);
        Assert.Empty(parsed.Dock);
    }
}
