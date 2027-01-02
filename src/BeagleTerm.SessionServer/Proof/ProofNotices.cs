using System.Text;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>
/// Tells the user what a finished task brought to show for itself, or that its proof is missing and why. One notice for a task: it follows
/// the record, and is resolved once the user accepted the proof or sent it back, or its agent is at work again.
/// </summary>
internal sealed class ProofNotices(ProofStore store, PostStore posts)
{
    /// <summary>A notice that a stop of the server swallowed is given this long after; an older one the user can have cleared for good.</summary>
    internal static readonly TimeSpan CatchUpFor = TimeSpan.FromDays(1);

    private readonly Lock _gate = new();

    internal static string KeyOf(string itemId) => $"{PostRpcHandler.ReservedPrefix}proof:{itemId}";

    /// <summary>Makes the notice say what the record says now. It reads the record itself, so calls may come late or in any order.</summary>
    internal void Sync(string itemId)
    {
        try
        {
            lock (_gate)
            {
                if (store.Get(itemId) is not { } record) return;
                var key = KeyOf(itemId);
                var has = posts.List(filter: p => p.Key == key && p.ProjectKey == record.Project).FirstOrDefault();
                if (NoticeOf(record) is not { } notice)
                {
                    if (has is { Resolved: null }) posts.Resolve([has.Id], "proof-settled");
                }
                // The same words again would only make it unread once more.
                else if (has is null || has.Resolved is not null || has.Title != notice.Title || has.Body != notice.Body) posts.Add(notice);
            }
        }
        catch (Exception ex) { ServerLog.Log($"proof: the notice about {itemId} could not be given ({ex.GetType().Name}: {ex.Message})"); }
    }

    /// <summary>Gives the notices that a stop of the server swallowed.</summary>
    internal void CatchUp(DateTime now)
    {
        foreach (var record in store.List().Where(r => now - r.ChangedAt < CatchUpFor))
            if (posts.List(filter: p => p.Key == KeyOf(record.ItemId)).Count == 0) Sync(record.ItemId);
    }

    /// <summary>Null: there is nothing to tell. A task that had nothing to show, and was not asked for more, is no news either.</summary>
    internal static Post? NoticeOf(ProofRecord r)
    {
        if (r.Stage is not (ProofStage.Missing or ProofStage.HandedIn) || (!r.Pieces.Any(Counts) && r.Missing.Count == 0)) return null;
        var missing = r.Stage == ProofStage.Missing;
        var body = new StringBuilder();
        foreach (var piece in r.Pieces.Where(p => p.GoneAt is null && Counts(p))) body.Append($"- {Capital(ProofKinds.Name(piece.Kind))}: {piece.Shows}\n");
        foreach (var kind in r.Missing)
            body.Append($"- No {ProofKinds.Name(kind)}: {r.Reasons.FirstOrDefault(w => w.Kind == kind)?.Why ?? "its agent did not say why"}\n");
        var title = $"{(missing ? "Finished, proof missing" : "Finished, with its proof")}: {r.Title}";
        if (title.Length > PostRpcHandler.MaxTitleChars) title = title[..(PostRpcHandler.MaxTitleChars - 1)] + "…";
        return new Post("", r.Project, r.ProjectName, "update", missing ? "warning" : "info", PostRpcHandler.ReservedPrefix + "proof", KeyOf(r.ItemId), title,
            body.ToString().TrimEnd(), null, [], new PostFrom(null, "BeagleTerm", null), default, default, null, null, Demand: "outcome")
        { Work = new PostWork(r.ItemId) };

        // What an earlier agent brought is no news of this one.
        bool Counts(ProofPiece p) => p.At >= r.BeganAt;
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
