using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every pwsh an E2E spec starts in a terminal (<c>/x pwsh</c>, <c>/tile pwsh</c>, typed into the command
/// input or passed to <c>openPty</c>) passes <c>-NoProfile</c>.
///
/// <para>Without it the spec runs whatever profile the account on the E2E box has, and waits for a prompt
/// that profile decides when to draw. On the Windows E2E box (basebox) it is a conda init: the terminal shows the banner, then
/// nothing for ~13s ("Loading personal and system profiles took 12968ms."), and every 15s wait for "PS" after
/// the xterm appears failed — three tests in connect-restore-robustness at once, and earlier pty-desktop-switch
/// and pty-resize. The run of <c>1</c>s (<c>0</c>s on 7.6.10) the failures printed before the banner is not
/// terminal output or input — a tap of every process frame both ways held no such bytes. It tracks the last
/// character of the version number, 32 times, which fits xterm's DOM renderer measuring a glyph's width in a
/// helper element that a locator's textContent includes.</para>
///
/// <para>A spec about what BeagleTerm adds to a user's own prompt cannot pass <c>-NoProfile</c>: such a prompt is left alone.
/// It starts pwsh from an agent template, which can give one terminal an environment, and the same template must point
/// <c>XDG_CONFIG_HOME</c>, where PowerShell looks for the user's profile, at a fresh folder (<c>emptyProfileFolder()</c>).</para>
/// </summary>
public class E2ePwshProfileInvariantTests
{
    /// <summary>A pwsh slash command given to the command input or to <c>openPty</c>; group <c>args</c> is the rest of the literal.</summary>
    internal static readonly Regex PwshSpawn = new(
        @"(?:\.fill|openPty)\(\s*(?:page\s*,\s*)?(?<q>['""`])/(?:x|tile)\s+pwsh\b(?<args>[^'""`]*)\k<q>",
        RegexOptions.Compiled);

    /// <summary>An agent template in a string literal that starts pwsh; group <c>rest</c> is what follows in that literal.</summary>
    internal static readonly Regex PwshTemplate = new(
        @"(?:\\n|\b)command\s+\\?""(?:[^""\\\s]*/)?pwsh(?:\.exe)?\\?""(?<rest>[^'`]*)",
        RegexOptions.Compiled);

    /// <summary>The template itself gives the terminal an empty profile folder made for it; any other value does not count.</summary>
    internal static bool HasOwnEmptyProfile(string rest) =>
        Regex.IsMatch(rest, @"(?:\\n|\b)env\s+""XDG_CONFIG_HOME""\s+""\$\{emptyProfileFolder\(\)\}""");

    internal static bool SkipsProfile(string args) =>
        Regex.IsMatch(args, @"(^|\s)-NoProfile\b", RegexOptions.IgnoreCase);

    [Fact]
    public void EveryPwshAnE2eSpecStarts_SkipsTheProfile()
    {
        var root = RepoRoot();
        var playwright = Path.Combine(root, "tests", "playwright");
        var violations = new List<string>();
        var spawns = 0;
        foreach (var dir in new[] { "tests", "fixtures" })
        {
            var path = Path.Combine(playwright, dir);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*.ts", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                foreach (Match m in PwshSpawn.Matches(text))
                {
                    spawns++;
                    if (SkipsProfile(m.Groups["args"].Value)) continue;
                    var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                    violations.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{line}: {m.Value}");
                }
                foreach (Match m in PwshTemplate.Matches(text))
                {
                    var rest = m.Groups["rest"].Value;
                    if (TemplateSkipsProfile(rest) || HasOwnEmptyProfile(rest)) continue;
                    var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                    violations.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{line}: {m.Value}");
                }
            }
        }

        Assert.True(spawns > 0, "the scan found no pwsh spawn in any spec; the pattern no longer matches how specs start one");
        Assert.True(violations.Count == 0,
            "A spec's pwsh loads the E2E box's profile, so when its prompt appears is the profile's business (a conda " +
            "init there takes ~13s). Add -NoProfile:\n  " + string.Join("\n  ", violations));
    }

    internal static bool TemplateSkipsProfile(string rest) =>
        Regex.IsMatch(rest, @"^[^\r\n]*?""-NoProfile\\?""", RegexOptions.IgnoreCase);

    [Theory]
    [InlineData("`command \"pwsh\" \"-NoLogo\"\\nenv \"XDG_CONFIG_HOME\" \"${emptyProfileFolder()}\"\\n`", true)]
    [InlineData("`command \"pwsh\" \"-NoLogo\" \"-NoProfile\"\\n`", true)]
    [InlineData("`command \"pwsh\" \"-NoLogo\"\\n`", false)]
    [InlineData("'command \"/usr/bin/pwsh\"\\n'", false)]
    [InlineData("`command \"pwsh\"\\nenv \"XDG_CONFIG_HOME\" \"/srv/config\"\\n`", false)]
    [InlineData("`command \"pwsh\"\\nenv \"OTHER\" \"${emptyProfileFolder()}\"\\n`", false)]
    // Another launch's folder does not cover this one.
    [InlineData("`command \"pwsh\"\\n`; const other = `env \"XDG_CONFIG_HOME\" \"${emptyProfileFolder()}\"\\n`", false)]
    public void ATemplatesPwsh_NeedsAnEmptyProfileFolderOfItsOwn(string source, bool accepted)
    {
        var m = PwshTemplate.Match(source);
        Assert.True(m.Success);
        var rest = m.Groups["rest"].Value;
        Assert.Equal(accepted, TemplateSkipsProfile(rest) || HasOwnEmptyProfile(rest));
    }

    [Theory]
    [InlineData("await textarea(page).fill('/x pwsh');", true, false)]
    [InlineData("await textarea(page).fill('/x pwsh -NoLogo');", true, false)]
    [InlineData("await textarea(page).fill('/x pwsh -NoProfile');", true, true)]
    [InlineData("await textarea(page).fill(`/tile pwsh -NoLogo -noprofile -NoExit -EncodedCommand ${s}`);", true, true)]
    [InlineData("await openPty(page, '/x pwsh', 'PS');", true, false)]
    [InlineData("blocks.filter({ hasText: '/x pwsh' });", false, false)]
    [InlineData("await textarea(page).fill('/x pwsh -NoProfileX');", true, false)]
    public void TheScan_FindsSpawns_AndReadsTheirArguments(string source, bool isSpawn, bool skipsProfile)
    {
        var m = PwshSpawn.Match(source);
        Assert.Equal(isSpawn, m.Success);
        if (m.Success) Assert.Equal(skipsProfile, SkipsProfile(m.Groups["args"].Value));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
