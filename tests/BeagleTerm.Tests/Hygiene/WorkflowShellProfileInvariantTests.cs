using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A workflow step's PowerShell never loads the runner account's profile. GitHub's own <c>shell: pwsh</c>
/// template is <c>pwsh -command ". '{0}'"</c>, which runs the profile first, and a Windows step with no
/// <c>shell:</c> gets that template too. The E2E box's profile ran a conda init (~13s per pwsh, 2026-12-12),
/// and whatever a profile changes (PATH, the current directory, modules) becomes part of the job without
/// anyone declaring it. So every <c>shell: pwsh</c> / <c>shell: powershell</c> passes <c>-NoProfile</c>, and
/// every job whose <c>runs-on</c> names Windows sets a <c>defaults: run: shell:</c> that does.
/// </summary>
public class WorkflowShellProfileInvariantTests
{
    private static readonly Regex Shell = new(@"^\s*shell:\s*(?<cmd>(pwsh|powershell)\b.*)$", RegexOptions.Multiline);
    private static readonly Regex WindowsJob = new(@"^    runs-on:.*\b[Ww]indows\b", RegexOptions.Multiline);

    [Fact]
    public void EveryPowerShellStep_SkipsTheProfile()
    {
        var violations = new List<string>();
        var shells = 0;
        foreach (var (name, text) in Workflows())
        {
            foreach (Match m in Shell.Matches(text))
            {
                shells++;
                if (!Regex.IsMatch(m.Groups["cmd"].Value, @"\s-NoProfile\b", RegexOptions.IgnoreCase))
                    violations.Add($"{name}:{Line(text, m.Index)}: {m.Value.Trim()}");
            }
        }

        Assert.True(shells > 0, "no PowerShell shell: line in any workflow; the pattern no longer matches");
        Assert.True(violations.Count == 0,
            "A workflow step runs PowerShell with the runner account's profile. Use " +
            "shell: pwsh -NoProfile -NonInteractive -Command \". '{0}'\":\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void EveryWindowsJob_DefaultsToAShellWithoutTheProfile()
    {
        var violations = new List<string>();
        var jobs = 0;
        foreach (var (name, text) in Workflows())
        {
            foreach (Match m in WindowsJob.Matches(text))
            {
                jobs++;
                // The job's own block: up to the next line indented as a job key (two spaces) or the end.
                var rest = text[m.Index..];
                var end = Regex.Match(rest[1..], @"^  [A-Za-z0-9_-]+:\s*$", RegexOptions.Multiline);
                var job = end.Success ? rest[..(end.Index + 1)] : rest;
                if (!Regex.IsMatch(job, @"^    defaults:\s*\n      run:\s*\n        shell:\s*(pwsh|powershell)\b[^\n]*-NoProfile", RegexOptions.Multiline))
                    violations.Add($"{name}:{Line(text, m.Index)}: {m.Value.Trim()}");
            }
        }

        Assert.True(jobs > 0, "no Windows job in any workflow; the pattern no longer matches");
        Assert.True(violations.Count == 0,
            "A Windows job has no defaults: run: shell: with -NoProfile, so its steps without a shell: load the " +
            "runner account's profile:\n  " + string.Join("\n  ", violations));
    }

    private static IEnumerable<(string Name, string Text)> Workflows()
    {
        var dir = Path.Combine(RepoRoot(), ".github", "workflows");
        foreach (var file in Directory.EnumerateFiles(dir, "*.yml").Concat(Directory.EnumerateFiles(dir, "*.yaml")))
            yield return (Path.GetFileName(file), File.ReadAllText(file).Replace("\r\n", "\n"));
    }

    private static int Line(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
