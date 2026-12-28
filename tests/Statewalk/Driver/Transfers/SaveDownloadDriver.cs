using System.Text;
using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/save-download.kdl: two real <see cref="LocalFileSaver.SaveAsync"/> calls for one name in one folder.
///
/// Bindings: each save stops before its rename and before its wait, which <see cref="FinishedDownload.Steps"/> hands to the
/// driver. rename and renameTaken let the real rename run (and the next one, should the name be taken); refused answers as Windows
/// does for a file another program holds; giveUp and giveUpInPlace refuse all that follow. Observed: which file in the folder
/// holds this download's bytes, and that the save told the caller of that file.
/// </summary>
sealed class SaveDownloadDriver : IScenarioDriver
{
    public const string Fixture = "two-downloads-of-one-name";
    private const string Name = "report.txt";

    private readonly string _folder;
    private readonly Dictionary<string, Save> _saves = [];

    public SaveDownloadDriver(string folder) => _folder = Directory.CreateDirectory(folder).FullName;

    public void Dispose()
    {
        foreach (var save in _saves.Values) save.Cancel.Cancel();
    }

    public async Task<Reply?> StartAsync()
    {
        foreach (var who in new[] { "one", "other" })
        {
            var save = _saves[who] = new Save();
            save.Done = Task.Run(() => SaveAsync(who, Name, save.Steps, save.Cancel.Token));
        }
        return await Waits.UntilAsync(() => _saves.Values.All(s => s.At == Stop.Rename)) ? null : Reply.Fault("the downloads never got to the rename");
    }

    private async Task<string> SaveAsync(string bytes, string name, FinishedDownload.Steps? steps, CancellationToken ct)
    {
        var content = Encoding.UTF8.GetBytes(bytes);
        var source = await HostFileStream.OpenAsync((_, _, _) => Task.FromResult(
            new HostFileSlice { Content = content, TotalSize = content.Length, Version = "v1" }), 1000, CancellationToken.None);
        return await LocalFileSaver.SaveAsync(source, _folder, name, new DiskRoom(_folder, () => long.MaxValue / 4), null, ct, steps);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var save = _saves[r.Instance!];
        switch (r.Action)
        {
            case "rename":
            case "renameTaken":
                return await GoAsync(save, Answer.Allow, Stop.Done);
            case "refused":
                return await GoAsync(save, Answer.Refuse, Stop.Wait);
            case "tryAgain":
                return await GoAsync(save, Answer.Allow, Stop.Rename);
            case "giveUp":
                return await GoAsync(save, Answer.RefuseTheName, Stop.Done);
            case "giveUpInPlace":
                return await GoAsync(save, Answer.RefuseAll, Stop.Done);
            case "cancel":
                save.Cancel.Cancel();
                return await ReachedAsync(save, Stop.Done);
            case "laterDownload":
                // Only the kept one: a download that is still going writes to its own.
                Age(Directory.EnumerateFiles(_folder, LocalFileSaver.PartPrefix + "*").Single(f => File.ReadAllText(f) == r.Instance));
                await SaveAsync("later", "later.txt", null, CancellationToken.None);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>A kept part file is read-only, and its time cannot be set while it is: the mark is put back as it was.</summary>
    private static void Age(string part)
    {
        var marks = File.GetAttributes(part);
        File.SetAttributes(part, marks & ~FileAttributes.ReadOnly);
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow - TimeSpan.FromDays(3));
        File.SetAttributes(part, marks);
    }

    private static async Task<Reply> GoAsync(Save save, Answer answer, Stop next)
        => save.Go(answer) ? await ReachedAsync(save, next) : Reply.Fault("the download was not waiting for this");

    private static async Task<Reply> ReachedAsync(Save save, Stop next)
        => await Waits.UntilAsync(() => save.At == next) ? Reply.Done() : Reply.Fault($"the download is at {save.At}, not at {next}");

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var save = _saves[instance];
        var file = Directory.EnumerateFiles(_folder).SingleOrDefault(f => File.ReadAllText(f) == instance);
        return Task.FromResult(Reply.Ok(save.At switch
        {
            Stop.Rename => file is null ? "Lost" : "Renaming",
            Stop.Wait => file is null ? "Lost" : "Held",
            Stop.Done when file is null => save.Done.IsCanceled ? "Cancelled" : "Lost",
            Stop.Done => Told(save, file!),
            _ => "Running",
        }));
    }

    private static string Told(Save save, string file)
    {
        if (save.Done.IsCompletedSuccessfully)
            return save.Done.Result != file ? $"Told({save.Done.Result})" : Path.GetFileName(file) switch
            {
                Name => "First",
                "report (1).txt" => "Second",
                var other => $"Named({other})",
            };
        if (save.Done.Exception?.InnerException is not FileDownloadException { Reason: FileDownloadFailure.Kept } kept
            || !kept.Message.EndsWith(file, StringComparison.Ordinal))
            return $"Failed({save.Done.Exception?.InnerException?.GetType().Name ?? "cancelled"})";
        return Path.GetFileName(file).StartsWith(LocalFileSaver.PartPrefix, StringComparison.Ordinal) ? "KeptInPlace" : "Kept";
    }

    private enum Stop { Running, Rename, Wait, Done }

    private enum Answer { Allow, Refuse, RefuseTheName, RefuseAll }

    /// <summary>One download, which stops before each rename and each wait until the scenario says how it goes on.</summary>
    private sealed class Save
    {
        private readonly object _gate = new();
        private TaskCompletionSource<Answer>? _parked;
        private volatile Stop _at = Stop.Running;
        private Answer _last = Answer.Refuse;

        public Save() => Steps = new FinishedDownload.Steps(Move, WaitAsync);

        public FinishedDownload.Steps Steps { get; }
        public CancellationTokenSource Cancel { get; } = new();
        public Task<string> Done { get; set; } = null!;
        public Stop At => Done is { IsCompleted: true } ? Stop.Done : _at;

        public bool Go(Answer answer)
        {
            lock (_gate)
            {
                if (_parked is not { } parked) return false;
                _parked = null;
                _last = answer;
                _at = Stop.Running;
                return parked.TrySetResult(answer);
            }
        }

        private Task<Answer> Park(Stop at)
        {
            lock (_gate)
            {
                _parked = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
                _at = at;
                return _parked.Task;
            }
        }

        /// <summary>Whether what follows is settled: only a refusal, or the end of a wait, brings the next stop.</summary>
        private bool _settled;

        private void Move(string from, string to)
        {
            if (!_settled)
            {
                var answer = Park(Stop.Rename).WaitAsync(Cancel.Token).GetAwaiter().GetResult();
                if (answer == Answer.Refuse) throw new UnauthorizedAccessException("held by another program");
                _settled = true;
            }
            var refuse = _last == Answer.RefuseAll || (_last == Answer.RefuseTheName && !to.Contains("(downloaded ", StringComparison.Ordinal));
            if (refuse) throw new UnauthorizedAccessException("held by another program");
            FinishedDownload.Steps.ForFile.Move(from, to);
        }

        private async Task WaitAsync(TimeSpan time, CancellationToken ct)
        {
            if (_settled) return;
            var answer = await Park(Stop.Wait).WaitAsync(ct);
            _settled = answer is Answer.RefuseTheName or Answer.RefuseAll;
        }
    }
}
