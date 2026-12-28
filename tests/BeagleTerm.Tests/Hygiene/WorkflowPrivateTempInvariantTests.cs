using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A test job on a self-hosted Linux runner runs in its own temp directory. Those runners share one
/// <c>/tmp</c> with every other job and runner on the machine and nothing empties it: the .NET jobs left
/// about 4,500 entries there (test-host roots, the sockets of host processes the tests kill, and dotnet's
/// own <c>clr-debug-pipe-*</c> / <c>dotnet-diagnostic-*</c> files from every process that did not exit
/// cleanly), and a test that listed the temp directory failed on them five runs in a row.
/// <c>.github/actions/private-temp</c> points TMPDIR/TMP/TEMP at the job's RUNNER_TEMP, which the runner
/// empties after the job. It is the one owner of that on every OS: the Windows jobs had their own inline
/// step, and the E2E jobs (Windows only) were outside this check altogether.
/// </summary>
public class WorkflowPrivateTempInvariantTests
{
    /// <summary>What makes a job a test job: it runs one of the suites.</summary>
    private static readonly Regex RunsTests = new(
        @"\bdotnet\s+test\b|--dir\s+src/BeagleTerm\.Frontend\s+test\b|\bgo\s+test\b|scripts/tests/|\bplaywright\s+test\b",
        RegexOptions.Multiline);

    private static readonly Regex JobKey = new(@"^  (?<name>[A-Za-z0-9_-]+):\s*$", RegexOptions.Multiline);

    [Fact]
    public void EverySelfHostedTestJob_UsesAPrivateTempDirectory()
    {
        var violations = new List<string>();
        var testJobs = 0;
        foreach (var (name, text) in Workflows())
        {
            var jobsAt = Regex.Match(text, @"^jobs:\s*$", RegexOptions.Multiline);
            if (!jobsAt.Success) continue;
            var keys = JobKey.Matches(text, jobsAt.Index).ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                var start = keys[i].Index;
                var end = i + 1 < keys.Count ? keys[i + 1].Index : text.Length;
                var job = text[start..end];
                var runsOn = Regex.Match(job, @"^    runs-on:(?<v>.*)$", RegexOptions.Multiline).Groups["v"].Value;
                // A literal label list, a fromJSON of one, or a matrix entry that names the self-hosted labels.
                if (!runsOn.Contains("self-hosted", StringComparison.Ordinal) && !runsOn.Contains("self_hosted", StringComparison.Ordinal))
                    continue;
                if (!RunsTests.IsMatch(job)) continue;
                testJobs++;
                if (!job.Contains("uses: ./.github/actions/private-temp", StringComparison.Ordinal))
                    violations.Add($"{name}: job {keys[i].Groups["name"].Value}");
            }
        }

        Assert.True(testJobs > 0, "no self-hosted test job in any workflow; the patterns no longer match");
        Assert.True(violations.Count == 0,
            "A test job on a self-hosted runner writes into the machine's shared temp directory. Add, right after " +
            "actions/checkout, `- uses: ./.github/actions/private-temp`:\n  " + string.Join("\n  ", violations));
    }

    /// <summary>
    /// Two Windows runners on one machine share the service account's home. pnpm/action-setup empties <c>~/setup-pnpm</c> and installs
    /// into it, so a job beside it found no pnpm (win-build4, 2026-12-28). A job that can run there installs into its RUNNER_TEMP.
    /// Linux jobs keep the default: their package store lives in that folder.
    /// </summary>
    [Fact]
    public void EveryJobOnOurWindowsRunners_InstallsPnpmIntoItsOwnFolder()
    {
        var violations = new List<string>();
        var checkedCount = 0;
        foreach (var (name, text) in Workflows())
        {
            var keys = JobKey.Matches(text).ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                var job = text[keys[i].Index..(i + 1 < keys.Count ? keys[i + 1].Index : text.Length)];
                var runsOn = Regex.Match(job, @"^    runs-on:(?<v>.*)$", RegexOptions.Multiline).Groups["v"].Value;
                var ours = runsOn.Contains("self_hosted", StringComparison.Ordinal)
                    || (runsOn.Contains("self-hosted", StringComparison.Ordinal) && runsOn.Contains("Windows", StringComparison.Ordinal));
                if (!ours) continue;
                foreach (Match step in Regex.Matches(job, @"^      - uses: pnpm/action-setup@[^\n]*\n(?:(?:        [^\n]*)?\n)*", RegexOptions.Multiline))
                {
                    checkedCount++;
                    if (!Regex.IsMatch(step.Value, @"^\s+dest:[^\n]*runner\.temp", RegexOptions.Multiline))
                        violations.Add($"{name}: job {keys[i].Groups["name"].Value}");
                }
            }
        }

        Assert.True(checkedCount > 0, "no job on our Windows runners sets up pnpm; the patterns no longer match");
        Assert.True(violations.Count == 0,
            "pnpm is installed into a folder the machine's other runners empty. Give pnpm/action-setup, under with:, " +
            "`dest: ${{ runner.temp }}/setup-pnpm`:\n  " + string.Join("\n  ", violations));
    }

    /// <summary>The action is the one place a workflow points the temp variables anywhere.</summary>
    [Fact]
    public void NoWorkflow_SetsTheTempVariablesItself()
    {
        var setsTemp = new Regex(@"\b(?:TEMP|TMP|TMPDIR)=[^\n]*>>\s*""?\$(?:env:)?GITHUB_ENV", RegexOptions.Multiline);
        var violations = Workflows()
            .SelectMany(w => setsTemp.Matches(w.Text).Select(m => $"{w.Name}: {m.Value.Trim()}"))
            .ToList();
        Assert.True(violations.Count == 0,
            "Use `- uses: ./.github/actions/private-temp` instead of setting the temp variables inline:\n  " +
            string.Join("\n  ", violations));
    }

    [Fact]
    public void ThePrivateTempAction_PointsEveryTempVariableAtRunnerTemp()
    {
        var action = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "actions", "private-temp", "action.yml"));
        Assert.Contains("dir=\"$RUNNER_TEMP\"", action, StringComparison.Ordinal);
        foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" })
            Assert.Contains($"echo \"{variable}=$dir\"", action, StringComparison.Ordinal);
        Assert.Contains("$GITHUB_ENV", action, StringComparison.Ordinal);
        // Windows: the same three, from the same RUNNER_TEMP.
        Assert.Contains("$dir = $env:RUNNER_TEMP", action, StringComparison.Ordinal);
        foreach (var variable in new[] { "TMPDIR", "TMP", "TEMP" })
            Assert.Contains($"\"{variable}=$dir\" >> $env:GITHUB_ENV", action, StringComparison.Ordinal);
    }

    private static IEnumerable<(string Name, string Text)> Workflows()
    {
        var dir = Path.Combine(RepoRoot(), ".github", "workflows");
        foreach (var file in Directory.EnumerateFiles(dir, "*.yml").Concat(Directory.EnumerateFiles(dir, "*.yaml")))
            yield return (Path.GetFileName(file), File.ReadAllText(file).Replace("\r\n", "\n"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
