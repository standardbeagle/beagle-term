using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

public sealed class AgyAutoRulesTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("agy-rules");

    public void Dispose() => _dir.Dispose();

    private static JsonElement Read(string settings) => JsonDocument.Parse(settings).RootElement;
    private static string[] Rules(string settings, string list) => [.. Read(settings).GetProperty("permissions").GetProperty(list).EnumerateArray().Select(r => r.GetString()!)];

    private string UserFile(string text)
    {
        var file = Path.Combine(_dir.Path, "settings.json");
        File.WriteAllText(file, text);
        return file;
    }

    /// <summary>As agy 1.6.5 was measured to match: one anchored pattern for each word, from the first; words after the last don't matter.</summary>
    private static bool IsAsked(params string[] words) => AgyAutoRules.RiskyCommands.Any(rule =>
    {
        var patterns = rule.Split(' ');
        return patterns.Length <= words.Length && patterns.Zip(words).All(p => Regex.IsMatch(p.Second, $"^(?:{p.First})$"));
    });

    [Theory]
    [InlineData("sudo ls")]
    [InlineData("/usr/bin/sudo ls")]
    [InlineData("git push --force")]
    [InlineData("git push origin main --force-with-lease=main")]
    [InlineData("git push -uf origin main")]
    [InlineData("git push origin +HEAD:main")]
    [InlineData("git push origin :gone")]
    [InlineData("git push origin --delete gone")]
    [InlineData("git -C /w/own push -f origin main")]
    [InlineData("git config --global core.hooksPath x")]
    [InlineData("npm publish")]
    [InlineData("pnpm --filter x publish")]
    [InlineData("dotnet nuget push a.nupkg")]
    [InlineData("gh release create v1")]
    [InlineData("kubectl apply -f x")]
    [InlineData("rm -rf /home/dev")]
    [InlineData("rm -r -f ~/x")]
    [InlineData("rm -rf a ../b")]
    [InlineData("rm /x -rf")]
    [InlineData("rm --recursive $HOME")]
    [InlineData("find / -name x -delete")]
    [InlineData("cat .env")]
    [InlineData("cp -r /home/dev/.ssh/id_ed25519 x")]
    [InlineData("bctl secret run KEY -- x")]
    public void What_is_risky_is_asked_about(string command) => Assert.True(IsAsked(command.Split(' ')));

    [Theory]
    [InlineData("./go.sh -f")]
    [InlineData("bash scripts/build.sh")]
    [InlineData("python3 x.py")]
    [InlineData("git push -u origin HEAD:refs/heads/bl/1")]
    [InlineData("git push origin fix/dead-code")]
    [InlineData("git commit --amend --no-edit")]
    [InlineData("git config user.name x")]
    [InlineData("npm run build")]
    [InlineData("npm ci")]
    [InlineData("gh pr create --fill")]
    [InlineData("rm -rf node_modules dist/a..b")]
    [InlineData("rm -f /tmp/x")]
    [InlineData("find . -name x")]
    [InlineData("cat .env.example src/environment.ts")]
    [InlineData("bctl secret list")]
    public void Ordinary_work_is_not(string command) => Assert.False(IsAsked(command.Split(' ')));

    [Theory]
    [InlineData("sudo make install", true)]
    [InlineData("cd x && git push -f origin main", true)]
    [InlineData("git push origin +main", true)]
    [InlineData("git push origin main && rm -f x", false)]
    [InlineData("echo hi; ls", false)]
    public void What_a_shell_is_handed_is_one_word(string script, bool asked) => Assert.Equal(asked, IsAsked("bash", "-c", script));

    [Fact]
    public void Commands_and_the_worktree_are_allowed_and_no_word_of_a_rule_has_a_space()
    {
        var settings = AgyAutoRules.Settings("/w/own", true, null, windows: false);
        Assert.Equal("/w/own", Assert.Single(Read(settings).GetProperty("trustedWorkspaces").EnumerateArray()).GetString());
        Assert.Equal(["command(*)", "read_file(/w/own)", "write_file(/w/own)"], Rules(settings, "allow"));
        var ask = Rules(settings, "ask");
        Assert.Contains("write_file(/w/own/.git)", ask);
        Assert.Contains("write_file(/w/own/.claude/settings.json)", ask);
        Assert.Contains("command(regex:(.*/)?(sudo|su|doas|pkexec|run0))", ask);
        Assert.All(AgyAutoRules.RiskyCommands, r => Assert.All(r.Split(' '), word => Assert.NotNull(new Regex(word))));
        Assert.True(settings.Length < 16_000, "it goes on a command line");
    }

    [Fact]
    public void The_users_own_rules_stay_in_force()
    {
        var file = UserFile("""{"colorScheme":"x","permissions":{"allow":["command(git)","mcp(a/*)"],"ask":["command(make)"],"deny":["command(rg)","read_file(/x)"]}}""");
        var settings = AgyAutoRules.Settings("/w/own", true, file, windows: false);
        Assert.Contains("mcp(a/*)", Rules(settings, "allow"));
        Assert.DoesNotContain("command(git)", Rules(settings, "allow"));
        Assert.Contains("command(make)", Rules(settings, "ask"));
        Assert.Equal(["command(rg)", "read_file(/x)"], Rules(settings, "deny"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{"permissions":{"deny":"command(rg)"}}""")]
    [InlineData("""{"permissions":{"deny":[1]}}""")]
    public void Without_the_users_rules_to_keep_agy_asks(string text) =>
        Assert.Equal("""{"trustedWorkspaces":["/w/own"]}""", AgyAutoRules.Settings("/w/own", true, UserFile(text), windows: false));

    [Fact]
    public void It_asks_when_told_to_and_in_a_folder_no_rule_can_name()
    {
        Assert.Equal("""{"trustedWorkspaces":["/w/own"]}""", AgyAutoRules.Settings("/w/own", false, null, windows: false));
        Assert.False(Read(AgyAutoRules.Settings("/w/own (2)", true, null, windows: false)).TryGetProperty("permissions", out _));
    }

    [Fact]
    public void On_windows_it_is_agys_own_auto_mode()
    {
        var settings = Read(AgyAutoRules.Settings(@"C:\w\own", true, null, windows: true));
        Assert.Equal("auto", settings.GetProperty("agentMode").GetString());
        Assert.False(settings.TryGetProperty("permissions", out _));
    }
}
