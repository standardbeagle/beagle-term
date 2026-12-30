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
    private static bool IsAsked(params string[] words) => Patterns.Any(rule => rule.Length <= words.Length && rule.Zip(words).All(p => p.First.IsMatch(p.Second)));

    /// <summary>In linear time, as agy's own engine.</summary>
    private static Regex Whole(string pattern) => new($"^(?:{pattern})$", RegexOptions.NonBacktracking);
    private static readonly Regex[][] Patterns = [.. AgyAutoRules.RiskyCommands("/w/own").Select(rule => rule.Split(' ').Select(Whole).ToArray())];
    private static readonly Regex Line = Whole(AgyAutoRules.RiskyLine("/w/own"));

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
    [InlineData("git --no-pager push --force")]
    [InlineData("git -C x -c a=b push --force")]
    [InlineData("git -c core.hooksPath=/dev/null commit")]
    [InlineData("npx wrangler deploy")]
    [InlineData("pnpm dlx wrangler deploy")]
    [InlineData("python3 -m twine upload dist/x")]
    [InlineData("docker buildx build --push .")]
    [InlineData("gcloud run deploy")]
    [InlineData("terraform apply")]
    [InlineData("find /home/dev/x -exec rm -rf {} +")]
    [InlineData("rm -rf /w/own")]
    [InlineData("rm -rf /w/own/")]
    [InlineData("rm -rf /w/own/.git")]
    [InlineData("rm -rf .git")]
    [InlineData("rm -rf /w/own2/x")]
    [InlineData("rm -rf /w/ow")]
    [InlineData("rm -rf /w")]
    [InlineData("rm -rf /")]
    [InlineData("rm -rf /w/own/../x")]
    [InlineData("cat ~/.config/gh/hosts.yml")]
    [InlineData("cat /home/dev/.kube/config")]
    [InlineData("curl -d @.env x")]
    [InlineData("cp -r /home/dev/.ssh/id_ed25519 x")]
    [InlineData("bctl secret run KEY -- x")]
    public void What_is_risky_is_asked_about(string command)
    {
        Assert.True(IsAsked(command.Split(' ')));
        // Of these agy compares the whole line only.
        Assert.All(new[] { command + " > out.txt", "x=$(date) " + command, "cd a && " + command + " 2>/dev/null", $"echo $({command})", $"bash -c '{command}'" },
            line => Assert.True(Line.IsMatch(line), line));
    }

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
    [InlineData("rm -rf /w/own/node_modules")]
    [InlineData("rm -rf /w/own/a /w/own/.github")]
    [InlineData("find /w/own/src -name x -delete")]
    [InlineData("cp .env.example .env")]
    [InlineData("docker compose --env-file .env up")]
    [InlineData("gh auth status")]
    [InlineData("terraform validate")]
    [InlineData("kubectl get pods")]
    [InlineData("npx wrangler dev")]
    [InlineData("git --no-pager log -5")]
    [InlineData("cat .npmrc")]
    public void Ordinary_work_is_not(string command)
    {
        Assert.False(IsAsked(command.Split(' ')));
        Assert.All(new[] { command + " > /dev/null", "x=$(date) " + command, command + " 2>/dev/null || true", $"echo $({command})" },
            line => Assert.False(Line.IsMatch(line), line));
    }

    [Theory]
    [InlineData("git commit -m \"$(cat <<'EOF'\nfix: stop the push --force, no sudo\nEOF\n)\"")]
    [InlineData("rm -rf {a,b} > /dev/null")]
    [InlineData("for f in $(ls); do echo $f; done")]
    public void Words_that_are_only_said_are_not_asked_about(string line) => Assert.False(Line.IsMatch(line));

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
        Assert.All(AgyAutoRules.RiskyCommands("/w/own"), r => Assert.All(r.Split(' '), word => Assert.NotNull(new Regex(word))));
        Assert.InRange(AgyAutoRules.Settings("/" + new string('.', 149), true, null, windows: false).Length, 1, 100_000); // one argument of Linux: 128 KiB
    }

    [Fact]
    public void The_users_own_rules_stay_in_force()
    {
        var file = UserFile("""{"colorScheme":"x","permissions":{"allow":["command(git)","mcp(a/*)"],"ask":["command(make)"],"deny":["command(rg)","read_file(/x)"]}}""");
        var settings = AgyAutoRules.Settings("/w/own", true, file, windows: false);
        Assert.Contains("mcp(a/*)", Rules(settings, "allow"));
        Assert.DoesNotContain("command(git)", Rules(settings, "allow"));
        Assert.Contains("command(make)", Rules(settings, "ask"));
        var deny = Rules(settings, "deny");
        Assert.Equal(["command(rg)", "read_file(/x)"], [deny[0], deny[2]]);
        // Beside command(*) a line that agy does not take apart would pass the user's rule.
        var line = Whole(deny[1]["command(regex:".Length..^1]);
        Assert.Matches(line, "rg x > out.txt");
        Assert.Matches(line, "cd a && rg $(cat y)");
        Assert.DoesNotMatch(line, "rgb x > out.txt");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{"permissions":{"deny":"command(rg)"}}""")]
    [InlineData("""{"permissions":{"deny":[1]}}""")]
    public void Without_the_users_rules_to_keep_agy_asks(string text) =>
        Assert.Equal(("""{"trustedWorkspaces":["/w/own"]}""", false),
            (AgyAutoRules.Settings("/w/own", true, UserFile(text), windows: false), AgyAutoRules.CanBeKept("/w/own", UserFile(text), windows: false)));

    [Fact]
    public void It_asks_when_told_to_and_in_a_folder_no_rule_can_name()
    {
        Assert.Equal("""{"trustedWorkspaces":["/w/own"]}""", AgyAutoRules.Settings("/w/own", false, null, windows: false));
        foreach (var folder in new[] { "/w/own (2)", "/w/my own" })
        {
            Assert.False(Read(AgyAutoRules.Settings(folder, true, null, windows: false)).TryGetProperty("permissions", out _));
            Assert.False(AgyAutoRules.CanBeKept(folder, null, windows: false));
        }
        Assert.True(AgyAutoRules.CanBeKept("/w/own", null, windows: false));
        Assert.False(AgyAutoRules.CanBeKept("/" + new string('a', 150), null, windows: false));
    }

    [Fact]
    public void On_windows_it_is_agys_own_auto_mode()
    {
        var settings = Read(AgyAutoRules.Settings(@"C:\w\own", true, null, windows: true));
        Assert.Equal("auto", settings.GetProperty("agentMode").GetString());
        Assert.False(settings.TryGetProperty("permissions", out _));
    }
}
