using System.Text.RegularExpressions;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Pins <c>scripts/ci/checks.txt</c>, the one table from a changed path to the checks it needs. <c>tman affected</c> and the
/// pull request's workflows both read it (<c>scripts/ci/checks-for.ps1</c>), so what a push finds and what its pull request
/// finds cannot drift apart: a job a pull request gets has a line, a command run here is one its workflow runs, and no
/// workflow that asks the table keeps a path list of its own.
/// </summary>
public class CheckTableTests
{
    private static readonly string s_root = SourceTree.Root;
    private static readonly string[][] s_lines = Read("scripts/ci/checks.txt").Split('\n')
        .Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#')
        .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToArray();

    [Fact]
    public void EveryJobOfAPullRequest_IsInTheTable()
    {
        var listed = Lines("check").Select(l => l[2..]).Concat(Lines("decides").Select(l => l[1..]))
            .SelectMany(l => l[1..].Select(job => $"{l[0]}: {job}")).ToHashSet(StringComparer.Ordinal);
        var jobs = PullRequestJobs().ToList();

        Assert.NotEmpty(jobs);
        var missing = jobs.Where(j => !listed.Contains(j)).ToList();
        Assert.True(missing.Count == 0,
            "A pull request gets these jobs and scripts/ci/checks.txt does not name them, so `tman affected` neither runs them nor " +
            "says that it did not. Add a `check` line with a `run` or a `left` line:\n  " + string.Join("\n  ", missing));
    }

    [Fact]
    public void EveryCheck_NamesJobsThatExist_AndSaysWhatHappensHere()
    {
        var problems = new List<string>();
        foreach (var check in Lines("check"))
        {
            var (name, workflow) = (check[1], check[2]);
            var text = Read($".github/workflows/{workflow}");
            foreach (var job in check[3..])
                if (!Regex.IsMatch(text, $@"^  {Regex.Escape(job)}:\s*$", RegexOptions.Multiline)) problems.Add($"{name}: {workflow} has no job {job}");
            if (!Lines("run").Concat(Lines("left")).Concat(Lines("tests")).Any(l => l[1] == name)) problems.Add($"{name}: no run, tests or left line");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void WhatRunsHere_IsWhatTheWorkflowRuns()
    {
        var runs = Lines("run").ToList();
        Assert.NotEmpty(runs);
        foreach (var run in runs)
        {
            var workflow = Lines("check").Single(l => l[1] == run[1])[2];
            // The script, whatever shell starts it; a program without one (actionlint) by its name.
            var script = run[2..].FirstOrDefault(w => w.Contains('/'));
            Assert.True(script is null || File.Exists(Path.Combine(s_root, script)), $"{run[1]}: {script} does not exist");
            Assert.True(Read($".github/workflows/{workflow}").Contains(script ?? run[2], StringComparison.Ordinal), $"{run[1]}: {workflow} does not run {script ?? run[2]}");
        }
    }

    [Theory]
    [InlineData("fast-checks.yml", "frontend", "precompiled", "site")]
    [InlineData("event-subscription-lint.yml", "event-subscriptions")]
    public void AWorkflowThatSkipsAJob_AsksTheTable(string workflow, params string[] checks)
    {
        var text = Read($".github/workflows/{workflow}");
        Assert.Contains("scripts/ci/checks-for.ps1 -PathsFrom", text, StringComparison.Ordinal);
        Assert.DoesNotContain("case \"$f\"", text, StringComparison.Ordinal);
        foreach (var check in checks) Assert.Contains($"grep -qx {check} <<< \"$checks\"", text, StringComparison.Ordinal);

        // A push to main starts the workflow by GitHub's own path filter, which cannot read a table: each of its paths is in it.
        var patterns = Lines("when").Where(l => checks.Contains(l[1])).SelectMany(l => l[2..]).ToHashSet(StringComparer.Ordinal);
        var paths = Regex.Match(text, @"^  push:\n(?:    .*\n)*?    paths:\n(?<p>(?:      - .*\n)+)", RegexOptions.Multiline).Groups["p"].Value
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()[2..].Trim('"', '\'').Replace("**/", "", StringComparison.Ordinal).Replace("**", "*", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(paths);
        Assert.All(paths, p => Assert.Contains(p, patterns));
    }

    [Fact]
    public void HygieneAndTmanAffected_TakeTheRulesFromTheTable()
    {
        Assert.Contains("scripts/ci/checks-for.ps1 -RulesFilter", Read(".github/workflows/hygiene.yml"), StringComparison.Ordinal);
        var affected = Read("scripts/test-affected.ps1");
        Assert.Contains("ci/checks-for.ps1", affected, StringComparison.Ordinal);
        Assert.Contains("-RulesFilter", affected, StringComparison.Ordinal);
        // `hygiene` applies to every change: the workflows take an answer without it for an unreadable table and run everything.
        Assert.DoesNotContain(Lines("when"), l => l[1] == "hygiene");
    }

    /// <summary>A renamed script would leave its check behind. A build file at the root (global.json) counts from the day it is added.</summary>
    [Fact]
    public void EveryFileInAFolder_Exists() =>
        Assert.All(Lines("when").SelectMany(l => l[2..]).Where(p => p.Contains('/') && !p.Contains('*')),
            p => Assert.True(File.Exists(Path.Combine(s_root, p)), $"scripts/ci/checks.txt: no file {p}"));

    private static IEnumerable<string[]> Lines(string kind) => s_lines.Where(l => l[0] == kind);

    private static IEnumerable<string> PullRequestJobs()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(s_root, ".github", "workflows"), "*.yml"))
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            var jobs = Regex.Match(text, @"^jobs:\s*$", RegexOptions.Multiline);
            if (!jobs.Success || !Regex.IsMatch(text, @"^  pull_request:", RegexOptions.Multiline)) continue;
            foreach (Match job in Regex.Matches(text[jobs.Index..], @"^  (?<n>[A-Za-z0-9_-]+):\s*$", RegexOptions.Multiline))
                yield return $"{Path.GetFileName(file)}: {job.Groups["n"].Value}";
        }
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(s_root, path)).ReplaceLineEndings("\n");
}
