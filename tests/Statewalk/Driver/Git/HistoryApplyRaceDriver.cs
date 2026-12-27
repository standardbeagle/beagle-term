using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/history-apply-race.kdl: the real <see cref="GitHistoryApplyService"/> on a real repository, where a draft folds
/// the second of two commits into the first. The branch "stacked" is on the first, and moves along.
///
/// Bindings: each step of Apply lets it run to its next pause point (<see cref="GitHistoryApplyService.After"/>) or to its
/// answer; dies ends it there with an exception, so none of its own tidying runs. otherCommits, otherCommitsThere and gc are plain git.
/// tidy = the same service two days later, looking for what a dead Apply left.
/// Observed from git alone, apart from Apply's own answer.
/// </summary>
sealed class HistoryApplyRaceDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-draft-with-the-same-files";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(50);

    private readonly GitHistoryPreviewService _preview = new();
    private HistoryDraft _draft = HistoryDraft.None;
    private HistorySeen _seen = new("", "", 0);
    private Task<HistoryApplied>? _apply;
    private string? _newTip;
    private string? _theirs;
    private string? _theirsThere;
    private string _first = "";

    private sealed record Stop(string Step, TaskCompletionSource Go);
    private Stop? _stop;
    private TaskCompletionSource<Stop> _next = NewNext();
    private static TaskCompletionSource<Stop> NewNext() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        _stop?.Go.TrySetException(new ScenarioOver());
        // git writes loose objects read-only.
        foreach (var file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories) : [])
            File.SetAttributes(file, FileAttributes.Normal);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(directory);
        Git("init", "-q", "-b", "main");
        foreach (var (key, value) in new[]
        {
            ("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("core.hooksPath", ".git/hooks"), ("gc.auto", "0"),
        }) Git("config", key, value);
        Commit("base");
        Git("checkout", "-q", "-b", "feature");
        var first = _first = Commit("one");
        Git("branch", "stacked");
        var second = Commit("two");
        _draft = new HistoryDraft(1, 1, [new HistoryVersion("Fold", new HistoryPlan([[first, second]], []))]);
        var shown = await _preview.PreviewAsync(directory, "main", draftOf: _ => _draft);
        if (shown.Refusal is { } refusal) return Reply.Fault($"no preview: {refusal}");
        _seen = new HistorySeen(shown.Head!, shown.OntoHash!, _draft.Version);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "store":
            case "storeRefused":
            case "storeRefusedStacked":
                var service = new GitHistoryApplyService(_preview) { WorksHere = true, After = ReachedAsync };
                _apply = Task.Run(() => service.ApplyAsync(directory, "main", _seen, _ => _draft, stack: [new("stacked", _first)]));
                return await RunOnAsync();
            case "hold":
            case "holdRefused":
            case "save":
            case "move":
            case "moveRefusedBranch":
            case "moveRefusedStacked":
            case "moveRefusedTidied":
                if (_stop is not { } at) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                at.Go.SetResult();
                return await RunOnAsync();
            case "dies":
                if (_stop is not { } last) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                last.Go.SetException(new ScenarioOver());
                return await RunOnAsync();
            case "otherCommits":
                _theirs = Commit("theirs");
                return Reply.Done();
            case "otherCommitsThere":
                _theirsThere = Git("commit-tree", "-p", "stacked", "-m", "theirs there", "stacked^{tree}");
                Git("update-ref", "refs/heads/stacked", _theirsThere);
                return Reply.Done();
            case "gc":
                Git("gc", "-q", "--prune=now");
                return Reply.Done();
            case "tidy":
                await new GitHistoryApplyService(_preview, new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(2)))
                    .RemoveLeftBehind(directory, CancellationToken.None);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task ReachedAsync(string step, string tip)
    {
        _newTip = tip;
        var stop = new Stop(step, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _next.SetResult(stop);
        return stop.Go.Task;
    }

    /// <summary>Until Apply stands at its next pause point or has ended.</summary>
    private async Task<Reply> RunOnAsync()
    {
        var next = _next.Task;
        if (await Task.WhenAny(next, _apply!).WaitAsync(Bound) != next) return Reply.Done();
        _stop = await next;
        _next = NewNext();
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Apply":
                if (_apply is null) return Reply.Ok("Ready");
                if (_stop is { } at) return Reply.Ok(char.ToUpperInvariant(at.Step[0]) + at.Step[1..]);
                try
                {
                    return Reply.Ok((await _apply.WaitAsync(Bound)).Refusal is null ? "Applied" : "Refused");
                }
                catch (ScenarioOver)
                {
                    return Reply.Ok("Died");
                }
            case "Branch":
                return Reply.Ok(Where("feature", _seen.Head, _theirs));
            case "Stacked":
                return Reply.Ok(Where("stacked", _first, _theirsThere));
            case "Restore":
                var kept = Git("for-each-ref", "--format=%(objectname) %(refname:lstrip=-1)", GitHistoryApplyService.RestoreRefs);
                return Reply.Ok(kept.Length == 0 ? "None" : kept == $"{_seen.Head} feature\n{_first} stacked" ? "Kept" : $"Other({kept})");
            case "Commits":
                if (_newTip is null) return Reply.Ok("Private");
                if (!Exists(_newTip)) return Reply.Ok("Gone");
                return Reply.Ok(Git("for-each-ref", "--contains", _newTip).Length == 0 ? "Loose" : "Named");
        }
        return Reply.Unsupported($"nothing to observe for {machine}");
    }

    /// <summary>Both branches go to the one new commit.</summary>
    private string Where(string branch, string old, string? theirs)
    {
        var tip = Git("rev-parse", branch);
        var onNew = _newTip is not null && Exists(_newTip) && Run("merge-base", "--is-ancestor", _newTip, tip).Code == 0;
        if (theirs is null) return tip == old ? "AtOld" : onNew ? "AtNew" : $"Other({tip})";
        return tip != theirs ? "OtherLost" : onNew ? "OtherOnNew" : "OtherOnTop";
    }

    private bool Exists(string hash) => Run("cat-file", "-e", hash).Code == 0;

    private string Commit(string name)
    {
        File.WriteAllText(Path.Combine(directory, name), name + "\n");
        Git("add", "--", name);
        Git("commit", "-q", "-m", name);
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var (code, output) = Run(args);
        return code == 0 ? output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {output}");
    }

    private (int Code, string Output) Run(params string[] args)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }

    /// <summary>How a killed server looks from inside Apply: the next step never comes, and nothing is tidied.</summary>
    private sealed class ScenarioOver : Exception;
}
