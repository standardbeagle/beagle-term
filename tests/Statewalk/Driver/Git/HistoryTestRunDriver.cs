using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.HistoryTests;
using BeagleTerm.Utilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/history-test-run.kdl: the real <see cref="HistoryTestRuns"/> with a real folder and git, on a host whose one command starts and ends
/// when the model says so.
///
/// Bindings: start until the host is asked for the command; begins and beginsLate let it start; exits, ends and passesAnyway end it. Each
/// waits until the run is where the model expects it, or for as long as <see cref="Bound"/>; what is there then is observed.
/// </summary>
sealed class HistoryTestRunDriver(string directory) : IScenarioDriver, IHistoryTestHost
{
    public const string Fixture = "a-draft-to-test";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(50);
    private static readonly HistoryTestCommand Command = new("test");

    private readonly TaskCompletionSource _begin = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(int?, string?)> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _asked, _told, _tidiedDuring;
    private HistoryTestRuns _runs = null!;
    private string _tree = "";
    private Task? _stopping;
    private string Repository => Path.Combine(directory, "repo");
    private string Place => Path.Combine(directory, "runs");

    public async Task<string> StartAsync(string command, string folder, string title, CancellationToken ct)
    {
        _asked = true;
        await _begin.Task;
        return "the-command";
    }

    public Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct) => _end.Task;

    public Task<bool> StopAsync(string processId)
    {
        _told = true;
        return Task.FromResult(true);
    }

    public void Dispose()
    {
        _begin.TrySetResult();
        _end.TrySetResult((143, null));
        try { if (_runs?.RunOf(Repository, "feature") is not null) _runs.LoopForTest(Repository, "feature").Wait(Bound); } catch (AggregateException) { }
        GitHistoryTestFolder.Delete(directory);
    }

    public Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(Repository);
        Git("init", "-q", "-b", "main");
        foreach (var (key, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("gc.auto", "0") })
            Git("config", key, value);
        Git("commit", "-q", "--allow-empty", "-m", "base");
        Git("checkout", "-q", "-b", "feature");
        File.WriteAllText(Path.Combine(Repository, "file"), "text\n");
        Git("add", "file");
        Git("commit", "-q", "-m", "one");
        _tree = Git("rev-parse", "HEAD^{tree}");
        _runs = new HistoryTestRuns(Place, this, freeBytes: _ => long.MaxValue);
        return Task.FromResult<Reply?>(null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "start":
                var hash = Git("rev-parse", "HEAD");
                // With a new message the commit is a new one, with the same files.
                var plan = new HistoryPlan([[hash]], [], [new(hash, "one, said better")]);
                if (!_runs.Start(Repository, "feature", new("base", 1), Command, again: false, async (folder, ct) =>
                    {
                        IReadOnlyList<HistoryTestCommit>? commits = null;
                        await new GitHistoryPreviewService().PreviewAsync(Repository, "main", _ => new HistoryDraft(1, 1, [new HistoryVersion("Reword", plan)]),
                            async (_, result) => commits = await folder.PrepareAsync(Repository, result, ct), ct);
                        return commits;
                    })) return Reply.Fault("the run did not start");
                break;
            case "begins": case "beginsLate": _begin.SetResult(); break;
            case "exits": case "passesAnyway": _end.SetResult((0, "passed")); break;
            case "ends": _end.SetResult((143, null)); break;
            case "stop": case "stopEarly": _stopping = _runs.StopAsync(Repository, "feature"); await _stopping.WaitAsync(Bound); break;
            case "tidyDuring": await _runs.Tidy(Repository, "feature"); _tidiedDuring = true; return Reply.Done();
            case "tidy": await _runs.Tidy(Repository, "feature"); return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        var expected = r.Expect?.FirstOrDefault(e => e.Machine == "Run")?.To;
        for (var since = Stopwatch.StartNew(); expected is not null && Run() != expected && since.Elapsed < Bound;) await Task.Delay(5);
        return Reply.Done();
    }

    private string _last = "Idle";

    private string Run()
    {
        // Tidied away with its folder, a run is not told any more; it stays what it was.
        if (_runs.RunOf(Repository, "feature") is not { } run) return _last;
        return _last = run.Phase switch
        {
            HistoryTestPhase.Preparing => "Preparing",
            HistoryTestPhase.Running => run.ProcessId is not null ? "Testing" : _asked && !_begin.Task.IsCompleted ? "Starting" : "Between",
            // Told is set last, after the process is known.
            HistoryTestPhase.Stopping => run.ProcessId is null ? _begin.Task.IsCompleted ? "Between" : "StoppingEarly" : _told ? "Stopping" : "NotTold",
            _ => run.Problem switch { null => "Done", HistoryTestProblem.Stopped => "Stopped", var other => $"Other({other})" },
        };
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Run" => Reply.Ok(Run()),
        "Command" => Reply.Ok(_end.Task.IsCompleted ? "Ended" : !_begin.Task.IsCompleted ? "None" : _told ? "Told" : "Alive"),
        "Result" => Reply.Ok(_runs.Results(Repository, Command, [_tree]).Count == 0 ? "None" : "Kept"),
        "Folder" => Reply.Ok(Directory.Exists(Place) && Directory.GetDirectories(Place).SelectMany(Directory.GetDirectories).Any()
            ? _tidiedDuring ? "Spared" : "There" : _last == "Idle" ? "There" : "Gone"),
        _ => Reply.Unsupported($"nothing to observe for {machine}"),
    });

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = Repository, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error.GetAwaiter().GetResult()}");
    }
}
