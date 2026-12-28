using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.PowerShell.Git;

namespace BeagleTerm.SessionServer.Enhanced;

/// <summary>
/// A BeagleTerm view an enhanced command can open. Every view is a cmdlet the session already has, so it runs in the
/// session, on its host, through the same queue as any command.
/// </summary>
internal sealed record EnhancedView(string Id, string Title, Func<IReadOnlyList<string>, ViewCall?> Read)
{
    internal static readonly IReadOnlyList<EnhancedView> All =
    [
        new("git-status", "Git status view", args => args.Count == 0 ? new ViewCall("Get-GitStatus") : null),
        new("git-graph", "Commit graph", ReadLog),
        new("git-blame", "Blame view", ReadBlame),
        new("git-conflicts", "Conflicts view", args => args.Count == 0 ? new ViewCall("Get-GitMergeState") { NeedsConflicts = true } : null),
        new("git-history", "Rebase preview", ReadRebase),
    ];

    internal static EnhancedView? Find(string id) => All.FirstOrDefault(v => v.Id == id);

    private const int DefaultCount = 50;
    private const int MaxCount = 5000;

    /// <summary><c>git log</c>'s arguments the graph can honour: how many commits, and which refs. Anything else is not ours.</summary>
    private static ViewCall? ReadLog(IReadOnlyList<string> args)
    {
        int count = DefaultCount;
        var all = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "--graph" or "--oneline" or "--decorate") continue;
            if (arg == "--all") { all = true; continue; }
            string number;
            if (arg == "-n") { if (++i >= args.Count) return null; number = args[i]; }
            else if (arg.StartsWith("--max-count=", StringComparison.Ordinal)) number = arg["--max-count=".Length..];
            else if (arg.StartsWith("-n", StringComparison.Ordinal)) number = arg[2..];
            else if (arg.StartsWith('-')) number = arg[1..];
            else return null;
            if (Number(number) is not { } n || n > MaxCount) return null;
            count = n;
        }
        return new ViewCall($"Show-GitDag -Count {count}{(all ? " -All" : "")}");
    }

    /// <summary>
    /// <c>git rebase [-i] [upstream]</c>. <c>--update-refs</c> too: the view lists the other branches beside Apply.
    /// </summary>
    private static ViewCall? ReadRebase(IReadOnlyList<string> args)
    {
        string? onto = null;
        var interactive = false;
        foreach (var arg in args)
        {
            if (arg is "-i" or "--interactive") { interactive = true; continue; }
            if (arg == "--update-refs") continue;
            // A second word is the branch to switch to first.
            if (onto is not null || arg.Length == 0 || arg[0] == '-') return null;
            onto = arg;
        }
        return new ViewCall($"Show-GitHistory -Onto {TypedCommandWords.QuotePowerShell(onto ?? GitHistoryPreviewService.Upstream)}")
            { Rebase = new RebaseLine(onto, interactive) };
    }

    /// <summary><c>git blame [-L from,to] [--] file</c>.</summary>
    private static ViewCall? ReadBlame(IReadOnlyList<string> args)
    {
        string? file = null, lines = null;
        var onlyFiles = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!onlyFiles && arg == "--") { onlyFiles = true; continue; }
            if (!onlyFiles && arg == "-L") { if (lines is not null || ++i >= args.Count) return null; lines = args[i]; continue; }
            if (!onlyFiles && arg.StartsWith("-L", StringComparison.Ordinal)) { if (lines is not null) return null; lines = arg[2..]; continue; }
            // A second word is a revision (`git blame HEAD~2 file`), which the view cannot show.
            if (file is not null || arg.Length == 0 || (!onlyFiles && arg[0] == '-')) return null;
            file = arg;
        }
        if (file is null) return null;
        var range = "";
        if (lines is not null)
        {
            var ends = lines.Split(',');
            if (ends.Length != 2 || Number(ends[0]) is not { } from || Number(ends[1]) is not { } to || to < from) return null;
            range = $" -StartLine {from} -EndLine {to}";
        }
        return new ViewCall($"Get-GitBlame -Path {TypedCommandWords.QuotePowerShell(file)}{range}") { File = file };
    }

    private static int? Number(string text) =>
        text.Length is > 0 and <= 9 && text.All(char.IsAsciiDigit) && int.Parse(text) is > 0 and var n ? n : null;
}

/// <summary>Whether a view stands for the line it would replace. <c>Unknown</c>: git did not answer, and opening the view is the safe side.</summary>
internal enum ViewFit { No, Yes, Unknown }

/// <param name="Onto">Null when the line named no base.</param>
internal sealed record RebaseLine(string? Onto, bool Interactive);

/// <summary>One opening of a view: the line that opens it, and what must hold where it opens.</summary>
/// <param name="Line">The PowerShell line, without the directory.</param>
internal sealed record ViewCall(string Line)
{
    /// <summary>The file the view shows, relative to the directory.</summary>
    public string? File { get; init; }

    /// <summary>The view is about unresolved conflicts, so without any the rule does not apply.</summary>
    public bool NeedsConflicts { get; init; }

    /// <summary>The rebase the view stands for; where it could not show or apply that one, the rule does not apply.</summary>
    public RebaseLine? Rebase { get; init; }

    /// <summary>What <c>git -C</c> named, in order; empty when it was not given.</summary>
    public IReadOnlyList<string> Directories { get; init; } = [];

    /// <summary>The line to run. The directory is named only when the user named one.</summary>
    internal string LineIn(string cwd) =>
        Directories.Count == 0 ? Line : $"{Line} -Directory {TypedCommandWords.QuotePowerShell(DirectoryIn(cwd))}";

    /// <summary>Why the view cannot open from <paramref name="cwd"/>, as a clause for the user, or null when it can.</summary>
    internal string? Unavailable(string cwd)
    {
        try
        {
            var dir = DirectoryIn(cwd);
            if (RepoIdentityResolver.Locate(dir) is null) return "this folder is not in a git repository";
            return File is not null && !System.IO.File.Exists(Path.Combine(dir, File)) ? "that file is not there" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "the folder could not be read";
        }
    }

    /// <summary>How long the question to git may hold a line up. Unanswered, a rebase is previewed and anything else runs as typed.</summary>
    private static readonly TimeSpan GitBudget = TimeSpan.FromSeconds(3);

    /// <summary>Whether the view has something to show. Starts git, so only a rule that already matched asks.</summary>
    /// <param name="gitBudget">For a test of git's answer, which a busy machine must not turn into <c>Unknown</c>; null is <see cref="GitBudget"/>.</param>
    internal async Task<ViewFit> AppliesAsync(string cwd, CancellationToken ct, TimeSpan? gitBudget = null)
    {
        if (!NeedsConflicts && Rebase is null) return ViewFit.Yes;
        if (Unavailable(cwd) is not null) return ViewFit.No;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var time = gitBudget ?? GitBudget;
        // A timer is late on a busy machine, and a git that ends before the cancel is seen has answered: no time is over at once.
        if (time == TimeSpan.Zero) budget.Cancel(); else budget.CancelAfter(time);
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            if (Rebase is { } rebase)
                return await new GitHistoryPreviewService().StandsForRebaseAsync(DirectoryIn(cwd), rebase.Onto, rebase.Interactive, budget.Token) ? ViewFit.Yes : ViewFit.No;
            return (await new GitService().GetMergeState(DirectoryIn(cwd), budget.Token)).ConflictedFiles is { Count: > 0 } ? ViewFit.Yes : ViewFit.No;
        }
        // The view changes nothing and says itself what is wrong; the rebase would rewrite the branch the user wanted to look at.
        catch (Exception) when (!ct.IsCancellationRequested) { return Rebase is not null ? ViewFit.Unknown : ViewFit.No; }
    }

    private string DirectoryIn(string cwd) =>
        Directories.Aggregate(RepoPaths.StripProviderPrefix(cwd), (dir, next) => Path.GetFullPath(next, dir));
}
