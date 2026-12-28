namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// What a plan would do, for a caller that reads it as data. A part that is not known is null, so that it is not sent
/// and cannot be read as an answer.
/// </summary>
public sealed record HistoryTryResult
{
    /// <summary>One of <see cref="HistoryPreviewRefusal"/>. There are then no commits and no files.</summary>
    public string? Refusal { get; init; }
    public string? Branch { get; init; }
    public string? Head { get; init; }
    public string? Onto { get; init; }
    public string? OntoHash { get; init; }
    public string? MergeBase { get; init; }
    public int CommitCount { get; init; }
    /// <summary>The commits as they are now, oldest first.</summary>
    public IReadOnlyList<HistoryPreviewRow>? Rows { get; init; }
    /// <summary>The commits as they would be, without those that nothing is left of.</summary>
    public IReadOnlyList<IReadOnlyList<string>>? Steps { get; init; }
    /// <summary>The same commits by their files, to ask for test results with; null while a conflict leaves them open.</summary>
    public IReadOnlyList<HistoryResultFiles>? ResultCommits { get; init; }
    /// <summary>A rebase would stop and ask, wherever the branch ends.</summary>
    public bool? Conflicts { get; init; }
    public IReadOnlyList<HistoryPreviewFile>? Files { get; init; }
    public int? FileCount { get; init; }
    /// <summary>Answers that decided nothing, without their texts.</summary>
    public IReadOnlyList<HistoryAnswer>? UnusedAnswers { get; init; }

    public static HistoryTryResult From(HistoryPreview p)
    {
        var known = new HistoryTryResult
        {
            Refusal = p.Refusal, Branch = p.Branch, Head = p.Head, Onto = p.Onto, OntoHash = p.OntoHash,
            MergeBase = p.MergeBase, CommitCount = p.CommitCount,
        };
        if (p.Refusal is not null) return known;

        var nothingLeft = p.Rows.Where(r => r.Outcome is HistoryRowOutcome.AlreadyThere or HistoryRowOutcome.Empty)
            .Select(r => r.Hash).ToHashSet(StringComparer.Ordinal);
        var used = p.Rows.SelectMany(r => r.Answered).Select(Question).ToHashSet();
        return known with
        {
            Rows = p.Rows,
            Steps = [.. p.Steps.Where(s => !s.All(nothingLeft.Contains))],
            ResultCommits = p.ResultCommits,
            Conflicts = p.Rows.Any(r => r.Outcome == HistoryRowOutcome.Conflict),
            Files = p.Files,
            FileCount = p.Files is null ? null : p.FileCount,
            UnusedAnswers = [.. p.Answers.Where(a => !used.Contains(Question(a))).Select(a => a with { Text = null })],
        };
    }

    private static (string, string?, string?, string?) Question(HistoryAnswer a) => (a.Path, a.Base, a.BelowHash, a.CommitHash);
}
