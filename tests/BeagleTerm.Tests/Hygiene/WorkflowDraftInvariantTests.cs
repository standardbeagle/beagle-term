using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A draft pull request takes no self-hosted runner, and every required check reports once it is ready. A stack of
/// twelve drafts pushed at once put more than twenty jobs ahead of the merge batch (2026-12-22). Two halves, and
/// each is a fault without the other: a job a draft skips must start on <c>ready_for_review</c>, or a pull request
/// marked ready waits for a check that never comes; and a skipped job must not carry a required check's name, since
/// GitHub counts a skipped required check as passed. A skipped job whose name is an expression shows the
/// expression's text, so the required name is absent until the job runs.
/// </summary>
public class WorkflowDraftInvariantTests
{
    private const string NotADraft = "!github.event.pull_request.draft";

    /// <summary>What keeps a self-hosted job off a draft: the guard, or a condition no pull request of this repository meets
    /// (scripts/ci/windows-checks-needed.sh answers windows=true for a fork only, and a fork's jobs are GitHub-hosted).</summary>
    private static readonly string[] Guards =
    [
        NotADraft,
        "needs.changes.outputs.windows == 'true'",
        "needs.changes.outputs.matrix != '[]'",
        "github.event_name == 'workflow_dispatch'",
    ];

    /// <summary>The checks a pull request must have to join a merge batch, by the job that reports each.</summary>
    private static readonly (string Check, string Workflow, string Job)[] Required =
    [
        ("frontend", "fast-checks.yml", "frontend"),
        ("installers", "fast-checks.yml", "installers"),
        ("Bare += on singleton events", "event-subscription-lint.yml", "event-subscription-lint"),
        ("No private names in the tree", "private-names-lint.yml", "private-names-lint"),
        ("actionlint", "workflow-lint.yml", "actionlint"),
        ("hygiene", "hygiene.yml", "hygiene"),
    ];

    [Fact]
    public void NoSelfHostedJob_RunsForADraft()
    {
        var seen = 0;
        var wrong = new List<string>();
        foreach (var (file, text) in PullRequestWorkflows())
            foreach (var (job, body) in Jobs(text))
            {
                if (!Regex.IsMatch(Value(body, "runs-on"), "self-hosted|self_hosted")) continue;
                seen++;
                if (!Guards.Any(g => Value(body, "if").Contains(g, StringComparison.Ordinal))) wrong.Add($"{file}: {job}");
            }
        Assert.True(seen > 0, "no self-hosted job in any pull-request workflow; the pattern no longer matches");
        Assert.True(wrong.Count == 0, $"A draft would take a self-hosted runner. Add `{NotADraft}` to the job's if:\n  " + string.Join("\n  ", wrong));
    }

    [Fact]
    public void WhatADraftSkips_StartsWhenItIsReady_AndIsNotTakenForPassed()
    {
        var guarded = 0;
        var wrong = new List<string>();
        foreach (var (file, text) in PullRequestWorkflows())
        {
            var jobs = Jobs(text).Where(j => Value(j.Body, "if").Contains(NotADraft, StringComparison.Ordinal)).ToList();
            if (jobs.Count == 0) continue;
            guarded += jobs.Count;
            var types = Regex.Match(text, @"^  pull_request:[^\n]*\n(?:    [^\n]*\n)*?    types: \[(?<t>[^\]]*)\]", RegexOptions.Multiline).Groups["t"].Value;
            // Naming any type drops the defaults, so all four must be there.
            foreach (var type in new[] { "opened", "synchronize", "reopened", "ready_for_review" })
                if (!types.Split(',', StringSplitOptions.TrimEntries).Contains(type)) wrong.Add($"{file}: pull_request types lack {type}");
            foreach (var (job, body) in jobs)
                if (Required.Any(r => r.Check == (Value(body, "name") is { Length: > 0 } n ? n : job)))
                    wrong.Add($"{file}: {job} is skipped on a draft under the name of a required check, which counts as passed");
        }
        Assert.True(guarded > 0, "no job is guarded against drafts; the pattern no longer matches");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void EveryRequiredCheck_IsReportedByAJobOfAPullRequestWorkflow()
    {
        var workflows = PullRequestWorkflows().ToDictionary(w => w.File, w => w.Text);
        foreach (var (check, file, job) in Required)
        {
            Assert.True(workflows.TryGetValue(file, out var text), $"{file} does not run for pull requests, so {check} never reports");
            var body = Jobs(text!).FirstOrDefault(j => j.Job == job).Body;
            Assert.True(body is not null, $"{file} has no job {job}, which reports {check}");
            var name = Value(body!, "name");
            Assert.True((name.Length == 0 ? job : name).Contains(check, StringComparison.Ordinal), $"{file}: {job} no longer reports {check}");
        }
        // `frontend` has an expression for a name, so a change it has nothing to check in needs the job that says so.
        var notNeeded = Jobs(workflows["fast-checks.yml"]).FirstOrDefault(j => j.Job == "frontend-not-needed").Body;
        Assert.True(notNeeded is not null, "fast-checks.yml: a change that touches nothing `frontend` checks would wait for it forever");
        Assert.Contains("needs.changes.outputs.relevant == 'false'", Value(notNeeded!, "if"), StringComparison.Ordinal);
        Assert.Contains("'frontend'", Value(notNeeded!, "name"), StringComparison.Ordinal);
    }

    private static string Value(string job, string key) =>
        Regex.Match(job, $@"^    {key}:[ ]*(?<v>[^\n]*)$", RegexOptions.Multiline).Groups["v"].Value.Trim();

    private static IEnumerable<(string Job, string Body)> Jobs(string text)
    {
        var at = Regex.Match(text, @"^jobs:\s*$", RegexOptions.Multiline);
        if (!at.Success) yield break;
        var keys = Regex.Matches(text[at.Index..], @"^  (?<n>[A-Za-z0-9_-]+):\s*$", RegexOptions.Multiline).ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            var start = at.Index + keys[i].Index;
            var end = i + 1 < keys.Count ? at.Index + keys[i + 1].Index : text.Length;
            yield return (keys[i].Groups["n"].Value, text[start..end]);
        }
    }

    private static IEnumerable<(string File, string Text)> PullRequestWorkflows()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, ".github", "workflows"), "*.yml"))
        {
            var text = File.ReadAllText(file).Replace("\r\n", "\n");
            if (Regex.IsMatch(text, @"^  pull_request:", RegexOptions.Multiline)) yield return (Path.GetFileName(file), text);
        }
    }
}
