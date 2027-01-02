namespace BeagleTerm.SessionServer.Proof;

/// <summary>The kinds of proof a finished task can bring.</summary>
internal static class ProofKinds
{
    internal const string Video = "video", Presentation = "presentation", Report = "report", PressRelease = "press-release";
    internal static readonly IReadOnlyList<string> All = [Video, Presentation, Report, PressRelease];

    internal static string Name(string kind) => kind switch
    {
        Video => "video", Presentation => "presentation", Report => "executive report", PressRelease => "press release", _ => kind,
    };
}

/// <summary>Whether a kind of proof is wanted. <c>WhenItApplies</c>: a video when something visible changed, a press release for a new feature or a release.</summary>
internal enum ProofWish { Always, WhenItApplies, Never }

/// <summary>One kind that was asked for as the task's agent started. <paramref name="IfItApplies"/>: the agent may say why it does not.</summary>
internal sealed record ProofAsk(string Kind, bool IfItApplies);

/// <summary>A file that was handed in.</summary>
/// <param name="File">Its name in the task's folder.</param>
/// <param name="Shows">What it shows, in the agent's one line.</param>
/// <param name="Commit">The commit it was made at; null when the agent did not say.</param>
/// <param name="Withheld">How many private names and values were taken out of its text.</param>
/// <param name="GoneAt">When the file was deleted by the user's rule for old videos; what it showed stays on record.</param>
internal sealed record ProofPiece(string Kind, string File, long Bytes, string Shows, string? Commit, DateTime At, int Withheld = 0, DateTime? GoneAt = null);

/// <summary>Why the agent does not bring a kind.</summary>
internal sealed record ProofReason(string Kind, string Why, DateTime At);

/// <summary>Where a task's proof stands. Moved by <see cref="ProofRule"/> alone.</summary>
internal enum ProofStage
{
    /// <summary>Its agent is at work, and may have brought some already.</summary>
    Open,
    /// <summary>Its agent is finished, and something that was asked for is not there.</summary>
    Missing,
    /// <summary>Its agent is finished and all of it is there: the user's turn.</summary>
    HandedIn,
    Accepted,
    /// <summary>The user wants it otherwise (<see cref="ProofRecord.Comment"/>), and nothing new has come since.</summary>
    SentBack,
}

/// <summary>
/// The proof of one task (docs/features/proof.md). It outlives the backlog item, which goes from the list after a while: so it has the task's
/// title and project itself.
/// </summary>
/// <param name="BeganAt">When the agent started that this was asked of: what an earlier one brought shows an earlier state.</param>
/// <param name="Comment">What the user said when they sent it back.</param>
internal sealed record ProofRecord(string ItemId, string Title, string Project, string ProjectName, DateTime BeganAt)
{
    public IReadOnlyList<ProofAsk> Asked { get; init; } = [];
    public IReadOnlyList<ProofPiece> Pieces { get; init; } = [];
    public IReadOnlyList<ProofReason> Reasons { get; init; } = [];
    public ProofStage Stage { get; init; }
    public DateTime ChangedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public string? Comment { get; init; }

    public long Bytes => Pieces.Where(p => p.GoneAt is null).Sum(p => p.Bytes);

    public ProofPiece? Piece(string kind) => Pieces.FirstOrDefault(p => p.Kind == kind);

    /// <summary>What was asked for and is neither there nor, where that is enough, explained.</summary>
    public IReadOnlyList<string> Missing => [.. Asked.Where(a => !Pieces.Any(p => p.Kind == a.Kind && p.At >= BeganAt)
        && !(a.IfItApplies && Reasons.Any(r => r.Kind == a.Kind && r.At >= BeganAt))).Select(a => a.Kind)];
}

/// <summary>
/// The one place that moves a task's proof from stage to stage (tests/Statewalk/models/proof-lifecycle.kdl). Pure; a step that changes
/// nothing returns the same record.
/// </summary>
internal static class ProofRule
{
    /// <summary>An agent starts on the task, for the first time or again.</summary>
    internal static ProofRecord Begin(ProofRecord? was, ProofRecord fresh) =>
        was is null ? fresh : fresh with { Pieces = was.Pieces, Reasons = was.Reasons, Comment = was.Comment };

    internal static ProofRecord Bring(ProofRecord r, ProofPiece piece) => Came(r with
    {
        Pieces = [.. r.Pieces.Where(p => p.Kind != piece.Kind), piece],
        Reasons = [.. r.Reasons.Where(w => w.Kind != piece.Kind)],
    }, piece.At);

    internal static ProofRecord Explain(ProofRecord r, ProofReason reason) => Came(r with
    {
        Reasons = [.. r.Reasons.Where(w => w.Kind != reason.Kind), reason],
    }, reason.At);

    /// <summary>
    /// Its agent is finished. Said at its rest and again at its terminal's end, so after the user sent the proof back it may still be the old
    /// end that is told: that settles nothing until something new has come.
    /// </summary>
    internal static ProofRecord Finish(ProofRecord r, DateTime now) =>
        r.Stage == ProofStage.Open ? Settle(r with { FinishedAt = now }, now) : r;

    /// <summary>Null: there is nothing to accept yet.</summary>
    internal static ProofRecord? Accept(ProofRecord r, DateTime now) =>
        r.Stage is ProofStage.HandedIn or ProofStage.Missing ? r with { Stage = ProofStage.Accepted, Comment = null, ChangedAt = now } : null;

    /// <summary>Null: its agent is still at work on it.</summary>
    internal static ProofRecord? SendBack(ProofRecord r, string comment, DateTime now) =>
        r.Stage is ProofStage.Open ? null : r with { Stage = ProofStage.SentBack, Comment = comment, ChangedAt = now };

    // What came after the user accepted is new to them.
    private static ProofRecord Came(ProofRecord r, DateTime at) =>
        r.Stage is ProofStage.Open or ProofStage.SentBack ? r with { Stage = ProofStage.Open, ChangedAt = at } : Settle(r, at);

    private static ProofRecord Settle(ProofRecord r, DateTime at) =>
        r with { Stage = r.Missing.Count > 0 ? ProofStage.Missing : ProofStage.HandedIn, ChangedAt = at };
}
