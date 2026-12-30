using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>A button on a post. <see cref="Effect"/>: <c>event</c>, <c>open-panel:&lt;id&gt;</c>, <c>open-file:&lt;path&gt;[:&lt;line&gt;]</c>, <c>open-terminal:&lt;process id&gt;</c>, <c>command:&lt;line&gt;</c>.</summary>
internal sealed record PostAction(string Id, string Label, string Effect);

/// <summary>
/// Who posted: the terminal its token proved, by name, the agent running in it, and its pane; and the owner it proved by a
/// secret, for a program that is another process next time.
/// </summary>
internal sealed record PostFrom(string? ProcessId, string? Name, string? Agent, string? PaneId = null, NoticeOwner? Owner = null);

/// <summary>
/// The terminal a post is about, when that is not the one that posted it: where "Go to terminal" goes, and the name its label
/// says. <see cref="Host"/> is another host's owner key, as a window reported it; null for this host. Checked when it is
/// posted (<see cref="TerminalReference"/>); it may have ended since, which the window says.
/// </summary>
internal sealed record PostTerminal(string ProcessId, string Name, string? PaneId = null, string? Host = null)
{
    internal object Wire() => new { processId = ProcessId, name = Name, paneId = PaneId, host = Host };
}

/// <summary>
/// The user pressed one of a post's actions. <see cref="Said"/>: what came of it, in words for the user, where the daemon asked the
/// question itself (<see cref="PressOutcome"/>); null where the press only tells the poster.
/// </summary>
internal sealed record PostPressed(string ActionId, DateTime At, string? Said = null);

/// <summary>
/// What came of a press on a question this daemon asked itself: what to tell the user, or why nothing was done. A refused press is not
/// recorded, so the question stands with its buttons.
/// </summary>
internal sealed record PressOutcome(string? Said, string? Refused)
{
    internal static PressOutcome Done(string said) => new(said, null);
    internal static PressOutcome Refuse(string why) => new(null, why);
}

/// <summary>
/// What a post asked for no longer applies, and why (<see cref="InboxRule"/> decides): <c>pressed</c>,
/// <c>answered</c> (the user answered it, or answered its terminal after it was posted), <c>poster-gone</c>.
/// Distinct from <see cref="Post.ReadAt"/>: read is "seen", resolved is "handled". A resolved post is also read.
/// <see cref="On"/> is the client the user did it on (<see cref="ClientKinds"/>: <c>desktop</c>, <c>web</c>), when the
/// user did it through a client; null when the daemon decided (the terminal answered, the poster left).
/// </summary>
internal sealed record PostResolved(string Reason, DateTime At, string? On = null);

/// <summary>
/// One choice a question offers: its id (what the poster hears), its label, an optional detail line, and an optional
/// preview drawn inside the option's card — static HTML (a mockup, a diagram; the window sanitizes and frames it) or
/// markdown (code, a sample). Bounded by <see cref="PostAsks.MaxPreviewChars"/> each.
/// </summary>
internal sealed record PostOption(string Id, string Label, string? Detail, string? Preview = null, string? PreviewMarkdown = null)
{
    /// <summary>What it costs the store's byte bound.</summary>
    internal int Bytes => Encoding.UTF8.GetByteCount(Label) + Encoding.UTF8.GetByteCount(Detail ?? "")
        + Encoding.UTF8.GetByteCount(Preview ?? "") + Encoding.UTF8.GetByteCount(PreviewMarkdown ?? "") + 64;
}

/// <summary>
/// A simple question a post asks (<c>notice.post {question}</c>): options, the poster's recommendation (option
/// ids), whether several may be chosen, whether the user may write their own answer. No options: free text.
/// <see cref="Files"/>: it asks for files, of these kinds (<see cref="FileKinds"/>; empty: any). Null: it asks for none, and still takes them.
/// </summary>
internal sealed record PostAsk(IReadOnlyList<PostOption> Options, IReadOnlyList<string> Recommended, bool Multiple, bool FreeText,
    IReadOnlyList<string>? Files = null);

/// <summary>
/// What a post shows when it came from a surface that asks (<c>surface_ask</c>, a form, an interview round): the
/// surface's id (also the post's <see cref="Post.Thread"/>), kind, placement, data and actions as the emitter
/// sent them. A frame's page (<c>data.html</c>) is held once per distinct page by <see cref="PageHash"/>, never in
/// <see cref="Data"/>: every interview round is the same page.
/// </summary>
internal sealed record PostSurface(string Id, string Kind, string Placement, JsonElement Data, JsonElement Actions, string? PageHash = null)
{
    /// <summary>The page's text while the store's file does not have it; null once it does (<see cref="PostStore.InFile"/>).</summary>
    [JsonIgnore]
    public string? UnsavedPage { get; init; }

    /// <summary>The page's size in UTF-8 bytes; null when the file has no such page.</summary>
    [JsonIgnore]
    public int? PageBytes { get; init; }

    /// <summary>Whether <paramref name="other"/> shows the same, wherever it is placed.</summary>
    internal bool Shows(PostSurface other) => Kind == other.Kind && PageHash == other.PageHash
        && Data.GetRawText() == other.Data.GetRawText() && Actions.GetRawText() == other.Actions.GetRawText();

    /// <summary>
    /// Whether it has a page to read. A surface the window draws itself (<c>data.app</c>) also sends one, for the builds that cannot:
    /// that is none, a report beside it (<c>data.report</c>) is.
    /// </summary>
    internal bool HasPageToRead => PageHash is not null && !(Data.ValueKind == JsonValueKind.Object
        && Data.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String
        && !(Data.TryGetProperty("report", out var report) && report.ValueKind == JsonValueKind.True));
}

/// <summary>A page the store's file holds, by what is known of it without reading its text (<see cref="Post.SavedPage"/>).</summary>
internal sealed record SavedPage(string Hash, int Bytes);

/// <summary>
/// The user's answer: the action pressed (<c>answer</c> for a question, a surface action's id), the option ids
/// chosen, the text written, the values sent (a form's fields, an interview round), and how it reached the poster
/// — <c>event</c> (queued as a surface event under <see cref="Post.Thread"/>, what <c>surface.waitEvent</c> and
/// <c>notice.waitAction</c> return) or <c>mailbox</c> (a reply to a post that asked without options).
/// <see cref="NeverHeard"/>: the terminal that asked ended for good before it heard it (<see cref="AnswerDelivery.OwnerGone"/>);
/// the answer stays here, and the window says the asker never received it.
/// </summary>
internal sealed record PostAnswer(string? ActionId, IReadOnlyList<string> Choices, string? Text, JsonElement? Values, string Via, DateTime At,
    string? Label = null, bool? NeverHeard = null)
{
    /// <summary>The message a reply in plain words is in its asker's mailbox as (<see cref="Via"/> <c>mailbox</c>); null from an older build.</summary>
    public string? MailId { get; init; }
}

/// <summary>
/// ONE thing posted to the user (<see cref="PostStore"/>): a notice in a project's queue and a question beside a
/// terminal are the same record with optional parts.
///
/// <list type="bullet">
/// <item><see cref="Kind"/> is what it asks of the user: <c>update</c> (status), <c>answer</c> (a direct reply),
/// <c>action</c> (do something — every post that asks is one).</item>
/// <item>Content: a markdown <see cref="Body"/>, a whole <see cref="Html"/> page, or a <see cref="Surface"/>'s
/// display (table, chart, form, frame…), with a <see cref="Title"/> and a one-line <see cref="Summary"/>.</item>
/// <item>Asking: <see cref="Actions"/> (buttons), a simple <see cref="Ask"/> (options and/or free text), or the
/// surface's own actions and fields.</item>
/// <item>Lifecycle: <see cref="State"/> <c>open</c> → <c>answered</c> | <c>dismissed</c> | <c>withdrawn</c>;
/// <see cref="ReadAt"/>; <see cref="ClearedAt"/>; <see cref="Resolved"/> (<see cref="InboxRule"/>); the <see cref="Answer"/>;
/// <see cref="DismissedAt"/> — out of the queue, kept as a record (a post that asked).</item>
/// <item>Where: its project (<see cref="ProjectKey"/>), its poster (<see cref="From"/>), its
/// <see cref="Thread"/> — the id its answer is queued under, shared by every round of one interview.</item>
/// </list>
/// <see cref="Key"/> de-duplicates: a post with the same project and key replaces it in place.
/// </summary>
internal sealed record Post(
    string Id,
    string ProjectKey,
    string ProjectName,
    string Kind,
    string Severity,
    string? Category,
    string? Key,
    string? Title,
    string? Body,
    string? Html,
    IReadOnlyList<PostAction> Actions,
    PostFrom From,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ReadAt,
    PostPressed? Pressed,
    string? Routing = null,
    string? Summary = null,
    PostResolved? Resolved = null,
    PostAsk? Ask = null,
    PostAnswer? Answer = null,
    PostSurface? Surface = null,
    string? Thread = null,
    string State = Post.Open,
    string? Cwd = null,
    RepoIdentity? Repo = null,
    DateTime? DismissedAt = null,
    ProgramQuestion.PostRound? Round = null,
    string? Scope = null,
    string? Demand = null,
    DateTime? PostedAt = null,
    bool Standing = false)
{
    /// <summary>
    /// When the user took it off their lists without answering ("Mark read", "Clear"). Unlike <see cref="ReadAt"/>, which opening it
    /// sets too: a question that was opened is still to be answered (<see cref="PostStore.Cleared"/>). Null in a file from before it
    /// was kept, so a question that was open then is listed again.
    /// </summary>
    public DateTime? ClearedAt { get; init; }

    /// <summary>
    /// Until when the user put it off (<c>post.snooze</c>): off every list and count of what needs them, and back by itself then
    /// (<see cref="PostStore.WakeDue"/>). Means nothing on one that is answered, dismissed or cleared: read <see cref="PostStore.Snoozed"/>.
    /// </summary>
    public DateTime? SnoozedUntil { get; init; }

    /// <summary>What the user has to do somewhere else, which stands above everything until it is done (<see cref="PostStore.ErrandWaits"/>).</summary>
    public PostErrand? Errand { get; init; }

    /// <summary>
    /// The client a question was dismissed on (<see cref="ClientKinds"/>). Its own field, because <see cref="Resolved"/> keeps the first
    /// reason: of a question whose terminal had ended first, nothing said that the user took it away, or where.
    /// </summary>
    public string? DismissedOn { get; init; }

    /// <summary>
    /// The processes that asked under its <see cref="Key"/> before the one that does now: one that still waits is told that its question
    /// was replaced, however late it comes. Null when there were none.
    /// </summary>
    public IReadOnlyList<string>? AskedBefore { get; init; }

    /// <summary>
    /// When what it says now was posted: a post replaced under its <see cref="Key"/> keeps its id and <see cref="CreatedAt"/>, and what the
    /// user was writing was for the one before. Unlike <see cref="UpdatedAt"/> it stands when the post is read or settled. Null in a file
    /// from before it was kept.
    /// </summary>
    public DateTime? PostedAt { get; init; } = PostedAt;

    /// <summary>
    /// It says how things are, and its poster looks again at every start. Dismissed by the user it is kept, closed, as a post that asked
    /// is: the poster finds it and does not say the same again. Withdrawn it goes, for it is no longer so.
    /// </summary>
    public bool Standing { get; init; } = Standing;

    /// <summary>The work it was asked for, as it was when it was posted (<see cref="PostStore.WorkOf"/>); null: none is known.</summary>
    public PostWork? Work { get; init; }

    /// <summary>Its answer went on to this backlog item, since its agent had ended (<see cref="AnswerHandoff"/>).</summary>
    public PostHanded? Handed { get; init; }

    /// <summary>The terminal it is about, when its poster named one; null: the poster's own.</summary>
    public PostTerminal? Terminal { get; init; }

    /// <summary>Whether it leads the user to <paramref name="processId"/>: as the terminal it is about, or by a button.</summary>
    internal bool IsAbout(string processId) =>
        Terminal?.ProcessId == processId || Actions.Any(a => a.Effect == TerminalReference.Effect + processId);

    /// <summary>It leads to <paramref name="to"/>, where the agent of <paramref name="from"/> goes on.</summary>
    internal Post About(string from, string to, string? paneId) => this with
    {
        Terminal = Terminal?.ProcessId == from ? Terminal with { ProcessId = to, PaneId = paneId } : Terminal,
        Actions = [.. Actions.Select(a => a.Effect == TerminalReference.Effect + from ? a with { Effect = TerminalReference.Effect + to } : a)],
    };

    /// <summary><see cref="Scope"/>: about the host as a whole (a server, a disk), not one project. Filed under <see cref="HostProjectKey"/>.</summary>
    internal const string HostScope = "host";

    /// <summary>The queue a host-scoped post is filed in, beside the projects.</summary>
    internal const string HostProjectKey = "host:";

    /// <summary>
    /// What a post asks of the user, which decides where the window shows it. <c>ambient</c>: only in its queue and
    /// the history; <c>outcome</c>: To review; <c>decide</c>: Needs you; <c>blocked</c>: something is stuck, which is an agent's to
    /// pick up (To review) unless the post also asks. Null: from what it says: one that asks is under Needs you, any other to review.
    /// The rule: <see cref="Capabilities.ProjectWork.NeedsYou"/>.
    /// </summary>
    internal static readonly HashSet<string> Demands = new(StringComparer.Ordinal) { "ambient", "outcome", "decide", "blocked" };

    internal const string Open = "open";
    internal const string Answered = "answered";
    internal const string Dismissed = "dismissed";
    internal const string Withdrawn = "withdrawn";

    /// <summary>Whether it asks the user something they answer in it: a question, or a surface that asks.</summary>
    [JsonIgnore]
    public bool Asks => Ask is not null || Surface is not null || Round is not null;

    /// <summary>The surface id the poster hears its answer under (<c>surface.waitEvent</c>).</summary>
    /// <summary>Whether it is in the queue: not dismissed or withdrawn out of it.</summary>
    [JsonIgnore]
    public bool InQueue => DismissedAt is null;

    /// <summary>
    /// Whether it outlives its process when the agent there can be resumed (<see cref="PostStore.AwaitsResume"/>). What a
    /// terminal posted is its agent's, and so is a protocol round the agent asked itself; one a program of its own asked ends with
    /// that program. The ONE rule: who asked decides, not the fields or the route.
    /// </summary>
    public bool OfAgent => Round?.OfAgent ?? true;

    [JsonIgnore]
    public string AnswerThread => Thread ?? PostAsks.ThreadOf(Id);

    /// <summary>
    /// Whether an answer to <paramref name="asked"/>, this post as it was read before, is one to what it asks now: it says the same and
    /// is as open. By what it says, not by when it was written: one that a program posts again word for word is the same question, and
    /// two that follow each other within one tick of the clock are not. Who hears the answer, how long it stands, where it is shown
    /// and whether it was read may differ.
    /// </summary>
    internal bool StillAsks(Post asked)
    {
        if (ReferenceEquals(this, asked)) return true;
        if (State != asked.State || (Asks && Resolved is null != asked.Resolved is null)) return false;
        // The page is compared by itself, by its hash: its text is only in the file once that has it.
        return HtmlHash == asked.HtmlHash && Said(this) == Said(asked);

        string Said(Post p) => JsonSerializer.Serialize(p with
        {
            Html = null, From = asked.From, ReadAt = null, ClearedAt = null, SnoozedUntil = null, UpdatedAt = default, PostedAt = null, Pressed = null, Resolved = null,
            DismissedAt = null,
            Terminal = null, Actions = [.. p.Actions.Select(a => a.Effect.StartsWith(TerminalReference.Effect, StringComparison.Ordinal) ? a with { Effect = TerminalReference.Effect } : a)],
            Answer = null, Cwd = null, Repo = null, Routing = null, AskedBefore = null, Work = null, Handed = null,
            Surface = p.Surface is null ? null : p.Surface with { Placement = "" },
            Round = p.Round is null ? null : p.Round with
            {
                App = null, ExpiresAt = null, Bind = "", Pid = null, PidStart = null, WithdrawReason = null, OfAgent = false,
            },
        }, PostStore.Json);
    }

    private sealed record PageFacts(string Hash, int Bytes);
    /// <summary>By the page's own string, so a post copied with a new state does not hash 16 MB again, and one with a new page does.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, PageFacts> Facts = [];
    private static PageFacts FactsOf(string html) => Facts.GetValue(html, static h =>
    {
        var utf8 = Encoding.UTF8.GetBytes(h);
        return new PageFacts(Pages.PageUploads.HashOf(utf8), utf8.Length);
    });

    /// <summary>
    /// Its own page, when the file holds that apart from the row (<see cref="PostStore.MaxPageInRow"/>): <see cref="Html"/> is null then,
    /// and <see cref="PostStore.HtmlOf"/> reads it. An <see cref="Html"/> that is set is the page, whatever this says.
    /// </summary>
    [JsonIgnore]
    public SavedPage? SavedPage { get; init; }

    /// <summary>Whether it has a page of its own, in memory or in the file.</summary>
    [JsonIgnore]
    public bool HasHtml => Html is not null || SavedPage is not null;

    /// <summary>SHA-256 of its page: what a window asks for the page by (<c>page.read</c>).</summary>
    [JsonIgnore]
    public string? HtmlHash => Html is null ? SavedPage?.Hash : FactsOf(Html).Hash;

    /// <summary>The size of its page in UTF-8 bytes.</summary>
    [JsonIgnore]
    public int HtmlBytes => Html is null ? SavedPage?.Bytes ?? 0 : FactsOf(Html).Bytes;

    /// <summary>What it costs the store's byte bound (a surface's page is counted once per page, by the store).</summary>
    [JsonIgnore]
    public int Bytes => Encoding.UTF8.GetByteCount(Body ?? "") + HtmlBytes
        + Encoding.UTF8.GetByteCount(Title ?? "") + Encoding.UTF8.GetByteCount(Summary ?? "")
        + (Ask?.Options.Sum(o => o.Bytes) ?? 0)
        + (Surface is { } s ? Encoding.UTF8.GetByteCount(s.Data.GetRawText()) + Encoding.UTF8.GetByteCount(s.Actions.GetRawText()) : 0)
        + (Round?.Questions?.Sum(q => Encoding.UTF8.GetByteCount(q.Prompt ?? "") + 128
            + q.Options.Sum(o => Encoding.UTF8.GetByteCount(o.Label) + Encoding.UTF8.GetByteCount(o.Detail ?? "") + 64)) ?? 0)
        + Encoding.UTF8.GetByteCount(Round?.Path ?? "")
        + Encoding.UTF8.GetByteCount(Answer?.Text ?? "")
        + (Answer?.Values is { } v ? Encoding.UTF8.GetByteCount(v.GetRawText()) : 0) + 256;
}
