using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/history-apply-uncommitted.kdl: the real <see cref="GitHistoryApplyService"/> on a real repository, with a draft that
/// puts the changed file "mine" into the commit that made it, and one of the two changes in "half", all of it staged.
///
/// Bindings: stage runs Apply until the pause point <c>staged</c>, putOnTop to <c>on-top</c>, and the others to its answer. dies ends it at a
/// pause point with an exception, so none of its own tidying runs. Observed from git and the disk, apart from Apply's own answer
/// and what <see cref="GitHistoryApplyService.UnfinishedAsync"/> tells.
/// </summary>
sealed class HistoryApplyUncommittedDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-draft-with-a-changed-file";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(50);

    private readonly GitHistoryPreviewService _preview = new();
    private HistoryDraft _draft = HistoryDraft.None;
    private HistorySeen _seen = new("", "", 0);
    private Task<HistoryApplied>? _apply;
    private string? _onTop;
    private string? _theirs;
    private string _saved = "seen\n";
    private volatile bool _over;

    private sealed record Stop(string Step, TaskCompletionSource Go);
    private Stop? _stop;
    private TaskCompletionSource<Stop> _next = NewNext();
    private static TaskCompletionSource<Stop> NewNext() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string Mine => Path.Combine(directory, "mine");
    private string Half => Path.Combine(directory, "half");
    // Of the first change only, of both, and as the user saves it later.
    private const string Chosen = "one\n2\n3\n", Both = "one\n2\nthree\n", Later = "zero\n" + Both;
    private string _savedHalf = Both;

    public void Dispose()
    {
        _over = true;
        _stop?.Go.TrySetException(new ScenarioOver());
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
        File.WriteAllText(Half, "1\n2\n3\n");
        Git("add", "half");
        var mine = Commit("mine");
        File.WriteAllText(Mine, _saved);
        File.WriteAllText(Half, _savedHalf);
        Git("add", "half");
        var diff = (await _preview.OpenChangesAsync(directory, "half")).Diff;
        _draft = new HistoryDraft(1, 1, [new HistoryVersion("Put", new HistoryPlan([[mine]], [], Uncommitted: [new("mine", mine)], Chosen: [new("half", mine, [0], diff!)]))]);
        var shown = await _preview.PreviewAsync(directory, "main", draftOf: _ => _draft);
        if (shown.Refusal is { } refusal) return Reply.Fault($"no preview: {refusal}");
        _seen = new HistorySeen(shown.Head!, shown.OntoHash!, _draft.Version, Uncommitted: shown.Uncommitted);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "stage":
            case "stageRefused":
            case "stageRefusedSaved":
                var service = new GitHistoryApplyService(_preview) { After = ReachedAsync };
                _apply = Task.Run(() => service.ApplyAsync(directory, "main", _seen, _ => _draft));
                return await RunOnAsync();
            case "putOnTop":
            case "putOnTopRefused":
            case "go":
            case "goRefused":
            case "dies":
                if (_stop is not { } at) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                if (r.Action == "dies") at.Go.SetException(new ScenarioOver());
                else at.Go.SetResult();
                return await RunOnAsync();
            case "otherCommits":
            case "otherCommitsFirst":
            case "otherCommitsOurs":
                Git("commit", "-q", "--allow-empty", "-m", "theirs");
                _theirs = Git("rev-parse", "HEAD");
                return Reply.Done();
            case "save":
                File.WriteAllText(Mine, _saved = "saved again\n");
                File.WriteAllText(Half, _savedHalf = Later);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task ReachedAsync(string step, string tip)
    {
        if (step is not ("staged" or "on-top")) return Task.CompletedTask;
        _onTop = tip;
        if (_over) throw new ScenarioOver();
        var stop = new Stop(step, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _next.SetResult(stop);
        return stop.Go.Task;
    }

    /// <summary>Until Apply stands at its next pause point or has ended.</summary>
    private async Task<Reply> RunOnAsync()
    {
        var next = _next.Task;
        if (await Task.WhenAny(next, _apply!, Task.Delay(Bound)) is var first && first != next)
            return first == _apply ? Reply.Done() : Reply.Fault("apply neither went on nor ended");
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
                if (_stop is { } at) return Reply.Ok(at.Step == "staged" ? "Staged" : "OnTop");
                try
                {
                    var answer = await _apply.WaitAsync(Bound);
                    return Reply.Ok(answer.Refusal is null ? "Applied" : answer.StillOnTop is null ? "Refused"
                        : answer.StillOnTop == _onTop ? "RefusedTold" : $"Other({answer.StillOnTop})");
                }
                catch (ScenarioOver)
                {
                    return Reply.Ok("Died");
                }
            case "Branch":
                var tip = Git("rev-parse", "feature");
                bool On(string? commit) => commit is not null && Run("merge-base", "--is-ancestor", commit, tip).Code == 0;
                if (_theirs is not null) return Reply.Ok(!On(_theirs) ? "OtherLost" : On(_onTop) ? "OtherOnTop" : On(_seen.Head) ? "OtherOnOld" : "OtherOnNew");
                if (tip == _seen.Head) return Reply.Ok("AtOld");
                if (tip != _onTop) return Reply.Ok(On(_seen.Head) ? $"Other({tip})" : "AtNew");
                // Only when nobody is at work on it any more.
                var told = (await new GitHistoryApplyService(_preview).UnfinishedAsync(directory))?.OnTop;
                return Reply.Ok(told == (_stop is null ? tip : null) ? "OnTop" : $"OnTopTold({told})");
            case "Index":
                var text = Git("show", ":mine");
                var onOld = _theirs is not null && Run("merge-base", "--is-ancestor", _seen.Head, _theirs).Code == 0
                    && (_onTop is null || Run("merge-base", "--is-ancestor", _onTop, _theirs).Code != 0);
                var committed = Git("show", "HEAD:mine");
                // As far as the second file is not what this state of the first one goes with, it is told.
                var half = Git("show", ":half") + "\n";
                if (half != (text == "seen" ? Chosen : Both)) return Reply.Ok($"Half({text}, {half})");
                return Reply.Ok(onOld && committed == "seen" ? text == "seen" ? "InTheirs" : text == "mine" ? "Undoes" : $"Other({text})"
                    : text == "mine" ? "AsBefore" : text == "seen" ? "Taken" : $"Other({text})");
            case "Disk":
                return Reply.Ok(File.ReadAllText(Mine) != _saved || File.ReadAllText(Half) != _savedHalf ? "Lost" : _saved == "seen\n" ? "Seen" : "SavedAgain");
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
