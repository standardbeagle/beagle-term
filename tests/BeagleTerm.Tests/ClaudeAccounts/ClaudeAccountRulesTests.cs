using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>The Claude accounts capability's pure decisions (docs/features/claude-accounts.md).</summary>
public sealed class ClaudeAccountRulesTests
{
    private const string A = "a@example.com", B = "b@example.com", C = "c@example.com";
    private static ClaudeWho Who(string? email) => new(email, true);

    [Theory]
    // The folder's sign-in decides, whatever the exit code or a cancel say.
    [InlineData(A, B, true, false, false, ClaudeLoginOutcomes.Verified)]
    [InlineData(A, B, false, true, false, ClaudeLoginOutcomes.Verified)]
    [InlineData(A, "B@Example.com", true, false, false, ClaudeLoginOutcomes.Verified)]
    [InlineData(A, C, true, false, false, ClaudeLoginOutcomes.WrongAccount)]
    [InlineData(A, C, false, true, false, ClaudeLoginOutcomes.WrongAccount)]
    // The profile was signed in as the account that is running out: finished, nothing gained, and said so.
    [InlineData(A, A, true, false, false, ClaudeLoginOutcomes.WrongAccount)]
    [InlineData(A, A, false, true, false, ClaudeLoginOutcomes.Abandoned)]
    [InlineData(A, A, false, false, true, ClaudeLoginOutcomes.TimedOut)]
    [InlineData(A, A, false, false, false, ClaudeLoginOutcomes.Failed)]
    [InlineData(null, null, false, true, false, ClaudeLoginOutcomes.Abandoned)]
    // The folder named B all along, whose sign-in had expired: that alone is no sign-in.
    [InlineData(B, B, false, true, false, ClaudeLoginOutcomes.Abandoned)]
    [InlineData(B, B, true, false, false, ClaudeLoginOutcomes.Verified)]
    public void AskedForB_IsDecidedByWhatTheFolderSays(string? before, string? after, bool finished, bool cancelled, bool late, string outcome)
    {
        var result = ClaudeAccountRules.Decide(B, Who(before), Who(after), finished, cancelled, late);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(after, result.Email);
    }

    [Theory]
    [InlineData(null, C, true, false, ClaudeLoginOutcomes.Verified)]
    [InlineData(A, A, true, false, ClaudeLoginOutcomes.Verified)] // it named the account, whose sign-in had expired
    [InlineData(A, A, false, true, ClaudeLoginOutcomes.Abandoned)]
    [InlineData(null, null, true, false, ClaudeLoginOutcomes.Failed)]
    public void AskedForAnybody_AnyFinishedSignInWillDo(string? before, string? after, bool finished, bool cancelled, string outcome) =>
        Assert.Equal(outcome, ClaudeAccountRules.Decide(null, Who(before), Who(after), finished, cancelled, false).Outcome);

    [Fact]
    public void AFolderThatCannotBeRead_IsNeverReportedAsSwitched() =>
        Assert.Equal(ClaudeLoginOutcomes.Failed, ClaudeAccountRules.Decide(B, Who(A), ClaudeWho.Unread, true, false, false).Outcome);

    internal static string Link(string page = "claude.ai/oauth/authorize", string back = "http%3A%2F%2Flocalhost%3A36019%2Fcallback",
        string client = ClaudeSignInLink.ClaudeCodeClient, string more = "") =>
        $"https://{page}?client_id={client}&response_type=code&redirect_uri={back}&state=s1{more}";

    public static TheoryData<string?, int?> Links => new()
    {
        { Link(), 36019 }, { Link("claude.com/cai/oauth/authorize", "http%3A%2F%2F127.0.0.1%3A4000%2Fcallback", more: "&login_hint=a%40example.com"), 4000 },
        { Link("claude.ai.evil.example/oauth/authorize"), null }, { Link("claude.ai@evil.example/oauth/authorize"), null }, { Link("claude.ai/settings"), null },
        { Link(client: "another-client"), null }, { Link(back: "http%3A%2F%2Fevil.example%3A36019%2Fcallback"), null }, { Link(back: "http%3A%2F%2Flocalhost%2Fcallback"), null },
        { Link(more: "&redirect_uri=http%3A%2F%2Fevil.example%3A1%2Fcallback"), null }, { Link(more: "\" --headless"), null },
        { Link().Replace("https:", "http:"), null }, { "--profile-directory=x", null }, { null, null },
    };

    [Theory]
    [MemberData(nameof(Links))]
    public void OnlyClaudeCodesOwnRequestReturningToThisHost_IsOpened(string? link, int? port) =>
        Assert.Equal(port, ClaudeSignInLink.CallbackPort(link));

    [Theory]
    [InlineData("a.b+c@example.com", true)]
    [InlineData("--help@example.com", false)]
    [InlineData("a b@example.com", false)]
    [InlineData("a@example.com\n", false)]
    [InlineData("example", false)]
    [InlineData(null, false)]
    public void AnEmail_CanNeverReadAsAnOption(string? s, bool ok) => Assert.Equal(ok, ClaudeAccountRules.IsEmail(s));

    [Theory]
    [InlineData("  You've hit your limit · resets 1:39am", true)]
    [InlineData("You've hit your weekly limit", true)]
    [InlineData("∷ Usage limit reached · set to continue automatically at 1:39am", true)]
    [InlineData("● Added a rate limit to the API", false)]
    [InlineData(null, false)]
    public void ALimitMessage_IsClaudeCodesOwn(string? tail, bool stopped) => Assert.Equal(stopped, ClaudeAccountRules.SaysLimit(tail));

    [Fact]
    public void Status_YieldsTheEmailAndNothingElse()
    {
        Assert.Equal(new ClaudeWho(A, true), ClaudeCli.ParseWho("{\"loggedIn\":true,\"email\":\"" + A + "\",\"orgId\":\"x\"}"));
        Assert.Equal(new ClaudeWho(null, true), ClaudeCli.ParseWho("""{"loggedIn":false,"authMethod":"none"}"""));
        Assert.False(ClaudeCli.ParseWho("""{"loggedIn":true}""").Read);
        Assert.False(ClaudeCli.ParseWho("not json").Read);
    }

    [Fact]
    public void Usage_KeepsClaudeAccounts_WithEveryWindow_OrTheWeeklyOneOfAnOlderTool()
    {
        var u = ClaudeAccountRules.ParseUsage($$$"""
            {"at":5,"pick":"claude:2","accounts":[
             {"id":"claude:1","tool":"claude","label":"{{{A}}}","state":"over","roomPct":0,"blocked":true,
              "windows":[{"name":"5h","usedPct":100,"resetsAt":9},{"name":"week","usedPct":60.5,"resetsAt":99}]},
             {"id":"claude:2","tool":"claude","label":"{{{B}}}","state":"under","roomPct":30,"blocked":false,
              "pace":{"window":"week","usedPct":12,"resetsAt":77}},
             {"id":"codex:1","tool":"codex","label":"{{{C}}}","state":"on","roomPct":1,"blocked":false}]}
            """);
        Assert.True(u.Available);
        Assert.Equal("claude:2", u.Pick);
        Assert.Equal([A, B], u.Accounts.Select(a => a.Email));
        Assert.Equal([new ClaudeUsageWindow("5h", 100, 9), new ClaudeUsageWindow("week", 60.5, 99)], u.Accounts[0].Windows);
        Assert.Equal([new ClaudeUsageWindow("week", 12, 77)], u.Accounts[1].Windows);
        Assert.False(ClaudeAccountRules.ParseUsage(null).Available);
        Assert.False(ClaudeAccountRules.ParseUsage("nope").Available);
    }

    [Fact]
    public void Folders_AreTheDefault_ThenOnePerAccount_ThenAnyOtherInUse()
    {
        using var dir = TestTempDir.Create("claude-home");
        var home = dir.Path;
        Directory.CreateDirectory(Path.Combine(home, ClaudeHost.AccountsDirName, "team"));
        Directory.CreateDirectory(Path.Combine(home, ClaudeHost.AccountsDirName, "alice"));
        var other = Path.Combine(home, "elsewhere");
        var folders = ClaudeHost.Folders(home, [Path.Combine(home, ".claude"), other, other]);
        Assert.Equal(["~/.claude", "alice", "team", "elsewhere"], folders.Select(f => f.Name));
        Assert.Equal([true, false, false, false], folders.Select(f => f.IsDefault));
    }

    [Fact]
    public void Sessions_AreTheOutermostClaudes_NamedByTheirTerminal()
    {
        AgentProcessDetector.ProcInfo P(int pid, int parent, string name) => new(pid, parent, name, [name]);
        var running = ClaudeHost.Sessions(
            [P(10, 1, "bash"), P(11, 10, "claude"), P(12, 11, "bash"), P(13, 12, "claude"), P(20, 1, "claude"), P(30, 1, "bash")],
            [new ClaudeTerminal("t1", "api", 10, () => true), new ClaudeTerminal("t3", "shell", 30, () => true)],
            pid => pid == 20 ? "/h/team/" : "/h/.claude");
        Assert.Equal(
            [new ClaudeRunning("/h/.claude", new ClaudeAccountSession("t1", "api", true)), new ClaudeRunning("/h/team", new ClaudeAccountSession(null, null, false))],
            running);
    }

    [Fact]
    public async Task ALogin_HandsItsLinkOver_WithNothingInstalled()
    {
        if (OperatingSystem.IsWindows()) return; // bctl takes it there (tools/bctl open_test.go)
        using var dir = TestTempDir.Create("claude-cli");
        var home = dir.Path;
        var claude = Path.Combine(home, "claude");
        File.WriteAllText(claude, $"#!/bin/sh\n[ \"$CLAUDE_CONFIG_DIR $*\" = \"/h/team auth login --claudeai --email a@example.com\" ] || exit 9\n\"$BROWSER\" '{Link()}'\nexit 7\n");
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var login = new ClaudeCli(name => name == "claude" ? claude : null).StartLogin(new ClaudeFolder("/h/team", "team", false), A);
        Assert.Equal(Link(), await login.LinkAsync(CancellationToken.None).WaitAsync(Helpers.TestTimeouts.Hang));
        Assert.Equal(7, await login.ExitAsync(CancellationToken.None).WaitAsync(Helpers.TestTimeouts.Hang));
    }

    [Fact]
    public void TheDefaultFolder_IsReachedWithTheVariableUnset_AndNoKeyAnswersForIt()
    {
        var own = ClaudeCli.StartInfo("claude", new ClaudeFolder("/h/team", "team", false), "auth", "status");
        Assert.Equal("/h/team", own.Environment["CLAUDE_CONFIG_DIR"]);
        var main = ClaudeCli.StartInfo("claude", new ClaudeFolder("/h/.claude", "~/.claude", true), "auth", "status");
        Assert.False(main.Environment.ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.False(main.Environment.ContainsKey("ANTHROPIC_API_KEY"));
    }

    [Fact]
    public void AFolderWithTwoNames_IsOneFolder()
    {
        if (OperatingSystem.IsWindows()) return; // a symbolic link needs a privilege there
        using var dir = TestTempDir.Create("claude-link");
        var home = RepoPaths.RealPath(dir.Path);
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        Directory.CreateSymbolicLink(Path.Combine(home, "other"), home);
        Assert.Equal(Path.Combine(home, ".claude"), RepoPaths.RealPath(Path.Combine(home, "other", "x", "..", ".claude") + "/"));
        Assert.Equal(Path.Combine(home, "not-there"), RepoPaths.RealPath(Path.Combine(home, "not-there")));
    }
}
