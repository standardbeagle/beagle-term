using System.Diagnostics;
using System.Security.Cryptography;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/history-apply-files-race.kdl: the real <see cref="GitHistoryApplyService"/> and <see cref="GitHistoryFileMove"/> on a
/// real repository, where a rebase removes gone.txt, changes edit.txt and brings in new.env, which .gitignore names.
///
/// Bindings: each step of Apply lets it run to its next pause point (<see cref="GitHistoryFileMove.After"/>) or to its answer;
/// dies ends it there with an exception, so nothing of its own runs on and its lock is let go. Every step with the next
/// server is one <see cref="GitHistoryFileMove.RecoverAsync"/>. userSaves writes new.env. The rest is plain git.
/// Observed from git and the disk alone, apart from Apply's own answer.
/// </summary>
sealed class HistoryApplyFilesRaceDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-draft-that-changes-files";
    private const string Mine = "MY TEXT\n";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(50);

    private readonly GitHistoryPreviewService _preview = new();
    private HistorySeen _seen = new("", "", 0);
    private string _index = "";
    private Task<HistoryApplied>? _apply;
    private string _server = "Up";
    private HistoryRecovery? _recovered;
    private string? _theirs;
    private bool _saved, _staged, _unlocked;

    private sealed record Stop(string Step, TaskCompletionSource Go);
    private Stop? _stop;
    private TaskCompletionSource<Stop> _next = NewNext();
    private static TaskCompletionSource<Stop> NewNext() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        if (_server == "Up") _stop?.Go.TrySetException(new ScenarioOver());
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
        Write(".gitignore", "new.env\n");
        Write("edit.txt", "old\n");
        Write("gone.txt", "old\n");
        Commit("base");
        Git("checkout", "-q", "-b", "feature");
        Write("one.txt", "one\n");
        Commit("one");
        Git("checkout", "-q", "main");
        Write("edit.txt", "new\n");
        Write("new.env", "new\n");
        File.Delete(At("gone.txt"));
        Git("add", "-f", "new.env");
        Commit("main moved on");
        Git("checkout", "-q", "feature");
        Write("extra.txt", "extra\n");
        _index = IndexHash();
        var shown = await _preview.PreviewAsync(directory, "main");
        if (shown.Refusal is { } refusal) return Reply.Fault($"no preview: {refusal}");
        _seen = new HistorySeen(shown.Head!, shown.OntoHash!, shown.Draft?.Version ?? 0);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "plan":
            case "planFindsOwn":
            case "planFindsCommit":
                var service = new GitHistoryApplyService(_preview, files: new GitHistoryFileMove(_preview) { After = ReachedAsync })
                {
                    WorksHere = true, ChangesFilesHere = true,
                };
                _apply = Task.Run(() => service.ApplyAsync(directory, "main", _seen));
                return await RunOnAsync();
            case "swap" or "swapUnlocked" or "swapLeavesTheirs" when _server == "Back":
            case "recoverNothing":
            case "recoverSome":
            case "recoverAll":
            case "recoverAsks":
            case "recoverAsksFirst":
            case "recoverAsksAll":
                _recovered = (await new GitHistoryFileMove(_preview).RecoverAsync(directory).WaitAsync(Bound)).Outcome;
                return Told(r.Action, _recovered == HistoryRecovery.FinishedIndexLeft);
            case "begin":
            case "beginFindsTheirs":
            case "stepped":
            case "stepFindsTheirs":
            case "stepMeetsOwn":
            case "check":
            case "checkFindsTheirs":
            case "move":
            case "moveRefused":
            case "swap":
            case "swapUnlocked":
            case "swapLeavesTheirs":
            case "returnNone":
            case "returnSome":
            case "returnAll":
                if (_stop is not { } at) return Reply.Fault("apply was not at a pause point");
                _stop = null;
                at.Go.SetResult();
                var ran = await RunOnAsync();
                return r.Action is "swap" or "swapUnlocked" or "swapLeavesTheirs" ? Told(r.Action, (await _apply!.WaitAsync(Bound)).IndexLeft) : ran;
            case "dies":
                if (_stop is not { } last) return Reply.Fault("apply was not at a pause point");
                last.Go.SetException(new ScenarioOver());
                await Task.WhenAny(_apply!).WaitAsync(Bound);
                if (_apply!.Exception?.InnerException is not ScenarioOver) return Reply.Fault("apply survived its server");
                _server = "Dead";
                return Reply.Done();
            case "starts":
                _server = "Back";
                return Reply.Done();
            case "otherCommits":
                var tip = Git("rev-parse", "feature");
                _theirs = Git("commit-tree", tip + "^{tree}", "-p", tip, "-m", "theirs");
                Git("update-ref", "refs/heads/feature", _theirs, tip);
                return Reply.Done();
            case "userSaves":
                Write("new.env", Mine);
                _saved = true;
                return Reply.Done();
            case "otherDeletesLock":
                File.Delete(At(".git/index.lock"));
                _unlocked = true;
                return Reply.Done();
            case "otherDeletesLockAndStages":
                File.Delete(At(".git/index.lock"));
                Git("add", "extra.txt");
                _staged = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>The model's note on swapLeavesTheirs: the user hears of it, and only then.</summary>
    private static Reply Told(string action, bool told) =>
        told == (action == "swapLeavesTheirs") ? Reply.Done() : Reply.Fault($"{action}: said {told} to an index that was left");

    private Task ReachedAsync(string step)
    {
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
                if (_recovered is { } recovered)
                    return Reply.Ok(recovered switch
                    {
                        HistoryRecovery.WentBack => "Refused", HistoryRecovery.Finished or HistoryRecovery.FinishedIndexLeft => "Applied", HistoryRecovery.Asks => "Asked", _ => $"Other({recovered})",
                    });
                if (_apply is null) return Reply.Ok("Ready");
                if (_stop is { } at) return Reply.Ok(char.ToUpperInvariant(at.Step[0]) + at.Step[1..]);
                return Reply.Ok((await _apply.WaitAsync(Bound)).Refusal is null ? "Applied" : "Refused");
            case "Branch":
                var tip = Git("rev-parse", "feature");
                var onNew = Run("merge-base", "--is-ancestor", "main", tip).Code == 0;
                if (_theirs is null) return Reply.Ok(tip == _seen.Head ? "AtOld" : onNew ? "AtNew" : $"Other({tip})");
                return Reply.Ok(tip != _theirs ? "OtherLost" : onNew ? "OtherOnNew" : "OtherOnTop");
            case "Files":
                var (gone, edit, added) = (Read("gone.txt"), Read("edit.txt"), Read("new.env"));
                var newIn = added == "new\n";
                return Reply.Ok(gone == "old\n" && edit == "old\n" && !newIn ? "Old" : gone is null && edit == "new\n" && newIn ? "New" : "Part");
            case "OwnText":
                return Reply.Ok(!_saved ? "Elsewhere" : Read("new.env") == Mine ? "InTheWay" : "Lost");
            case "Index":
                if (_staged) return Reply.Ok(Git("ls-files", "--", "extra.txt").Length > 0 ? "Theirs" : "TheirsLost");
                return Reply.Ok(IndexHash() == _index ? (_unlocked ? "Unlocked" : "Old")
                    : Run("diff-index", "--cached", "--quiet", "main", "--", "edit.txt", "gone.txt", "new.env").Code == 0 ? "New" : "Other");
            case "Restore":
                var kept = Git("for-each-ref", "--format=%(objectname)", GitHistoryApplyService.RestoreRefs);
                return Reply.Ok(kept.Length == 0 ? "None" : kept == _seen.Head ? "Kept" : $"Other({kept})");
            case "Server":
                return Reply.Ok(_server);
        }
        return Reply.Unsupported($"nothing to observe for {machine}");
    }

    private string At(string name) => Path.Combine(directory, name);
    private void Write(string name, string text) => File.WriteAllText(At(name), text);
    private string? Read(string name) => File.Exists(At(name)) ? File.ReadAllText(At(name)) : null;
    private string IndexHash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(At(".git/index"))));

    private void Commit(string name)
    {
        Git("add", "-A");
        Git("commit", "-q", "-m", name);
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
