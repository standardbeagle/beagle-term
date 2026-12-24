using System.Collections.Concurrent;
using System.Globalization;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// When work on a branch without a pull request began: its first commit that is not on the default branch, from the
/// repository on this host, as GitHub gives it for the others. Nothing is fetched.
/// </summary>
internal sealed class BranchStarts(TimeProvider? time = null)
{
    /// <summary>A first commit seldom changes, by a rebase or an amend.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    /// <summary>For all branches of an answer together: one that is not read by then has no known start in it, and is read at a later ask.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(1);
    internal const int MaxReads = 4;
    internal const int MaxKept = 1024;

    /// <param name="Root">A working tree of the repository.</param>
    internal readonly record struct Branch(string Root, string Name, string Default);

    /// <summary>The branch's first commit, epoch ms; null where it has none of its own or git cannot say.</summary>
    internal Func<Branch, CancellationToken, Task<long?>> Read { get; init; } = GitAsync;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Branch, (long? At, DateTimeOffset ReadAt)> _known = new();

    public async Task<IReadOnlyDictionary<Branch, long>> OfAsync(IEnumerable<Branch> branches, CancellationToken ct)
    {
        var asked = branches.Distinct().ToList();
        var now = _time.GetUtcNow();
        var due = asked.Where(b => !_known.TryGetValue(b, out var k) || now - k.ReadAt >= Fresh).ToList();
        if (due.Count > 0)
        {
            using var budget = new CancellationTokenSource(Budget, _time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
            if (_known.Count + due.Count > MaxKept) _known.Clear();
            try
            {
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = MaxReads, CancellationToken = either.Token }, async (branch, stop) =>
                {
                    long? at = null;
                    try { at = await Read(branch, stop).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"project work: a branch's first commit was not read ({ex.GetType().Name})"); }
                    _known[branch] = (at, now);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        var starts = new Dictionary<Branch, long>();
        foreach (var branch in asked)
            if (_known.TryGetValue(branch, out var known) && known.At is { } at) starts[branch] = at;
        return starts;
    }

    private static async Task<long?> GitAsync(Branch branch, CancellationToken ct)
    {
        if (!Directory.Exists(branch.Root)) return null;
        // Full names: a branch called like an option or a tag is still that branch.
        var result = await new BeagleTerm.PowerShell.Git.GitService()
            .RunGitAsync(["log", "--reverse", "--format=%ct", $"refs/remotes/origin/{branch.Default}..refs/heads/{branch.Name}", "--"], branch.Root, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? First(result.Stdout) : null;
    }

    /// <summary>The first line's time. Pure.</summary>
    internal static long? First(string stdout) =>
        long.TryParse(stdout.AsSpan(0, stdout.IndexOf('\n') is >= 0 and var end ? end : stdout.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds * 1000 : null;
}
