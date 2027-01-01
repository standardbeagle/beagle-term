using System.Diagnostics;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-fetch.kdl against the real BacklogFetch on a repository's folder; git is this driver's: it writes its file and ends when told.
///
/// Bindings:
///   asked              BacklogFetch.FetchAsync
///   waitOver           the longest wait passes, then FetchAsync
///   userWants          BacklogFetch.TryAnew, then FetchAsync
///   reachedElsewhere   git's note of a fetch is written anew, then FetchAsync
///   answerDue          the clock goes on to the answer
///   arrived            git names its file and ends well
///   cutOff             git ends badly and leaves its file
///   wentQuiet          git's runner says that it ends it
///   stopped            git is gone, its file is still there
///   askedToo           FetchAsync, which must not start another git
/// Observed: BacklogFetch.PhaseOf, the files in objects/pack, and the most gits that ran at once.
/// </summary>
sealed class BacklogFetchDriver : IScenarioDriver
{
    public const string Fixture = "a-repository-behind-its-remote";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateTempSubdirectory("sw-fetch-").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-31T16:25:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly BacklogFetch _fetch;
    private readonly List<Task<FetchResult>> _asked = [];
    private readonly Lock _lock = new();
    private TaskCompletionSource<ProcessRunner.BoundedResult> _git = new();
    private Action _ending = () => { };
    private int _started, _running, _most, _hand;

    private string Packs => Path.Combine(_root, ".git", "objects", "pack");

    public BacklogFetchDriver() => _fetch = new(_time) { Download = DownloadAsync };

    public async Task<Reply?> StartAsync()
    {
        var made = await ProcessRunner.RunCappedAsync("git", ["init", "-q", "-b", "main", _root], CancellationToken.None, new() { Timeout = Bound, NullStandardInput = true });
        return made.ExitCode == 0 ? null : Reply.Fault("no repository could be made: " + made.Stderr);
    }

    private async Task<ProcessRunner.BoundedResult> DownloadAsync(string folder, IReadOnlyList<string> args, Action ending, CancellationToken ct)
    {
        Task<ProcessRunner.BoundedResult> ended;
        lock (_lock)
        {
            _git = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ended = _git.Task;
            _ending = ending;
            _most = Math.Max(_most, ++_running);
            File.WriteAllText(Path.Combine(Packs, $"tmp_pack_{++_started:000000}"), "what has come so far");
        }
        try { return await ended.WaitAsync(ct); }
        finally { lock (_lock) _running--; }
    }

    private static ProcessRunner.BoundedResult Ended(int exit, bool timedOut = false) => new("", "", exit, false, timedOut);

    /// <summary>Asks, and waits until git runs. Refused when the answer comes without one, or a git runs already.</summary>
    private async Task<Reply> AskAsync()
    {
        var before = Volatile.Read(ref _started);
        var runs = Volatile.Read(ref _running) > 0;
        var asked = _fetch.FetchAsync(_root, "main", CancellationToken.None);
        _asked.Add(asked);
        if (!await UntilAsync(() => runs || asked.IsCompleted || Volatile.Read(ref _started) > before)) return Reply.Fault("no git was started");
        return Volatile.Read(ref _started) > before ? Reply.Done() : Reply.Refused(runs ? "runs-already" : "waits", "no git was started");
    }

    private async Task<Reply> EndAsync(ProcessRunner.BoundedResult how)
    {
        _git.SetResult(how);
        return await UntilAsync(() => _fetch.PhaseOf(_root, "main") is FetchPhase.Idle or FetchPhase.BackedOff) ? Reply.Done() : Reply.Fault("the fetch did not end");
    }

    private static async Task<bool> UntilAsync(Func<bool> so)
    {
        for (var began = Stopwatch.GetTimestamp(); !so(); await Task.Delay(1))
            if (Stopwatch.GetElapsedTime(began) > Bound) return false;
        return true;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "asked":
                return await AskAsync();
            case "waitOver":
                _time.Advance(BacklogFetch.LongestWait);
                return await AskAsync();
            case "userWants":
                _fetch.TryAnew(_root);
                return await AskAsync();
            case "reachedElsewhere":
                var note = Path.Combine(_root, ".git", "FETCH_HEAD");
                File.WriteAllText(note, "");
                File.SetLastWriteTimeUtc(note, new DateTime(2026, 12, 31, 17, 0, 0, DateTimeKind.Utc).AddMinutes(_hand++));
                return await AskAsync();
            case "answerDue":
                _time.Advance(_fetch.Answer);
                return await _asked[^1].WaitAsync(Bound) == FetchResult.Late ? Reply.Done() : Reply.Fault("it was not told that the fetch goes on");
            case "arrived":
                foreach (var file in Directory.EnumerateFiles(Packs, "tmp_pack_*").ToList()) File.Delete(file);
                var ended = await EndAsync(Ended(0));
                // The next look that needs main comes later than it is asked for again.
                _time.Advance(BacklogFetch.Every);
                return ended;
            case "cutOff":
                return await EndAsync(Ended(128));
            case "wentQuiet":
                _ending();
                return Reply.Done();
            case "stopped":
                return await EndAsync(Ended(-1, timedOut: true));
            case "askedToo":
                var before = Volatile.Read(ref _started);
                var late = _fetch.PhaseOf(_root, "main") is FetchPhase.AnsweredLate or FetchPhase.BackedOff;
                var too = _fetch.FetchAsync(_root, "main", CancellationToken.None);
                _asked.Add(too);
                if (late) await too.WaitAsync(Bound);
                return Volatile.Read(ref _started) == before ? Reply.Done() : Reply.Fault("a second git was started");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Fetch" => _fetch.PhaseOf(_root, "main").ToString(),
        "File" => Directory.EnumerateFiles(Packs, "tmp_*").Any() ? "Written" : "None",
        "Second" => Volatile.Read(ref _most) > 1 ? "Running" : "None",
        _ => $"no observation for {machine}",
    }));

    public void Dispose()
    {
        _fetch.EndAll();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
