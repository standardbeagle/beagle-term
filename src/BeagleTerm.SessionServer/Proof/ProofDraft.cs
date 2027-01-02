namespace BeagleTerm.SessionServer.Proof;

/// <summary>Where a written text stands. Moved by <see cref="DraftRule"/> alone.</summary>
internal enum DraftStage
{
    /// <summary>Asked for, and not there yet.</summary>
    Writing,
    /// <summary>There is no text: <see cref="ProofDraft.Problem"/> says why.</summary>
    Unwritten,
    /// <summary>There is a text, and no other model read it: <see cref="ProofDraft.Problem"/> says why.</summary>
    Unreviewed,
    /// <summary>Another model read it; what it still found is in <see cref="ProofDraft.Remarks"/>.</summary>
    Reviewed,
}

/// <summary>
/// A text a model wrote from proof that was handed in: the press release of a task, or the summary of a project over a time. Always a draft:
/// nothing sends it anywhere (docs/features/proof.md).
/// </summary>
/// <param name="Id">The item's for a press release, <c>ps_…</c> for a summary.</param>
/// <param name="Turn">Counts the times it was asked for: an answer to an earlier one is not this one's.</param>
/// <param name="Facts">The file a press release is written from; null for a summary.</param>
internal sealed record ProofDraft(string Id, string Kind, string Title, string Project, string ProjectName, DateTime AskedAt, int Turn = 1, string? Facts = null)
{
    internal const string PressRelease = ProofKinds.PressRelease, Summary = "summary";

    /// <summary>The days a summary is of: from the start of the first until before the second.</summary>
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public DraftStage Stage { get; init; }
    public long Bytes { get; init; }
    public string? Problem { get; init; }
    public IReadOnlyList<string> Remarks { get; init; } = [];
    public string? Writer { get; init; }
    public string? Reviewer { get; init; }
    public DateTime? WrittenAt { get; init; }
}

/// <summary>What the models made of one turn. No <paramref name="Text"/>: unwritten; no <paramref name="Reviewer"/>: unreviewed.</summary>
internal sealed record DraftAnswer(string? Text, string? Writer, string? Reviewer, string? Problem, IReadOnlyList<string> Remarks);

/// <summary>The one way a text goes from stage to stage (the model <c>proof-draft</c>).</summary>
internal static class DraftRule
{
    /// <summary>It is asked for, for the first time, again, or from other facts. What is there stays readable until the new one is.</summary>
    internal static ProofDraft Ask(ProofDraft? was, ProofDraft asked) =>
        was is null ? asked : asked with { Turn = was.Turn + 1, Bytes = was.Bytes, Writer = was.Writer, Reviewer = was.Reviewer, WrittenAt = was.WrittenAt };

    /// <summary>Null: that is the answer to an earlier turn, which has another set of facts.</summary>
    internal static ProofDraft? Answer(ProofDraft now, int turn, DraftAnswer a, long bytes, DateTime at) => now.Turn != turn || now.Stage != DraftStage.Writing ? null
        : now with
        {
            Stage = a.Text is null ? DraftStage.Unwritten : a.Reviewer is null ? DraftStage.Unreviewed : DraftStage.Reviewed,
            Bytes = bytes, Problem = a.Problem, Remarks = a.Remarks, Writer = a.Writer, Reviewer = a.Reviewer, WrittenAt = a.Text is null ? null : at,
        };
}
