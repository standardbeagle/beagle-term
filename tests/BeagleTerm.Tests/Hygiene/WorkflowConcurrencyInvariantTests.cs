using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every workflow a pull request runs cancels its own superseded runs. Without a top-level <c>concurrency:</c>
/// keyed on the branch (or the pull request) with <c>cancel-in-progress</c>, each push to a branch leaves the
/// previous head's run queued for a runner although its result no longer means anything: merging main into a
/// dozen branches at once queued 254 runs (2026-12-21), most of them for heads that had already moved, and they
/// starved the pull requests nearest merging. Private Names Lint and Event Subscription Lint were the two without
/// it. A workflow with no <c>pull_request</c> trigger (docs deploy, release, a reusable workflow) is not held to
/// this: those queue on purpose.
/// </summary>
public class WorkflowConcurrencyInvariantTests
{
    private static readonly Regex PullRequestTrigger = new(@"^  pull_request(_target)?:", RegexOptions.Multiline);
    private static readonly Regex TopLevelConcurrency = new(@"^concurrency:[^\n]*\n(?<body>(?:(?:[ \t][^\n]*)?\n)*)", RegexOptions.Multiline);

    [Fact]
    public void EveryPullRequestWorkflow_CancelsItsSupersededRuns()
    {
        var violations = new List<string>();
        var checkedCount = 0;
        foreach (var (name, text) in Workflows())
        {
            if (!PullRequestTrigger.IsMatch(text)) continue;
            checkedCount++;
            var why = WhyNot(text);
            if (why is not null) violations.Add($"{name}: {why}");
        }

        Assert.True(checkedCount > 0, "no workflow has a pull_request trigger; the pattern no longer matches");
        Assert.True(violations.Count == 0,
            "A workflow that runs for pull requests leaves superseded runs queued. Add, above jobs:\n" +
            "concurrency:\n  group: ${{ github.workflow }}-${{ github.event_name == 'workflow_dispatch' && github.run_id || " +
            "github.event.pull_request.number || github.ref }}\n  cancel-in-progress: true\n  " +
            string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("on:\n  pull_request:\njobs:\n  a:\n", false)]
    [InlineData("on:\n  pull_request:\nconcurrency:\n  group: ${{ github.workflow }}-${{ github.ref }}\n  cancel-in-progress: true\njobs:\n", true)]
    [InlineData("on:\n  pull_request:\nconcurrency:\n  # why\n  group: ${{ github.workflow }}-${{ github.event.pull_request.number || github.ref }}\n  cancel-in-progress: ${{ github.event_name == 'pull_request' }}\njobs:\n", true)]
    [InlineData("on:\n  pull_request:\nconcurrency:\n  group: ${{ github.workflow }}-${{ github.ref }}\n  cancel-in-progress: false\njobs:\n", false)]
    [InlineData("on:\n  pull_request:\nconcurrency:\n  group: ${{ github.workflow }}\n  cancel-in-progress: true\njobs:\n", false)]
    [InlineData("on:\n  pull_request:\njobs:\n  a:\n    concurrency:\n      group: x-${{ github.ref }}\n      cancel-in-progress: true\n", false)]
    public void TheRule_ReadsAWorkflowAsMeant(string workflow, bool cancels) =>
        Assert.Equal(cancels, WhyNot(workflow) is null);

    private static string? WhyNot(string text)
    {
        var m = TopLevelConcurrency.Match(text);
        if (!m.Success) return "no top-level concurrency:";
        var body = m.Groups["body"].Value;
        var group = Regex.Match(body, @"^\s+group:\s*(?<v>[^\n]*)$", RegexOptions.Multiline);
        if (!group.Success || !Regex.IsMatch(group.Groups["v"].Value, @"github\.(ref|head_ref|event\.pull_request\.number)\b"))
            return "concurrency group is not keyed on the branch or pull request (github.ref / github.event.pull_request.number)";
        var cancel = Regex.Match(body, @"^\s+cancel-in-progress:\s*(?<v>[^\n#]*)", RegexOptions.Multiline);
        if (!cancel.Success) return "concurrency has no cancel-in-progress";
        var v = cancel.Groups["v"].Value.Trim();
        if (v == "true" || (v.StartsWith("${{", StringComparison.Ordinal) && v.Contains("pull_request", StringComparison.Ordinal)))
            return null;
        return $"cancel-in-progress is {v}, so a pull request's superseded run is not cancelled";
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
