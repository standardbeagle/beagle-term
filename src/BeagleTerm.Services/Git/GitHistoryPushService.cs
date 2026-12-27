using System.Globalization;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>A commit that a push takes off the remote branch. <c>Seen</c>: it was once in the branch here.</summary>
public sealed record HistoryReplaced(string Hash, string Subject, string Author, bool Seen);

/// <summary>
/// The branch of the same name on a remote, as it was at the last fetch, when it is not where the branch here is.
/// </summary>
public sealed record HistoryRemoteCopy
{
    /// <summary>As the user knows it: <c>origin/feature</c>.</summary>
    public required string Name { get; init; }
    public required string Tip { get; init; }
    /// <summary>Commits here that the remote branch does not have.</summary>
    public int Adds { get; init; }
    /// <summary>Commits on the remote branch that the branch here does not have: a push takes them off it.</summary>
    public int Replaces { get; init; }
    /// <summary>How many of those are not known to have been in the branch here. Somebody else can have pushed them.</summary>
    public int Unseen { get; init; }
    /// <summary>The first of the replaced ones: the unseen before the others, each newest first.</summary>
    public IReadOnlyList<HistoryReplaced> Commits { get; init; } = [];
    /// <summary>It is the branch the project starts from.</summary>
    public bool IsDefault { get; init; }
    /// <summary>The clone is shallow: the remote branch can have more commits than git can count here.</summary>
    public bool IsShallow { get; init; }
}

public static class HistoryPushRefusal
{
    public const string BranchMoved = "branch-moved";
    /// <summary>The remote branch is not where the user saw it.</summary>
    public const string RemoteMoved = "remote-moved";
    /// <summary>The remote or git said no: nothing was pushed.</summary>
    public const string GitRefused = "git-refused";
    /// <summary>The remote took the commits, and git failed all the same.</summary>
    public const string PushedWithProblem = "pushed-with-problem";
    /// <summary>git failed without saying it, and the remote, asked afterwards, still had the commit the user saw.</summary>
    public const string NotThere = "not-there";
    /// <summary>git did not say, and the remote gave no clear answer either.</summary>
    public const string OutcomeUnknown = "outcome-unknown";
}

/// <summary><see cref="Name"/> has the commits now, or <see cref="Refusal"/> says why not.</summary>
public sealed record HistoryPushed(string Name, string? Refusal = null, string? Message = null);

/// <summary>
/// Pushes the branch on screen after its history was changed. It goes only to the branch of the same name, never to
/// an upstream with another one: <c>git switch -c topic origin/main</c> makes main the upstream of topic.
/// The remote compares its branch with the commit the user saw (<c>--force-with-lease=ref:commit</c>) in the same step
/// that moves it. Without the commit git would compare with the last fetch, which can run in the background.
/// </summary>
public sealed partial class GitHistoryPushService : GitServiceBase
{
    internal const int MaxNamed = 20;
    /// <summary>What the branch was before that is not looked at: a commit from then counts as unseen.</summary>
    internal const int MaxReflog = 400;
    private const char Field = '\x1f';

    private static readonly Dictionary<string, string> ReadOnly = new(StringComparer.Ordinal) { ["GIT_OPTIONAL_LOCKS"] = "0" };

    /// <summary>Null when no remote has a copy, when it is the same, or when it only has commits that are new here.</summary>
    public async Task<HistoryRemoteCopy?> CopyAsync(string cwd, string branch, string head, CancellationToken ct = default)
    {
        if (await RemoteOf(cwd, branch, ct).ConfigureAwait(false) is not { } remote) return null;
        var tracking = $"refs/remotes/{remote}/{branch}";
        if (await Line(cwd, ct, "rev-parse", "--verify", "--quiet", "--end-of-options", tracking + "^{commit}").ConfigureAwait(false) is not { } tip
            || tip == head) return null;
        var sides = (await Line(cwd, ct, "rev-list", "--count", "--left-right", $"{head}...{tip}", "--").ConfigureAwait(false))?.Split('\t');
        if (sides is not [var left, var right] || Number(left) is not { } adds || Number(right) is not { } replaces) return null;

        var copy = new HistoryRemoteCopy
        {
            Name = $"{remote}/{branch}", Tip = tip, Adds = adds, Replaces = replaces,
            // Only a clone, or a fetch of a newer git, writes down which one it is.
            IsDefault = await Line(cwd, ct, "symbolic-ref", "--quiet", $"refs/remotes/{remote}/HEAD").ConfigureAwait(false) is { } start
                ? start == tracking : branch is "main" or "master",
            IsShallow = await Line(cwd, ct, "rev-parse", "--is-shallow-repository").ConfigureAwait(false) != "false",
        };
        if (replaces == 0) return copy;

        // The branch's own reflog, not all of them: the one of the remote branch has every commit that was ever fetched.
        var was = (await Git(cwd, ct, "log", "-g", "--no-show-signature", "--format=%H", "-n", MaxReflog.ToString(CultureInfo.InvariantCulture), $"refs/heads/{branch}", "--")
            .ConfigureAwait(false)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct();
        string[] unseen = ["--ignore-missing", tip, "--not", head, .. was];
        // When git cannot say, nobody is told that all is well.
        var counted = await Count(cwd, ct, unseen).ConfigureAwait(false);
        copy = copy with { Unseen = counted ?? replaces };
        // Only commits that are new here: that is a pull, and a push would take them away.
        if (adds == 0 && copy.Unseen == replaces) return null;

        var named = copy.Unseen == 0 ? [] : await Commits(cwd, seen: false, unseen, ct).ConfigureAwait(false);
        var all = await Commits(cwd, seen: counted is not null, [tip, "--not", head], ct).ConfigureAwait(false);
        return copy with { Commits = [.. named.Concat(all).DistinctBy(c => c.Hash).Take(MaxNamed)] };
    }

    /// <summary>Puts <paramref name="head"/> on the remote branch if that is still at <paramref name="tip"/>.</summary>
    /// <param name="name">The remote branch the user saw, as <see cref="HistoryRemoteCopy.Name"/> has it.</param>
    public async Task<HistoryPushed> PushAsync(string cwd, string branch, string head, string name, string tip, CancellationToken ct = default)
    {
        if (await Line(cwd, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ConfigureAwait(false) != head)
            return new(name, HistoryPushRefusal.BranchMoved);
        if (await RemoteOf(cwd, branch, ct).ConfigureAwait(false) is not { } remote || $"{remote}/{branch}" != name)
            return new(name, HistoryPushRefusal.RemoteMoved);

        // The commit, not the branch: a commit made in this moment is not one the user saw.
        var there = $"refs/heads/{branch}";
        var git = await RunGitAsync(
            ["push", "--porcelain", "--no-follow-tags", $"--force-with-lease={there}:{tip}", "--", remote, $"{head}:{there}"], cwd, ct).ConfigureAwait(false);
        // One line for the branch, and "!" when it did not go. git can fail after the remote took it.
        var line = git.Stdout.Split('\n').FirstOrDefault(l => l.Contains($":{there}\t", StringComparison.Ordinal))?.TrimEnd();
        if (git.ExitCode == 0 && line is not null && line[0] != '!') return new(name);
        var refusal = line switch
        {
            not null when line[0] != '!' => HistoryPushRefusal.PushedWithProblem,
            not null when line.Contains("(stale info)", StringComparison.Ordinal) => HistoryPushRefusal.RemoteMoved,
            not null when !line.Contains("[remote failure]", StringComparison.Ordinal) => HistoryPushRefusal.GitRefused,
            // A hook here said no, or the answer was lost on the way: over https both look the same.
            _ => await WhereIs(cwd, remote, there, ct).ConfigureAwait(false) is not { } now ? HistoryPushRefusal.OutcomeUnknown
                : now == head ? HistoryPushRefusal.PushedWithProblem : now == tip ? HistoryPushRefusal.NotThere : HistoryPushRefusal.OutcomeUnknown,
        };
        var reason = line?.StartsWith('!') == true ? line.Split('\t')[^1] + "\n" : "";
        return new(name, refusal, GitHistoryApplyService.Said(git with { Stderr = Credentials().Replace(reason + git.Stderr, "://") }));
    }

    /// <summary>The commit of a branch on the remote now, asked where a push goes.</summary>
    private async Task<string?> WhereIs(string cwd, string remote, string branch, CancellationToken ct)
    {
        if (await Line(cwd, ct, "remote", "get-url", "--push", remote).ConfigureAwait(false) is not { } address) return null;
        return (await Line(cwd, ct, "ls-remote", "--", address, branch).ConfigureAwait(false))?.Split('\t')[0];
    }

    /// <summary>Where git would push the branch; without a setting the only remote, or origin.</summary>
    private async Task<string?> RemoteOf(string cwd, string branch, CancellationToken ct)
    {
        if (await NameOf(cwd, branch, ct).ConfigureAwait(false) is not { } remote || !GitBranchService.IsRemoteName(remote)) return null;
        // With several addresses one can take the commits and another refuse them.
        var addresses = await Line(cwd, ct, "remote", "get-url", "--push", "--all", remote).ConfigureAwait(false);
        return addresses is null || addresses.Contains('\n') ? null : remote;
    }

    private async Task<string?> NameOf(string cwd, string branch, CancellationToken ct)
    {
        var set = await Line(cwd, ct, "for-each-ref", "--format=%(push:remotename)", $"refs/heads/{branch}").ConfigureAwait(false);
        var remotes = (await Git(cwd, ct, "remote").ConfigureAwait(false)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // It can also be an address, or "." for a branch that follows a local one.
        if (set is not null && set != ".") return remotes.Contains(set) ? set : null;
        return remotes is [var only] ? only : remotes.Contains("origin") ? "origin" : null;
    }

    private async Task<IReadOnlyList<HistoryReplaced>> Commits(string cwd, bool seen, string[] range, CancellationToken ct)
    {
        var log = await Git(cwd, ct, ["log", "--no-show-signature", "-n", MaxNamed.ToString(CultureInfo.InvariantCulture), $"--format=%H{Field}%an{Field}%s", .. range, "--"]).ConfigureAwait(false);
        return [.. log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(Field, 3)).Where(f => f.Length == 3)
            .Select(f => new HistoryReplaced(f[0], f[2], f[1], seen))];
    }

    private async Task<int?> Count(string cwd, CancellationToken ct, params string[] range) =>
        Number(await Line(cwd, ct, ["rev-list", "--count", .. range, "--"]).ConfigureAwait(false));

    private static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private async Task<string?> Line(string cwd, CancellationToken ct, params string[] args)
    {
        var result = await Git(cwd, ct, args).ConfigureAwait(false);
        return result.ExitCode == 0 && result.Stdout.Trim() is { Length: > 0 } line ? line : null;
    }

    private Task<GitCommandResult> Git(string cwd, CancellationToken ct, params string[] args) => RunGitAsync(args, cwd, ReadOnly, ct);

    [GeneratedRegex(@"://[^/@\s]+@")]
    private static partial Regex Credentials();
}
