using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A job on a self-hosted runner uploads only what its own tests wrote. The runner's workspace stays from job to job and
/// actions/checkout empties it. A job that ends before that, in "Set up runner" because its machine had no room, skips the
/// checkout and the tests, but a step with <c>always()</c> still runs: on 2026-12-25 a shard of merge batch 150 uploaded the results an
/// earlier batch had left, and the batch was red for five tests it did not contain. So such an upload also asks whether the
/// step that runs the tests ran.
/// </summary>
public class WorkflowOwnResultsInvariantTests
{
    private static readonly Regex JobKey = new(@"^  (?<name>[A-Za-z0-9_-]+):[ \t]*$", RegexOptions.Multiline);
    private static readonly Regex StepStart = new(@"^      - ", RegexOptions.Multiline);
    private static readonly Regex If = new(@"^        if:(?<v>.*)$", RegexOptions.Multiline);
    private static readonly Regex RunsAnyway = new(@"always\(\)|!\s*cancelled\(\)|failure\(\)");
    private static readonly Regex AsksForTheTests = new(@"&& steps\.tests\.outcome != 'skipped'");

    [Fact]
    public void AnUploadOnASelfHostedRunner_IsSkippedWhenTheTestsNeverRan()
    {
        var uploads = 0;
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml"))
        {
            var (found, wrong) = Check(Path.GetFileName(file), File.ReadAllText(file).Replace("\r\n", "\n"));
            uploads += found;
            violations.AddRange(wrong);
        }

        Assert.True(uploads > 0, "no upload on a self-hosted runner that runs after a failure; the patterns no longer match");
        Assert.True(violations.Count == 0,
            "An upload can take the results an earlier job left in the runner's workspace. Give the step that runs the tests " +
            "`id: tests` and the upload `if: ${{ always() && steps.tests.outcome != 'skipped' }}`:\n  " + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("always()", "id: tests", 1)]
    [InlineData("${{ !cancelled() }}", "id: tests", 1)]
    [InlineData("${{ always() && steps.tests.outcome != 'skipped' }}", "id: tests", 0)]
    [InlineData("${{ always() && steps.tests.outcome != 'skipped' }}", "id: other", 1)] // no such step: its outcome is empty, never 'skipped'
    public void TheCheck_FindsAnUploadThatDoesNotAsk(string condition, string id, int expected)
    {
        var job = "jobs:\n  shard:\n    runs-on: [self-hosted]\n    steps:\n      - name: Run\n        " + id +
                  "\n        run: dotnet test\n      - name: Upload\n        if: " + condition +
                  "\n        uses: actions/upload-artifact@v4\n        with:\n          path: test-results\n";
        var (found, wrong) = Check("x.yml", job);
        Assert.Equal((1, expected), (found, wrong.Count));
    }

    private static (int Uploads, List<string> Violations) Check(string workflow, string text)
    {
        var uploads = 0;
        var violations = new List<string>();
        var jobsAt = Regex.Match(text, @"^jobs:\s*$", RegexOptions.Multiline);
        if (!jobsAt.Success) return (uploads, violations);
        var keys = JobKey.Matches(text, jobsAt.Index).ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            var job = text[keys[i].Index..(i + 1 < keys.Count ? keys[i + 1].Index : text.Length)];
            var runsOn = Regex.Match(job, @"^    runs-on:(?<v>.*)$", RegexOptions.Multiline).Groups["v"].Value;
            if (!runsOn.Contains("self-hosted", StringComparison.Ordinal) && !runsOn.Contains("self_hosted", StringComparison.Ordinal)) continue;
            var hasTestsStep = Regex.IsMatch(job, @"^        id: tests[ \t]*$", RegexOptions.Multiline);
            foreach (var step in StepStart.Split(job).Skip(1))
            {
                var condition = If.Match(step).Groups["v"].Value;
                if (!step.Contains("actions/upload-artifact@", StringComparison.Ordinal) || !RunsAnyway.IsMatch(condition)) continue;
                // The runner empties its temp directory itself, so nothing of an earlier job is there.
                var paths = Regex.Match(step, @"^          path:(?<v>.*(?:\n {12}.*)*)", RegexOptions.Multiline).Groups["v"].Value
                    .Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0 && p != "|");
                if (paths.All(p => p.StartsWith("${{ runner.temp }}", StringComparison.Ordinal))) continue;
                uploads++;
                if (!hasTestsStep || !AsksForTheTests.IsMatch(condition))
                    violations.Add($"{workflow}: job {keys[i].Groups["name"].Value}, step {step.Split('\n')[0]}");
            }
        }

        return (uploads, violations);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
