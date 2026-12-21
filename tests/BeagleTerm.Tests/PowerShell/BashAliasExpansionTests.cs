using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Bash's alias substitution, applied to a typed line before it is turned into an argv
/// (<see cref="BashAliasExpansion.ApplyAliases"/>), and the quoting of the line it hands back.
/// </summary>
public class BashAliasExpansionTests
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["sudo"] = "sudo ",
        ["ll"] = "ls -l",
        ["ls"] = "ls --color",
        ["s"] = "doas",
        ["s2"] = "sudo",
        ["nh"] = "nohup ",
        ["sE"] = "sudo -E ",
        ["cc"] = "claude --model opus",
        ["e"] = "",
    };

    private static string? Apply(string line)
        => BashAliasExpansion.ApplyAliases(line, Aliases) is { } s ? Regex.Replace(s.Trim(), @"\s+", " ") : null;

    // `alias sudo='sudo '`: a body that ends in a blank makes bash check the NEXT word too.
    [Theory]
    [InlineData("sudo ll /tmp", "sudo ls --color -l /tmp")]
    [InlineData("sudo cc", "sudo claude --model opus")]
    [InlineData("nh sudo ll", "nohup sudo ls --color -l")]
    [InlineData("sE ll", "sudo -E ls --color -l")]
    [InlineData("sudo vim x", "sudo vim x")]
    // The replacement's first word is an alias ending in a blank: its rule applies in turn.
    [InlineData("s2 ll", "sudo ls --color -l")]
    public void ABodyEndingInABlank_ExpandsTheNextWordToo(string line, string expected)
        => Assert.Equal(expected, Apply(line));

    [Theory]
    [InlineData("s ll", "doas ll")]            // no trailing blank: only the command word
    [InlineData("ll x", "ls --color -l x")]    // the replacement's first word is checked in turn
    [InlineData("ls", "ls --color")]           // ... but an alias is not expanded inside itself
    [InlineData("cc ll", "claude --model opus ll")]
    public void ABodyWithoutATrailingBlank_ExpandsOnlyTheCommandWord(string line, string expected)
        => Assert.Equal(expected, Apply(line));

    [Fact]
    public void ALineThatNamesNoAlias_IsNull()
    {
        Assert.Null(Apply("vim ll"));
        Assert.Null(Apply(""));
    }

    [Fact]
    public void AnEmptyBody_LeavesTheRestOfTheLine()
        => Assert.Equal("vim", Apply("e vim"));

    [Fact]
    public void ASelfFeedingChain_Terminates()
    {
        var loop = new Dictionary<string, string> { ["a"] = "b ", ["b"] = "a ", ["c"] = "a " };
        Assert.NotNull(BashAliasExpansion.ApplyAliases("c a b a b a b a b a b", loop));
    }

    // ── The quoting the host hands the frontend ─────────────────────────────────────────────
    //
    // command-line-roundtrip.json is shared with the frontend's command-line.test.ts: the line
    // ToCommandLine writes must read back as the same words here (BashWordExpansion) and there
    // (parseCommandLine, the fallback when the host gave no argv).

    public static IEnumerable<object[]> RoundTripCases()
    {
        var path = Path.Combine(FindRepoRoot(), "src", "BeagleTerm.Frontend", "src", "lib", "utils", "command-line-roundtrip.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var env = c.TryGetProperty("env", out var e)
                ? e.EnumerateArray().Select(p => (p[0].GetString()!, p[1].GetString()!)).ToList()
                : [];
            var argv = c.GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToList();
            yield return [c.GetProperty("line").GetString()!, new BashAliasExpansion.SimpleInvocation(env, argv)];
        }
    }

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void ToCommandLine_WritesTheFixtureLine_AndBashReadsItBack(string line, object invocation)
    {
        var inv = (BashAliasExpansion.SimpleInvocation)invocation;
        Assert.Equal(line, BashAliasExpansion.ToCommandLine(inv));
        var ctx = new LaunchContext(_ => null, Path.Combine(Path.GetFullPath("/nonexistent"), "beagle-nowhere-" + Guid.NewGuid().ToString("N")), "/home/u");
        Assert.Equal(BashAliasExpansion.ToArgv(inv), BashWordExpansion.ExpandLine(line, ctx));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
