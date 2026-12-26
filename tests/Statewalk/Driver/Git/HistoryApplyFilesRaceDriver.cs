using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/history-apply-files-race.kdl: the real <see cref="GitHistoryApplyService"/> and the real git checkout, where the new
/// base has two files that the branch does not have.
///
/// Bindings: prepare and the answers let Apply run to its next pause point or its answer. write runs until git has written the
/// first file and waits in a filter for the second one; gitFinishes lets that go on, gitKilled kills git there. dies ends Apply at a
/// pause point with an exception, so none of its own tidying runs. otherCommits makes a commit without the index, which git holds.
/// Observed from git and the disk, apart from Apply's own answer and what <see cref="GitHistoryApplyService.UnfinishedAsync"/> tells.
/// </summary>
sealed class HistoryApplyFilesRaceDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-draft-that-changes-files";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(50);

    private readonly GitHistoryPreviewService _preview = new();
    private HistoryDraft _draft = HistoryDraft.None;
    private HistorySeen _seen = new("", "", 0);
    private Task<HistoryApplied>? _apply;
    private string? _newTip;
    private string? _theirs;
    private bool _writing;
    private volatile bool _over;
    /// <summary>Holds git's process id once the filter waits, and the file it waits for.</summary>
    private string Waiting => Path.Combine(directory, ".git", "statewalk-waiting");
    private string GoOn => Path.Combine(directory, ".git", "statewalk-go-on");

    private sealed record Stop(string Step, TaskCompletionSource Go);
    private Stop? _stop;
    private TaskCompletionSource<Stop> _next = NewNext();
    private static TaskCompletionSource<Stop> NewNext() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        _over = true;
        _stop?.Go.TrySetException(new ScenarioOver());
        if (Directory.Exists(directory)) File.WriteAllText(GoOn, "");
        try { _apply?.Wait(Bound); } catch (AggregateException) { }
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
        var mine = Commit("mine");
        Git("checkout", "-q", "main");
        Commit("n1", "n2.slow");
        Git("checkout", "-q", "feature");
        File.WriteAllText(Path.Combine(directory, ".git", "info", "attributes"), "*.slow filter=slow\n");
        Git("config", "filter.slow.smudge",
            "echo $PPID > .git/statewalk-pid; mv .git/statewalk-pid .git/statewalk-waiting; while [ ! -e .git/statewalk-go-on ]; do sleep 0.02; done; cat");
        _draft = new HistoryDraft(1, 1, [new HistoryVersion("As it is", new HistoryPlan([[mine]], []))]);
        var shown = await _preview.PreviewAsync(directory, "main", draftOf: _ => _draft);
        if (shown.Refusal is { } refusal) return Reply.Fault($"no preview: {refusal}");
        _seen = new HistorySeen(shown.Head!, shown.OntoHash!, _draft.Version);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "prepare":
                var service = new GitHistoryApplyService(_preview) { WorksHere = true, After = ReachedAsync };
                _apply = Task.Run(() => service.ApplyAsync(directory, "main", _seen, _ => _draft));
                return await RunOnAsync();
            case "write":
            case "writeRefused":
            case "answer":
            case "answerNaming":
            case "answerHalfway":
                if (_stop is not { } at) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                at.Go.SetResult();
                return await RunOnAsync();
            case "gitFinishes":
            case "gitFinishesOver":
            case "gitKilled":
                if (!_writing) return Reply.Fault("git was not writing");
                if (r.Action == "gitKilled")
                {
                    using var git = Process.GetProcessById(int.Parse(File.ReadAllText(Waiting)));
                    git.Kill();
                }
                _writing = false;
                File.WriteAllText(GoOn, "");
                return await RunOnAsync();
            case "dies":
                if (_stop is not { } last) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                last.Go.SetException(new ScenarioOver());
                return await RunOnAsync();
            case "otherCommits":
                _theirs = Git("commit-tree", "-p", "feature", "-m", "theirs", "feature^{tree}");
                Git("update-ref", "refs/heads/feature", _theirs);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task ReachedAsync(string step, string tip)
    {
        _newTip = tip;
        if (step is not ("saved" or "changed")) return Task.CompletedTask;
        if (_over) throw new ScenarioOver();
        var stop = new Stop(step, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _next.SetResult(stop);
        return stop.Go.Task;
    }

    /// <summary>Until Apply stands at its next pause point, git waits in the filter, or Apply has ended.</summary>
    private async Task<Reply> RunOnAsync()
    {
        var next = _next.Task;
        for (var since = Stopwatch.StartNew(); !next.IsCompleted && !_apply!.IsCompleted; await Task.Delay(10))
        {
            if (since.Elapsed > Bound) return Reply.Fault("apply neither went on nor ended");
            if (File.Exists(GoOn) || !File.Exists(Waiting)) continue;
            _writing = true;
            return Reply.Done();
        }
        if (!next.IsCompleted) return Reply.Done();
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
                if (_writing) return Reply.Ok("Writing");
                if (_stop is { } at) return Reply.Ok(at.Step == "saved" ? "Saved" : "GitEnded");
                try
                {
                    return Reply.Ok((await _apply.WaitAsync(Bound)).Refusal switch
                    {
                        null => "Applied", HistoryApplyRefusal.StoppedHalfway => "Halfway", _ => "Refused",
                    });
                }
                catch (ScenarioOver)
                {
                    return Reply.Ok("Died");
                }
            case "Branch":
                var tip = Git("rev-parse", "feature");
                var onNew = _newTip is not null && Run("merge-base", "--is-ancestor", _newTip, tip).Code == 0;
                if (_theirs is null) return Reply.Ok(tip == _seen.Head ? "AtOld" : onNew ? "AtNew" : $"Other({tip})");
                if (onNew && Run("merge-base", "--is-ancestor", _theirs, tip).Code != 0)
                    return Reply.Ok(_apply is { IsCompletedSuccessfully: true } && (await _apply).LeftOut == _theirs ? "OtherNamed" : "OtherLost");
                return Reply.Ok(onNew ? "OtherOnNew" : "OtherOnTop");
            case "Restore":
                var kept = Git("for-each-ref", "--format=%(objectname)", GitHistoryApplyService.RestoreRefs);
                return Reply.Ok(kept.Length == 0 ? "None" : kept == _seen.Head ? "Kept" : $"Other({kept})");
            case "Files":
                var there = (File.Exists(Path.Combine(directory, "n1")), File.Exists(Path.Combine(directory, "n2.slow")));
                if (there != (true, false)) return Reply.Ok(there == (false, false) ? "Old" : there == (true, true) ? "New" : "Other");
                if (_writing || _stop is not null) return Reply.Ok("Mixed");
                var told = await new GitHistoryApplyService(_preview) { WorksHere = true }.UnfinishedAsync(directory);
                return Reply.Ok(told?.Files is ["n1"] ? "Mixed" : "MixedUntold");
        }
        return Reply.Unsupported($"nothing to observe for {machine}");
    }

    private string Commit(params string[] names)
    {
        foreach (var name in names) File.WriteAllText(Path.Combine(directory, name), name + "\n");
        Git(["add", "--", .. names]);
        Git("commit", "-q", "-m", names[0]);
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
