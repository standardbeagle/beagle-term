using System.Globalization;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// When work on a branch without a pull request began: its first commit that is not on the default branch, from the
/// repository on this host, as GitHub gives it for the others. Nothing is fetched.
/// <para>
/// An ask is answered from what was read before and never waits for a disk. What is new or old is read behind it, first
/// come first served, so that no branch keeps another out; what a read found is kept, whoever asked for it.
/// </para>
/// </summary>
internal sealed class BranchStarts(TimeProvider? time = null) : IAsyncDisposable
{
    /// <summary>A first commit seldom changes, by a rebase or an amend.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    /// <summary>A repository that has not answered by then (a network drive that hangs) says nothing, and is left alone until it does.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(10);
    internal const int MaxReads = 4;
    internal const int MaxKept = 1024;

    /// <param name="Root">A working tree of the repository.</param>
    /// <param name="After">Only commits made later count, epoch ms: when the branch's name was last merged.</param>
    internal readonly record struct Branch(string Root, string Name, string Default, long? After = null);

    /// <param name="At">The first commit, epoch ms; null where it is not known or there is none.</param>
    /// <param name="Known">Git said so: without <paramref name="At"/> the branch has no such commit.</param>
    internal readonly record struct Start(long? At, bool Known)
    {
        /// <summary>It is in line or being read, so a later ask may know more.</summary>
        public bool Coming { get; init; }
        /// <summary>No read of it has ended yet.</summary>
        public bool Unread { get; init; }
    }

    private sealed class Kept
    {
        public Start Last;
        public DateTimeOffset? ReadAt;
        public long Asked;
        public bool Coming;
    }

    internal Func<Branch, CancellationToken, Task<Start>> Read { get; init; } = GitAsync;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<Branch, Kept> _kept = [];
    private readonly Queue<Branch> _line = new();
    private readonly List<Task> _readers = [];
    private int _reading;
    /// <summary>By working tree, a read that was given up and still holds a thread.</summary>
    private readonly Dictionary<string, Task> _hung = new(StringComparer.Ordinal);
    private long _asks;
    private bool _stopped;

    /// <summary>What is known of these branches now. Those that are due are read after it.</summary>
    public IReadOnlyDictionary<Branch, Start> Of(IEnumerable<Branch> branches)
    {
        var now = _time.GetUtcNow();
        var starts = new Dictionary<Branch, Start>();
        lock (_gate)
        {
            _asks++;
            var asked = new List<(Branch Branch, Kept Kept)>();
            foreach (var branch in branches.Distinct())
            {
                if (!_kept.TryGetValue(branch, out var kept)) _kept[branch] = kept = new Kept();
                kept.Asked = _asks;
                asked.Add((branch, kept));
            }
            // A read dated ahead was made before the clock was set back: how old it is, is not known.
            foreach (var (branch, kept) in asked.Where(a => !_stopped && !a.Kept.Coming && !(a.Kept.ReadAt is { } at && at <= now && now - at < Fresh))
                .OrderBy(a => a.Kept.ReadAt ?? DateTimeOffset.MinValue))
            {
                kept.Coming = true;
                _line.Enqueue(branch);
            }
            foreach (var (branch, kept) in asked) starts[branch] = kept.Last with { Coming = kept.Coming, Unread = kept.ReadAt is null };
            Trim();
            _readers.RemoveAll(r => r.IsCompleted);
            for (var free = Math.Min(MaxReads - _reading, _line.Count); free > 0; free--)
            {
                _reading++;
                _readers.Add(Task.Run(ReadLineAsync));
            }
        }
        return starts;
    }

    /// <summary>Done when the readers that run now have worked off the line.</summary>
    internal Task Idle { get { lock (_gate) return Task.WhenAll(_readers); } }

    /// <summary>Under the lock. Those not asked about for the longest go first; what this ask is about, and what is still to be read, stays.</summary>
    private void Trim()
    {
        if (_kept.Count <= MaxKept) return;
        foreach (var (branch, _) in _kept.Where(k => !k.Value.Coming && k.Value.Asked < _asks).OrderBy(k => k.Value.Asked).Take(_kept.Count - MaxKept).ToList())
            _kept.Remove(branch);
    }

    private async Task ReadLineAsync()
    {
        while (true)
        {
            Branch branch;
            lock (_gate)
            {
                if (_stopped || !_line.TryDequeue(out branch))
                {
                    _reading--;
                    return;
                }
            }
            var found = await ReadAsync(branch).ConfigureAwait(false);
            lock (_gate)
            {
                var kept = _kept[branch];
                kept.Coming = false;
                if (_stopped) continue;
                kept.ReadAt = _time.GetUtcNow();
                // A read that failed says nothing against what an earlier one found.
                if (found.Known) kept.Last = found;
            }
        }
    }

    private async Task<Start> ReadAsync(Branch branch)
    {
        lock (_gate)
            if (_hung.TryGetValue(branch.Root, out var hung))
            {
                if (!hung.IsCompleted) return default;
                _hung.Remove(branch.Root);
            }
        using var limit = new CancellationTokenSource(ReadLimit, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, limit.Token);
        var ct = either.Token;
        // A program does not even start in a folder that hangs, so the wait is given up from outside.
        var read = Task.Run(() => Read(branch, ct), CancellationToken.None);
        try { return await read.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = read.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            lock (_gate) _hung[branch.Root] = read;
        }
        catch (Exception ex) { ServerLog.Log($"project work: a branch's first commit was not read ({ex.GetType().Name})"); }
        return default;
    }

    private static async Task<Start> GitAsync(Branch branch, CancellationToken ct)
    {
        if (!Directory.Exists(branch.Root)) return default;
        // Full names: a branch called like an option or a tag is still that branch. A merge only brings in what others did.
        var result = await new BeagleTerm.PowerShell.Git.GitService()
            .RunGitAsync(["log", "--reverse", "--no-merges", "--format=%ct", $"refs/remotes/origin/{branch.Default}..refs/heads/{branch.Name}", "--"], branch.Root, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? new Start(First(result.Stdout, branch.After), Known: true) : default;
    }

    /// <summary>The first line's time, or that of the first one later than <paramref name="after"/>. Pure.</summary>
    internal static long? First(string stdout, long? after = null)
    {
        foreach (var line in stdout.AsSpan().EnumerateLines())
            if (long.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && (after is not { } from || seconds * 1000 > from))
                return seconds * 1000;
        return null;
    }

    /// <summary>Drops the line and returns when no reader runs. A read that hangs, nobody waits for.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _line.Clear();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await Idle.ConfigureAwait(false);
    }
}
