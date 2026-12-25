using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A job that can sign or publish runs on GitHub's machines: fresh for each job, and used by nothing else. That is every
/// job that can enter the <c>release</c> environment or reads a secret of ours. Its <c>runs-on</c> names no self-hosted
/// machine, and its first step stops the job anywhere else, because a label alone does not say whose machine answers it.
/// </summary>
public class ReleaseJobsHostedInvariantTests
{
    private static readonly Regex JobKey = new(@"^  (?<name>[A-Za-z0-9_-]+):[ \t]*(?:#.*)?$", RegexOptions.Multiline);

    /// <summary>The release environment, always or on a condition, or a secret other than the run's own token.</summary>
    private static readonly Regex HoldsAKey = new(
        @"^    environment:.*\brelease\b|^      name:.*\brelease\b|\bsecrets(?:\.(?!GITHUB_TOKEN\b)[A-Za-z_]+|\[)",
        RegexOptions.Multiline);

    private static readonly Regex GuardFirst = new(
        @"^    steps:\n      - name: [^\n]*\n        if: runner\.environment != 'github-hosted'\n        run: \|\n(?:          [^\n]*\n)*?          exit 1\n(?=      - )",
        RegexOptions.Multiline);

    [Fact]
    public void EveryJobThatCanSignOrPublish_RunsOnGitHubsMachinesOnly()
    {
        var holders = new List<string>();
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.y*ml"))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n");
            var jobsAt = Regex.Match(text, @"^jobs:\s*$", RegexOptions.Multiline);
            if (!jobsAt.Success) continue;
            // Every job would get it, those on our own machines too.
            if (HoldsAKey.IsMatch(text[..jobsAt.Index])) violations.Add($"{Path.GetFileName(file)}: a key for the whole workflow");
            var keys = JobKey.Matches(text, jobsAt.Index).ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                var job = text[keys[i].Index..(i + 1 < keys.Count ? keys[i + 1].Index : text.Length)];
                if (!HoldsAKey.IsMatch(job)) continue;
                var name = $"{Path.GetFileName(file)}: {keys[i].Groups["name"].Value}";
                holders.Add(name);
                var runsOn = Regex.Match(job, @"^    runs-on:(?<v>.*)$", RegexOptions.Multiline).Groups["v"].Value;
                if (runsOn.Contains("self-hosted", StringComparison.Ordinal)) violations.Add($"{name}: runs-on names a self-hosted machine");
                if (!GuardFirst.IsMatch(job)) violations.Add($"{name}: its first step does not stop it outside GitHub's machines");
            }
        }

        // Found, so that a changed layout cannot make this pass by matching nothing.
        foreach (var known in new[] { "macos", "windows", "publish", "winget", "package-managers" })
            Assert.Contains($"release.yml: {known}", holders);
        Assert.Contains("signing-check.yml: windows", holders);
        Assert.True(violations.Count == 0,
            "A job with a key or a publishing token runs on GitHub's machines (see `publish` in release.yml for the first step):\n  " +
            string.Join("\n  ", violations));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
