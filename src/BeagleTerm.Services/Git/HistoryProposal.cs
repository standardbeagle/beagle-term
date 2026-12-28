namespace BeagleTerm.PowerShell.Git;

public sealed record HistoryReason(string Hash, string Text);

/// <summary>What the user is told about a proposal before looking at it, as it was worked out when it was made.</summary>
/// <param name="By">The name of the terminal it came from; null when that is not known.</param>
/// <param name="FileCount">Files that would end up different; null when a conflict leaves that open.</param>
/// <param name="Answers">Conflicts the proposal itself answers.</param>
public sealed record HistoryProposalSummary(
    string Id, string? By, string Title, string Onto, int Commits, int Becomes, bool Conflicts, int? FileCount, int Answers);

/// <summary>
/// A plan somebody else made for the user's branch. It is a fixed copy: nothing changes it, a newer one for the same
/// branch takes its place. <see cref="Head"/> and <see cref="OntoHash"/> are the commits the summary is true for.
/// </summary>
public sealed record HistoryProposal(
    HistoryProposalSummary Summary, string? Branch, string Head, string OntoHash, HistoryPlan Plan, IReadOnlyList<HistoryReason> Reasons);

/// <summary>A proposal as the view gets it.</summary>
/// <param name="Current">False once the branch or its new base moved: the summary is then about commits that are not there.</param>
/// <param name="Shown">The preview it comes with is the proposal's, not the draft's.</param>
/// <param name="Reasons">Only with <paramref name="Shown"/>.</param>
public sealed record HistoryProposalOffer(HistoryProposalSummary Summary, bool Current, bool Shown, IReadOnlyList<HistoryReason>? Reasons);

/// <summary>Why a proposal was not applied, or its commits not tested, for an agent, beside what <see cref="HistoryApplyRefusal"/> names.</summary>
public static class HistoryRequestRefusal
{
    public const string Declined = "declined";
    public const string NoAnswer = "no-answer";
    /// <summary>Too many questions were open, so the user has not seen this one.</summary>
    public const string CouldNotAsk = "could-not-ask";
    /// <summary>No window was open to ask the user in.</summary>
    public const string NoWindow = "no-window";
    /// <summary>The same plan on the same commits now gives something else than the question showed.</summary>
    public const string ResultChanged = "result-changed";
    /// <summary>The user took it over or dismissed it, or a newer one took its place.</summary>
    public const string ProposalGone = "proposal-gone";
    /// <summary>The question could not show everything it is about.</summary>
    public const string TooLongToAsk = "too-long-to-ask";
    /// <summary>One test of this branch's commits runs already.</summary>
    public const string TestRunning = "test-running";
}
