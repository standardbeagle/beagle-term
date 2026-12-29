using System.Text.Json;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>
/// What makes a post a Program Question / Program Edit round (docs/protocols/program-question.md,
/// docs/protocols/program-edit.md): the protocol's own id, the questions or the file, the program's claimed app, the
/// expiry and the binding. A round IS a post — it is filed, listed, marked on its terminal, dismissed and resolved
/// by the same store and rules (Appendix A); this is only the part a post had no field for.
/// </summary>
/// <param name="Protocol"><see cref="QuestionKind"/>, <see cref="EditKind"/> (an edit request) or <see cref="OfferKind"/> (<c>edit.open</c>).</param>
/// <param name="RoundId">The protocol id (<c>q_…</c> / <c>e_…</c>): ≥96 random bits, what the program names.</param>
/// <param name="Bind"><c>connection</c> or <c>process</c>; or <c>item</c>: BeagleTerm asks it for a backlog item's plan (<see cref="Backlog.BacklogPlanQuestions"/>),
/// so it stands without any terminal or connection.</param>
/// <param name="Key">The program's <c>key</c>: it replaces the SAME OWNER's open round, never another's, so it is not
/// the post's <see cref="Post.Key"/> (which de-duplicates per project).</param>
/// <param name="Pid">The OS pid a <c>process</c>-bound round follows, with its start time when the host can tell.</param>
/// <param name="OfAgent">The terminal's own agent asked it, not a program it ran (<see cref="ProgramQuestionService.AgentAsking"/>):
/// when that agent can be resumed, the question waits for it as a notice does (<see cref="Post.OfAgent"/>).</param>
internal sealed record PostRound(
    string Protocol,
    string RoundId,
    string Bind,
    string? Key = null,
    IReadOnlyList<RoundQuestion>? Questions = null,
    string? App = null,
    DateTime? ExpiresAt = null,
    int? Pid = null,
    ulong? PidStart = null,
    string? WithdrawReason = null,
    // Edit / offer
    string? Path = null,
    int? Line = null,
    int? Column = null,
    string? View = null,
    string? AgainstPath = null,
    string? AgainstGit = null,
    bool Inline = false,
    string? BaseHash = null,
    bool OfAgent = false)
{
    internal const string QuestionKind = "question";
    internal const string EditKind = "edit";
    internal const string OfferKind = "offer";

    internal const string BindConnection = "connection";
    internal const string BindProcess = "process";
    internal const string BindItem = "item";

    /// <summary>Why a round closed that a post has no state for (<see cref="PostResolved.Reason"/>).</summary>
    internal const string ExpiredReason = "expired";
}

/// <summary>A round's protocol state, read off its post — the ONE mapping, so every reply and the window agree.</summary>
internal static class RoundState
{
    internal const string Open = "open";
    internal const string Answered = "answered";
    internal const string Dismissed = "dismissed";
    internal const string Withdrawn = "withdrawn";
    internal const string Expired = "expired";
    internal const string OwnerGone = "owner-gone";
    // Edit outcomes, recorded as the post's answer.
    internal const string Saved = "saved";
    internal const string Cancelled = "cancelled";
    internal const string Conflict = "conflict";
    internal const string Opened = "opened";

    internal static string Of(Post p)
    {
        if (p.Answer is { } a)
            return p.Round?.Protocol == PostRound.QuestionKind ? Answered : EditOutcome(a) ?? Answered;
        // A post closed twice keeps its first reason: an expired round the user then clears stays expired.
        if (p.Resolved is { } r)
            switch (r.Reason)
            {
                case PostRound.ExpiredReason: return Expired;
                case InboxRule.PosterGoneReason: return OwnerGone;
                case "withdrawn": return Withdrawn;
                case "dismissed": return p.Round?.Protocol == PostRound.QuestionKind ? Dismissed : Cancelled;
            }
        return p.State switch
        {
            Post.Withdrawn => Withdrawn,
            Post.Dismissed => p.Round?.Protocol == PostRound.QuestionKind ? Dismissed : Cancelled,
            _ => Open,
        };
    }

    internal static bool IsClosed(Post p) => Of(p) != Open;

    private static string? EditOutcome(PostAnswer a) =>
        a.Values is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String
            ? o.GetString() : null;

    private static string Iso(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>The protocol's round state object (Round state / Edit round state) for <paramref name="p"/>.</summary>
    internal static Dictionary<string, object?> Wire(Post p, DateTime? snoozedUntil = null)
    {
        var round = p.Round!;
        var state = Of(p);
        var w = new Dictionary<string, object?>
        {
            ["id"] = round.RoundId,
            ["state"] = state,
            ["key"] = round.Key,
            ["thread"] = p.Thread,
            ["createdAt"] = Iso(p.CreatedAt),
            ["expiresAt"] = round.ExpiresAt is { } e ? Iso(e) : null,
            ["closedAt"] = state == Open ? null : Iso(p.Answer?.At ?? p.Resolved?.At ?? p.DismissedAt ?? p.UpdatedAt),
        };
        if (state == Withdrawn && round.WithdrawReason is { } why) w["reason"] = why;
        if (state == Open && snoozedUntil is { } until) w["snoozedUntil"] = Iso(until);
        if (round.Protocol == PostRound.QuestionKind)
        {
            if (p.Answer is { } a && a.Values is { } values)
                w["answer"] = new Dictionary<string, object?> { ["questions"] = values, ["at"] = Iso(a.At) };
        }
        else
        {
            w["path"] = round.Path;
            if (p.Answer?.Values is { ValueKind: JsonValueKind.Object } v)
                foreach (var prop in v.EnumerateObject())
                    if (prop.Name is "hash" or "bytes" or "content" or "inlineOmitted") w[prop.Name] = prop.Value;
        }
        return w;
    }

    /// <summary>What the window draws of a round (<c>round</c> on the post wire): the protocol's own vocabulary.</summary>
    internal static object WindowWire(Post p)
    {
        var r = p.Round!;
        return new
        {
            protocol = r.Protocol,
            id = r.RoundId,
            state = Of(p),
            app = r.App,
            expiresAt = r.ExpiresAt,
            bind = r.Bind,
            questions = r.Questions?.Select(q => new
            {
                id = q.Id,
                kind = q.Kind,
                prompt = q.Prompt,
                options = q.Options.Select(o => new { id = o.Id, label = o.Label, detail = o.Detail }).ToArray(),
                recommended = q.Recommended,
                why = q.Why,
                freeText = q.FreeText,
                multiline = q.Multiline,
                min = q.Min,
                max = q.Max,
                required = q.Required,
                @default = q.DefaultChoices is { } dc ? (object)dc : q.DefaultText,
                scale = q.Scale is { } s ? new { min = s.Min, max = s.Max, step = s.Step, minLabel = s.MinLabel, maxLabel = s.MaxLabel } : null,
            }).ToArray(),
            path = r.Path,
            line = r.Line,
            column = r.Column,
            view = r.View,
            against = r.AgainstPath is { } ap ? new { path = ap } : r.AgainstGit is { } g ? (object)new { git = g } : null,
            baseHash = r.BaseHash,
            withdrawReason = r.WithdrawReason,
        };
    }
}
