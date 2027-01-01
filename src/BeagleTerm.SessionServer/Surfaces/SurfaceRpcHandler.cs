using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// <c>surface.*</c> — programs asking BeagleTerm to show something richer than text, and the user's
/// answers going back to them (docs/features/surfaces.md).
///
/// <para>
/// An emitter posts as itself (<see cref="SurfaceOwner"/>: a terminal, or an <c>/acp</c> chat), which the daemon knows from its
/// token (<see cref="CallerIdentity"/>); an <c>as</c> it sends is only checked against that, so one
/// cannot post, update, close or read the events of another's surfaces. The daemon fills
/// the emitter's name itself, so a surface always shows who posted it. Windows subscribe with
/// <c>surface.list {subscribe:true, window:true}</c> and receive <c>surface.changed</c> /
/// <c>surface.removed</c>; only a window reports what the user did (<c>surface.action</c>, which
/// queues an event the emitter collects with <c>surface.waitEvent</c>) or dismisses on the user's
/// behalf (<c>by:"user"</c>).
/// </para>
/// <para>
/// A surface whose owner has gone has nobody left to close it: anyone may (<see cref="HandleClose"/>),
/// and the store bounds how many it keeps and for how long (<see cref="SurfaceStore.MaxEnded"/>).
/// </para>
/// <para>
/// The daemon never acts on an <c>open</c> or <c>command</c> effect — those are the GUI's, and a
/// <c>command</c> is only ever typed into the owner's terminal after the user presses a key. A chat has none: it is refused.
/// </para>
/// </summary>
internal sealed partial class SurfaceRpcHandler : RpcHandlerBase
{
    internal const int MaxIdChars = 64;
    /// <summary>The most closed questions <c>surface.archiveList</c> returns (the post store bounds what is kept).</summary>
    internal const int MaxArchived = 1000;
    internal const int MaxTitleChars = 200;
    internal const int MaxLabelChars = 80;
    internal const int MaxTargetChars = 2048;
    internal const int MaxCommandChars = 1024;
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    internal static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "markdown", "table", "chart", "form", "list", "progress", "frame",
        // A PowerShell command offered as a parameter form in the window (data.command or data.line).
        "command",
    };

    internal static readonly HashSet<string> Placements = new(StringComparer.Ordinal)
    {
        "inline", "pinned", "panel", "overlay",
    };

    private static readonly HashSet<string> States = new(StringComparer.Ordinal) { "fresh", "stale" };

    /// <summary>The carriers a caller of the RPC may claim. <c>osc</c> is the daemon's own.</summary>
    private static readonly HashSet<string> RpcCarriers = new(StringComparer.Ordinal) { "mcp", "rpc", PromptCarrier };

    /// <summary>
    /// A command at the person's own prompt (<c>tbl</c>), which is gone when the user acts on its table: a dismissal is not
    /// queued for its terminal, where nobody would read it and it would take the room of an agent's answers.
    /// </summary>
    internal const string PromptCarrier = "prompt";

    /// <summary>The live terminal a name or id means.</summary>
    private readonly Func<string, MessageRpcHandler.Peer?> _resolve;

    /// <summary>An <c>/acp</c> chat begins waiting on the user (<see cref="AcpRpcHandler.BeginUserWait"/>).</summary>
    internal Func<string, string, string, Task, Action?>? WaitOnChat { get; set; }

    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();

    internal SurfaceStore Store { get; }

    /// <summary>Asks the user in the window, on a surface of the terminal concerned (<see cref="OwnershipGuard"/>).</summary>
    internal UserConsent Consent { get; }

    /// <summary>
    /// The one answer path (<see cref="Posts.AnswerDelivery"/>): every user act on a surface is delivered through it, and
    /// a surface its emitter waits on becomes a post there (open, then answered, dismissed or withdrawn) — what the
    /// review archive used to keep. The daemon wires the shared one; a handler built alone gets a private post store.
    /// </summary>
    internal Posts.AnswerDelivery Delivery { get; set; }

    /// <summary>Who keeps the files attached to answers; null: this daemon takes none.</summary>
    internal Posts.IAnswerFileSource? FileSource { get; set; }

    /// <summary>
    /// Questions a part of the daemon asks the user on a surface, besides consent's own: posted with the consent
    /// carrier, so no emitter can update or close them, and registered here by an id PREFIX with the code that
    /// answers them — (owner, id, action id, or null for the window's dismiss) → whether it was one of its
    /// questions. The prefix is reserved: no client may post under it. Consent answers only what none of these
    /// claimed. A component registers itself here; this handler never names one (the in-process form of a
    /// plugin's own surface questions, docs/design/plugin-architecture.md §4.7). Disposing the result
    /// unregisters it.
    /// </summary>
    internal IDisposable RegisterDaemonQuestions(string idPrefix, Func<string, string, string?, bool> answer)
    {
        ArgumentException.ThrowIfNullOrEmpty(idPrefix);
        // The web host refuses a phone's surface.action on any id in this namespace (an approve-scope act,
        // src/BeagleTerm.Web/DeviceGate.cs): a question outside it would be answerable from a phone.
        if (!idPrefix.StartsWith(DaemonQuestionNamespace, StringComparison.Ordinal))
            throw new ArgumentException($"A daemon question's id prefix must start with '{DaemonQuestionNamespace}'", nameof(idPrefix));
        ArgumentNullException.ThrowIfNull(answer);
        var entry = new DaemonQuestions(idPrefix, answer);
        lock (_daemonQuestionsLock) _daemonQuestions = [.. _daemonQuestions, entry];
        return new Unregister(() => { lock (_daemonQuestionsLock) _daemonQuestions = [.. _daemonQuestions.Where(q => q != entry)]; });
    }

    /// <summary>Every session-server question's surface id starts with this (consent's included).</summary>
    public const string DaemonQuestionNamespace = "beagle-";

    private sealed record DaemonQuestions(string Prefix, Func<string, string, string?, bool> Answer);

    private sealed class Unregister(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }

    private readonly object _daemonQuestionsLock = new();
    /// <summary>Replaced whole under the lock, read without it.</summary>
    private volatile DaemonQuestions[] _daemonQuestions = [];

    private bool IsDaemonQuestionId(string id) => _daemonQuestions.Any(q => id.StartsWith(q.Prefix, StringComparison.Ordinal));

    private bool TryAnswerDaemonQuestion(string ownerId, string id, string? actionId)
    {
        foreach (var q in _daemonQuestions)
            if (id.StartsWith(q.Prefix, StringComparison.Ordinal) && q.Answer(ownerId, id, actionId)) return true;
        return false;
    }

    /// <summary>The terminal a surface names as the one it is about (<see cref="TerminalReference"/>).</summary>
    internal Func<string, TerminalReference.Answer> LocateTerminal { get; set; } = TerminalReference.Answer.Unknown;

    /// <summary>The repository a directory is in (the daemon's shared cache when wired). Never throws.</summary>
    internal Func<string?, BeagleTerm.Capabilities.RepoIdentity> ResolveRepo { get; set; } = SafeResolve;

    public SurfaceRpcHandler(Func<string, MessageRpcHandler.Peer?> resolve, SurfaceStore? store = null,
        Posts.PostStore? posts = null)
    {
        _resolve = resolve;
        Store = store ?? new SurfaceStore();
        Delivery = new Posts.AnswerDelivery(Store, posts ?? new Posts.PostStore(null)) { SurfacePostClosed = Archived, QuestionSettled = SettleUserWait };
        Delivery.CwdOf = CwdOfOwner;
        // After a live upgrade the window that was there counts until it is back.
        Consent = new UserConsent(Store) { HasWindow = () => Store.HasWindow || _subscribers.Values.Any(c => c.IsWindow) };
        Store.AnsweredOver = () => Delivery.CloseAnswered();
        Store.Changed = r =>
        {
            // As it stands when it is said: another client may have changed or closed it since.
            Announcements.Say(() =>
            {
                if (Store.Get(r.OwnerProcessId, r.Id) is { } now) BroadcastChanged(now);
            });
            // A question redrawn while it waits on the user: its post shows what it shows now.
            if (r.Review is { State: SurfaceReview.Pending }) Delivery?.Refreshed(r);
            // A question its emitter finished without an answer: its open post shows the end and closes, as withdrawn.
            else if (r.Finished) Delivery?.Finished(r);
        };
        Store.Removed = (owner, id, reason) => Announcements.Say(() =>
        {
            if (Store.Get(owner, id) is null) Broadcast("surface.removed", new { ownerProcessId = owner, id, reason });
        });
        Register("surface.post", RpcWork.Plumbing, HandlePost);
        Register("surface.publish", RpcWork.Plumbing, HandlePublish);
        Register("surface.update", RpcWork.Plumbing, HandleUpdate);
        Register("surface.close", RpcWork.Plumbing, async (client, request, ct) =>
        {
            using (Posts.PostStore.ActAs(ClientKinds.Of(client)))
                await HandleClose(client, request, ct);
        });
        Register("surface.list", RpcWork.Plumbing, HandleList);
        // The post a surface's answer resolves records the client it was given on (Posts.PostStore.ActingOn).
        Register("surface.action", RpcWork.Plumbing, async (client, request, ct) =>
        {
            using (Posts.PostStore.ActAs(ClientKinds.Of(client)))
                await HandleAction(client, request, ct);
        });
        Register("surface.waitEvent", RpcWork.Plumbing, HandleWaitEvent);
        RegisterPicks();
        Register("surface.ack", RpcWork.Plumbing, HandleAck);
        RegisterPages();
        Register("surface.archiveList", RpcWork.Plumbing, HandleArchiveList);
        Register("surface.archiveGet", RpcWork.Plumbing, HandleArchiveGet);
    }

    private static BeagleTerm.Capabilities.RepoIdentity SafeResolve(string? cwd)
    {
        try { return Capabilities.RepoIdentityResolver.Resolve(cwd); }
        catch (Exception ex)
        {
            ServerLog.Log($"surface: repo identity read failed ({ex.GetType().Name})");
            return BeagleTerm.Capabilities.RepoIdentity.Failed;
        }
    }

    /// <summary>
    /// The user answered a surface (pressed one of its event actions): its owner terminal's id. What
    /// <see cref="InboxFollow.Answered"/> hears — answering an agent's question here is answering the agent.
    /// A consent question is not the asker's: it is not reported.
    /// </summary>
    internal Action<string>? Answered
    {
        get => Delivery.Answered;
        set => Delivery.Answered = value;
    }

    /// <summary>
    /// Puts this handler's answers on the daemon's post store (the one shared with <c>post.*</c>): returns the delivery,
    /// which the post handler uses too, so there is one answer path.
    /// </summary>
    internal Posts.AnswerDelivery UsePosts(Posts.PostStore posts)
    {
        Delivery = new Posts.AnswerDelivery(Store, posts)
        {
            SurfacePostClosed = Archived, Answered = Delivery.Answered, QuestionSettled = SettleUserWait, CwdOf = CwdOfOwner,
        };
        return Delivery;
    }

    /// <summary>
    /// A question of <paramref name="ownerId"/>'s in <paramref name="thread"/> was answered, withdrawn or closed: its
    /// terminal stops waiting on the user for it now (<see cref="ManagedProcess.SettleUserWait"/>).
    /// </summary>
    private void SettleUserWait(string ownerId, string thread)
    {
        if (_resolve(ownerId) is { } owner) owner.Process.SettleUserWait(thread);
    }

    /// <summary>The owner process has gone (exit or prune). Wired from <see cref="ProcessRpcHandler.ProcessGone"/>.</summary>
    internal void OnProcessGone(string processId)
    {
        Consent.ForgetProcess(processId);
        // What it asked can no longer take an answer: its posts are resolved, kept as the record, before the store drops it.
        Delivery.FileAnswers(processId);
        Delivery.OwnerGone(processId);
        Store.OwnerGone(processId);
    }

    // ---- reviews ------------------------------------------------------------------------------

    /// <summary>A question's post closed: an older window's review archive hears it as an entry (<c>surface.archived</c>).</summary>
    private void Archived(Posts.Post p)
    {
        ServerLog.Log($"surface: review {p.From.ProcessId}/{p.AnswerThread} {ArchiveOutcome(p)} → post {p.Id}");
        Broadcast("surface.archived", new { entry = ArchiveWire(p, withData: false) });
    }

    /// <summary>Posts that left the store (over the cap): an older window's review archive drops them.</summary>
    internal void ArchiveRemoved(IReadOnlyList<string> ids, string reason) =>
        Broadcast("surface.archiveRemoved", new { archiveIds = ids, reason });

    /// <summary>What the review archive called the way a question ended.</summary>
    internal static string ArchiveOutcome(Posts.Post p) => p.State switch
    {
        Posts.Post.Answered => "submitted",
        Posts.Post.Dismissed => "dismissed",
        _ => "withdrawn",
    };

    /// <summary>Whether a post is what the review archive listed: a surface's question, closed or past answering.</summary>
    internal static bool IsArchived(Posts.Post p) => p.Surface is not null && (p.State != Posts.Post.Open || p.Resolved is not null);

    private SurfaceReview NewReview(SurfaceOwner owner)
    {
        var cwd = owner.Cwd;
        BeagleTerm.Capabilities.RepoIdentity? repo = null;
        if (cwd is not null)
        {
            try { repo = ResolveRepo(cwd); }
            catch (Exception ex)
            {
                ServerLog.Log($"surface: repo identity read for a review failed ({ex.GetType().Name})");
                repo = BeagleTerm.Capabilities.RepoIdentity.Failed;
            }
        }
        return new SurfaceReview(SurfaceReview.Pending, DateTime.UtcNow, cwd, repo);
    }

    /// <summary>The live terminal or chat with this id, or null.</summary>
    private SurfaceOwner? OwnerOf(string id) =>
        AgentChatCallers.Of(id) is { } chat ? SurfaceOwner.Of(chat, WaitOnChat) : _resolve(id) is { } terminal ? SurfaceOwner.Of(terminal) : null;

    private string? CwdOfOwner(string ownerId) => OwnerOf(ownerId)?.Cwd;

    internal object ArchiveWire(Posts.Post p, bool withData) => new
    {
        archiveId = p.Id,
        id = p.Surface?.Id ?? p.AnswerThread,
        ownerProcessId = p.From.ProcessId,
        emitter = new { processId = p.From.ProcessId, name = p.From.Name, paneId = p.From.PaneId },
        kind = p.Surface?.Kind,
        title = p.Title,
        outcome = ArchiveOutcome(p),
        actionId = p.Answer?.ActionId,
        actionLabel = p.Answer?.Label ?? Posts.AnswerDelivery.LabelOf(p, p.Answer?.ActionId),
        values = p.Answer?.Values,
        data = withData && p.Surface is { } s ? Delivery.Posts.DataWithPage(s) : (JsonElement?)null,
        cwd = p.Cwd,
        repo = p.Repo,
        askedAt = p.CreatedAt.ToString("O"),
        closedAt = (p.Answer?.At ?? p.Resolved?.At ?? p.UpdatedAt).ToString("O"),
        saved = Delivery.Posts.IsPersistent,
    };

    /// <summary>
    /// <c>surface.archiveList {limit?}</c>: closed reviews, newest first, without the question's
    /// content (fetch one with <c>surface.archiveGet</c>). Read-only; any authenticated client.
    /// </summary>
    private async Task HandleArchiveList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var limit = Math.Clamp(GetIntParam(request, "limit") ?? MaxArchived, 1, MaxArchived);
        await client.ReplyAsync(request, new
        {
            entries = Delivery.Posts.List(limit: limit, filter: IsArchived).Select(p => ArchiveWire(p, withData: false)).ToArray(),
            persistent = Delivery.Posts.IsPersistent,
            maxEntries = MaxArchived,
        }, ct);
    }

    /// <summary><c>surface.archiveGet {archiveId}</c>: one closed review with what it asked.</summary>
    private async Task HandleArchiveGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("archiveId");
        if (!IsCleanId(id) || Delivery.Posts.Get(id!) is not { } post || !IsArchived(post))
        {
            await RefuseAsync(client, request, new("No such review", new { reason = "no-review" }), ct);
            return;
        }
        await client.ReplyAsync(request, new { entry = ArchiveWire(post, withData: true) }, ct);
    }

    /// <summary>Clients subscribed to surface changes now (tests).</summary>
    internal int SubscriberCountForTest => _subscribers.Count;

    internal Announcements Announcements { get; } = new("surfaces");

    /// <summary>A string's size in UTF-8 bytes — what every surface limit is stated in.</summary>
    private static int Utf8(string? s) => s is null ? 0 : Encoding.UTF8.GetByteCount(s);

    internal void CleanupClient(string clientId)
    {
        if (_subscribers.TryRemove(clientId, out var left) && left.IsLocalWindow) Store.PicksMoved();
        _pageReaders.TryRemove(clientId, out _);
        Pages.ClientGone(clientId);
        Consent.ForgetClient(clientId);
    }

    private void Broadcast(string method, object payload)
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    // ---- wire ---------------------------------------------------------------------------------

    /// <summary><paramref name="light"/>: a large page is named (<c>data.page {hash, bytes}</c>) and not carried.</summary>
    internal static object Wire(SurfaceRecord r, bool light = false) => new
    {
        id = r.Id,
        ownerProcessId = r.OwnerProcessId,
        emitter = new { processId = r.Emitter.ProcessId, name = r.Emitter.Name, paneId = r.Emitter.PaneId },
        carrier = r.Carrier,
        kind = r.Kind,
        title = r.Title,
        placement = r.Placement,
        terminal = r.Terminal?.Wire(),
        data = light ? LightData(r) : r.Data,
        actions = r.Actions.Select(a => new
        {
            id = a.Id, label = a.Label, key = a.Key, style = a.Style,
            effect = new { type = a.Effect.Type, target = a.Effect.Target, command = a.Effect.Command },
        }).ToArray(),
        state = r.State,
        seq = r.Seq,
        updatedAt = r.UpdatedAt.ToString("O"),
        review = r.Review is { } v
            ? new { state = v.State, since = v.Since.ToString("O"), cwd = v.Cwd, repo = v.Repo }
            : null,
        published = r.Published,
        pick = r.Pick is { } p ? new { id = p.Id, state = p.State, rows = p.Rows } : null,
        chosen = r.Chosen is { } c ? new { actionId = c.ActionId, at = c.At.ToString("O") } : null,
        keep = r.Keep,
    };

    private static object EventWire(SurfaceEvent e) => new
    {
        eventId = e.EventId, surfaceId = e.SurfaceId, type = e.Type, actionId = e.ActionId, values = e.Values,
        at = e.At.ToString("O"), withheld = e.Withheld,
    };

    // ---- validation ---------------------------------------------------------------------------

    internal sealed record Refusal(string Message, object Data);

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, Refusal refusal, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message, refusal.Data, ct);

    internal static bool IsCleanId(string? s) =>
        s is { Length: > 0 and <= MaxIdChars } && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    private static string? CleanText(string? s, int max)
    {
        if (s is null) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    /// <summary>Parses <c>actions</c>. Null actions is an empty list; anything malformed refuses.</summary>
    internal static (List<SurfaceAction>? Actions, string? Error) ParseActions(JsonElement? el)
    {
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return ([], null);
        if (el.Value.ValueKind != JsonValueKind.Array) return (null, "'actions' must be an array");
        if (el.Value.GetArrayLength() > SurfaceStore.MaxActions) return (null, "too many actions");
        var list = new List<SurfaceAction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in el.Value.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) return (null, "each action must be an object");
            var id = Str(a, "id");
            if (!IsCleanId(id) || !seen.Add(id!)) return (null, "each action needs a unique clean 'id'");
            var label = CleanText(Str(a, "label"), MaxLabelChars);
            if (string.IsNullOrEmpty(label)) return (null, $"action '{id}' needs a 'label'");
            var key = Str(a, "key") is { Length: > 0 and <= 32 } k && !k.Any(char.IsControl) ? k : null;
            var style = Str(a, "style") is "primary" or "danger" or "default" ? Str(a, "style") : null;

            SurfaceEffect effect;
            if (a.TryGetProperty("effect", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var type = Str(e, "type") ?? "event";
                switch (type)
                {
                    case "event":
                        effect = new("event", null, null);
                        break;
                    case "open":
                        var target = Str(e, "target");
                        if (string.IsNullOrEmpty(target) || target.Length > MaxTargetChars || target.Any(char.IsControl))
                            return (null, $"action '{id}': 'open' needs a 'target'");
                        effect = new("open", target, null);
                        break;
                    case "command":
                        var command = Str(e, "command");
                        if (string.IsNullOrEmpty(command) || command.Length > MaxCommandChars
                            || command.Any(c => char.IsControl(c) && c != '\t'))
                            return (null, $"action '{id}': 'command' needs a single-line 'command'");
                        effect = new("command", null, command);
                        break;
                    default:
                        return (null, $"action '{id}': effect type must be event, open or command");
                }
            }
            else effect = new("event", null, null);
            list.Add(new SurfaceAction(id!, label, key, effect, style));
        }
        return (list, null);
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Checks <c>data</c> against what a kind needs. Shape beyond this is the renderer's to tolerate.</summary>
    internal static string? CheckData(string kind, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return "'data' must be an object";
        switch (kind)
        {
            case "markdown":
                if (Str(data, "markdown") is null) return "markdown needs data.markdown";
                break;
            case "frame":
                if (Str(data, "html") is null) return "frame needs data.html, or a page uploaded in parts (page.begin)";
                break;
            case "table":
                if (!data.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
                    return "table needs data.rows";
                break;
            case "chart":
                if (!data.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Array)
                    return "chart needs data.series";
                break;
            case "form":
                if (!data.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
                    return "form needs data.fields";
                break;
            case "command":
                if (Str(data, "command") is not { Length: > 0 and <= MaxCommandChars } && Str(data, "line") is not { Length: > 0 and <= 16384 })
                    return "command needs data.command (a command name) or data.line (a command line to prefill from)";
                break;
            case "list":
                if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    return "list needs data.items";
                break;
        }
        return null;
    }

    private static Refusal? PutRefusal(SurfaceStore.PutResult result, SurfaceRecord record) => result switch
    {
        SurfaceStore.PutResult.Ok => null,
        SurfaceStore.PutResult.TooLarge => new(TooLargeText(record), new
        {
            reason = "too-large", bytes = record.Bytes, limitBytes = SurfaceStore.LimitOf(record), maxBytes = SurfaceStore.MaxPayloadBytes, maxFrameBytes = SurfaceStore.MaxFrameBytes,
            maxPublishedBytes = SurfaceStore.MaxPublishedBytes, maxPageBytes = PageUploads.MaxPageBytes,
        }),
        SurfaceStore.PutResult.TooMany => new("Too many surfaces for this process",
            new { reason = "too-many", max = SurfaceStore.MaxPerOwner }),
        SurfaceStore.PutResult.RateLimited => new("Surfaces are being posted too fast",
            new { reason = "rate-limited", perSecond = SurfaceStore.RatePerSecond }),
        SurfaceStore.PutResult.Closed => new("The owner has exited", new { reason = "owner-gone" }),
        _ => new("The surface store is full", new { reason = "store-full" }),
    };

    /// <summary>
    /// The terminal or chat the caller acts as: the one its token proves (an <c>as</c> naming another is
    /// refused), or for a window the terminal it names. Nobody but a chat itself acts as it. Anyone else owns nothing.
    /// </summary>
    private async Task<SurfaceOwner?> OwnerAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var who = request.GetStringParam("as");
        if (who is { Length: > MessageRpcHandler.MaxAddressChars } || who?.Any(char.IsControl) == true) who = "\u0000";
        var caller = CallerIdentity.Of(client, request);
        CallerIdentity.Refusal? refused;
        if (AgentChatCallers.Of(caller.ProcessId) is { } chat)
        {
            if (string.IsNullOrEmpty(who) || who == chat.Id)
            {
                Store.RunsAgain(chat.Id);
                return SurfaceOwner.Of(chat, WaitOnChat);
            }
            refused = CallerIdentity.NotYou;
        }
        else
        {
            (var terminal, refused) = CallerIdentity.Self(caller, who, _resolve, p => p.Id);
            if (terminal is not null) return SurfaceOwner.Of(terminal);
        }
        await RefuseAsync(client, request, new(refused!.Message, new { reason = refused.Reason }), ct);
        return null;
    }

    /// <summary>
    /// Stores a surface of <paramref name="owner"/>'s. One whose owner ended since it proved itself is not left up: that end took down
    /// what was there then, and no other comes (tests/Statewalk/models/checked/answer-on-a-surface.kdl, <c>putLate</c>).
    /// </summary>
    private (SurfaceStore.PutResult Result, SurfaceRecord Stored) Put(SurfaceOwner owner, SurfaceRecord record, bool update = false)
    {
        var put = Store.PutAndGet(record, update: update);
        return put.Result == SurfaceStore.PutResult.Ok && EndedMeanwhile(owner) ? (SurfaceStore.PutResult.Closed, put.Stored) : put;
    }

    /// <summary>
    /// Whether <paramref name="owner"/> has ended since it proved itself. Its end cleared what was there then, so what came after
    /// is cleared here: its surfaces and its waits. A post made meanwhile looks for its surface itself (<see cref="Posts.AnswerDelivery.Opened"/>).
    /// </summary>
    private bool EndedMeanwhile(SurfaceOwner owner)
    {
        // A terminal handed to another daemon is not here either, and has not ended: its token still stands.
        if (OwnerOf(owner.Id) is not null || ProcessTokens.IsIssued(owner.Id)) return false;
        Delivery.FileAnswers(owner.Id);
        Store.OwnerGone(owner.Id);
        return true;
    }

    private static Task NoSurfaceAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        RefuseAsync(client, request, new("No such surface", new { reason = "no-surface" }), ct);

    /// <summary>A wait on a page that is not up any more would ask nobody.</summary>
    private static Task ClosedItselfAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        RefuseAsync(client, request, new("The user answered that page and it has closed: post it again to ask something new",
            new { reason = "answered-closed" }), ct);

    /// <summary>A published widget changes only by being published again, so its document stays the validated one.</summary>
    private static Task PublishedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        RefuseAsync(client, request, new("That id is a published widget: publish it again to change it",
            new { reason = "published" }), ct);

    private static Task WindowOnlyAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        RefuseAsync(client, request, new("Only the user's window can do that", new { reason = "window-only" }), ct);

    // ---- surface.post / update ----------------------------------------------------------------

    private async Task HandlePost(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerAsync(client, request, ct) is not { } owner) return;
        var carrier = request.GetStringParam("carrier") ?? "rpc";
        // A table made at the prompt is only ever published: its dismissal tells nobody, and a post's asker would wait on.
        if (carrier == PromptCarrier || !RpcCarriers.Contains(carrier))
        {
            await RefuseAsync(client, request, new("Unknown carrier", new { reason = "bad-carrier" }), ct);
            return;
        }
        if (request.GetStringParam("id") is { } postId
            && (postId.StartsWith(UserConsent.IdPrefix, StringComparison.Ordinal)
                || IsDaemonQuestionId(postId)
                || Store.Get(owner.Id, postId) is { } existing && UserConsent.IsConsent(existing)))
        {
            await RefuseAsync(client, request, new("That id is reserved", new { reason = "bad-id" }), ct);
            return;
        }
        if (Store.Get(owner.Id, request.GetStringParam("id") ?? "") is { Published: true })
        {
            await PublishedAsync(client, request, ct);
            return;
        }
        var (data, pageRefused) = WithPage(client, request, request.GetStringParam("kind"), null);
        if (pageRefused is not null)
        {
            await RefuseAsync(client, request, pageRefused, ct);
            return;
        }
        var outcome = Build(owner, carrier, request.GetStringParam("id"), request.GetStringParam("kind"),
            request.GetStringParam("title"), request.GetStringParam("placement"), data,
            request.GetParam("actions"), request.GetStringParam("state"), Store.Get(owner.Id, request.GetStringParam("id") ?? ""),
            keep: request.GetStringParam("keep"));
        if (outcome.Refusal is { } bad)
        {
            await RefuseAsync(client, request, bad, ct);
            return;
        }
        var about = TerminalReference.Read(request.GetParam("terminal"), LocateTerminal);
        if (about.Error is not null)
        {
            await RefuseAsync(client, request, new(about.Error, new { reason = about.Reason }), ct);
            return;
        }
        var (put, stored) = Put(owner, outcome.Record! with { Terminal = about.Terminal });
        if (PutRefusal(put, stored) is { } refusal)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        Pages.Used(request.GetStringParam("page"));
        Store.DropValues(owner.Id, stored.Id);
        ServerLog.Log($"surface.post: {owner.Id}/{stored.Id} kind={stored.Kind} placement={stored.Placement} bytes={stored.Bytes}");
        await client.ReplyAsync(request, new { surface = Wire(stored, light: true) }, ct);
    }

    /// <summary>
    /// <c>surface.publish {as?, name, document, carrier?, pick?}</c>: a published widget (<see cref="PublishedWidget"/>).
    /// The owner is the process the caller's token proves, exactly as for <c>surface.post</c>; the name is
    /// the surface id, so publishing the same name again replaces it in place (its <c>seq</c> rises and the
    /// window redraws the same card). The document is validated and rebuilt here; the window only renders
    /// it. Removing one is <c>surface.close {id: name}</c>, by its owner, the user, or anyone once the
    /// owner has gone. A name already used by an ordinary surface of the same owner is refused, and an
    /// ordinary post or update cannot overwrite a published one.
    /// </summary>
    private async Task HandlePublish(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerAsync(client, request, ct) is not { } owner) return;
        var carrier = request.GetStringParam("carrier") ?? "rpc";
        if (!RpcCarriers.Contains(carrier))
        {
            await RefuseAsync(client, request, new("Unknown carrier", new { reason = "bad-carrier" }), ct);
            return;
        }
        var name = request.GetStringParam("name");
        if (!IsCleanId(name) || name!.StartsWith(UserConsent.IdPrefix, StringComparison.Ordinal) || IsDaemonQuestionId(name))
        {
            await RefuseAsync(client, request, new("'name' must be 1-64 letters, digits, '-', '_', '.' or ':'",
                new { reason = "bad-id" }), ct);
            return;
        }
        var prior = Store.Get(owner.Id, name);
        if (prior is { Published: false })
        {
            await RefuseAsync(client, request, new("That name is one of your surfaces, not a published widget",
                new { reason = "name-taken" }), ct);
            return;
        }
        var doc = PublishedWidget.Sanitize(request.GetParam("document"));
        if (doc.Error is { } docError)
        {
            await RefuseAsync(client, request, new(docError, new { reason = "bad-document" }), ct);
            return;
        }
        // A republish may change the kind (a table that becomes a chart): the same card redraws as it.
        if (prior is not null && prior.Kind != doc.Kind) prior = null;
        var outcome = Build(owner, carrier, name, doc.Kind, doc.Title, "panel", doc.Data, doc.Actions,
            request.GetStringParam("state"), prior);
        if (outcome.Refusal is { } bad)
        {
            await RefuseAsync(client, request, bad, ct);
            return;
        }
        var picks = request.GetParam("pick") is { ValueKind: JsonValueKind.True };
        if (picks && PickRefusal(outcome.Record!) is { } noPick)
        {
            await RefuseAsync(client, request, noPick, ct);
            return;
        }
        var (put, stored) = Put(owner, outcome.Record! with { Published = true, Pick = picks ? SurfaceStore.NewPick() : null });
        if (PutRefusal(put, stored) is { } refusal)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        ServerLog.Log($"surface.publish: {owner.Id}/{stored.Id} kind={stored.Kind} bytes={stored.Bytes}");
        await client.ReplyAsync(request, new { surface = Wire(stored, light: true), window = Store.HasWindow }, ct);
    }

    /// <summary>
    /// A partial update from the emitter: any of title, data, actions, state, placement. The kind
    /// cannot change; post a new id for that.
    /// </summary>
    private async Task HandleUpdate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerAsync(client, request, ct) is not { } owner) return;
        var id = request.GetStringParam("id");
        if (!IsCleanId(id) || Store.Get(owner.Id, id!) is not { } prior || UserConsent.IsConsent(prior))
        {
            await NoSurfaceAsync(client, request, ct);
            return;
        }
        if (prior.Published)
        {
            await PublishedAsync(client, request, ct);
            return;
        }
        var (data, pageRefused) = WithPage(client, request, prior.Kind, prior);
        if (pageRefused is not null)
        {
            await RefuseAsync(client, request, pageRefused, ct);
            return;
        }
        var outcome = Build(owner, prior.Carrier, id, prior.Kind,
            request.GetStringParam("title") ?? prior.Title,
            request.GetStringParam("placement") ?? prior.Placement,
            data ?? prior.Data,
            request.GetParam("actions") is { } a ? a : null,
            request.GetStringParam("state") ?? prior.State,
            prior,
            keepActions: request.GetParam("actions") is null, keep: request.GetStringParam("keep") ?? prior.Keep, pageOf: prior);
        if (outcome.Refusal is { } bad)
        {
            await RefuseAsync(client, request, bad, ct);
            return;
        }
        // Not named: it stays about the terminal it was about. A null says it is about the emitter's own again.
        var terminal = request.GetParam("terminal");
        var about = TerminalReference.Read(terminal, LocateTerminal);
        if (about.Error is not null)
        {
            await RefuseAsync(client, request, new(about.Error, new { reason = about.Reason }), ct);
            return;
        }
        var (put, stored) = Put(owner, outcome.Record! with { Terminal = terminal is null ? prior.Terminal : about.Terminal }, update: true);
        if (put == SurfaceStore.PutResult.PageGone)
        {
            // Closed or given another page since it was read above: what stands there now decides.
            await HandleUpdate(client, request, ct);
            return;
        }
        if (PutRefusal(put, stored) is { } refusal)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        // New content to act on is a new question; a title or a state ("Signing in...") is not.
        if (stored.Actions.Count > 0 && (!stored.SameData(prior) || !prior.Actions.SequenceEqual(stored.Actions)))
            Store.DropValues(owner.Id, stored.Id);
        await client.ReplyAsync(request, new { surface = Wire(stored, light: true) }, ct);
    }

    /// <param name="pageOf">The surface whose page on disk stays when <paramref name="data"/> brings none.</param>
    internal (SurfaceRecord? Record, Refusal? Refusal) Build(SurfaceOwner owner, string carrier,
        string? id, string? kind, string? title, string? placement, JsonElement? data, JsonElement? actions,
        string? state, SurfaceRecord? prior, bool keepActions = false, string? keep = null, SurfaceRecord? pageOf = null)
    {
        if (!IsCleanId(id))
            return (null, new("'id' must be 1-64 letters, digits, '-', '_', '.' or ':'", new { reason = "bad-id" }));
        if (kind is null || !Kinds.Contains(kind))
            return (null, new("Unknown surface kind", new { reason = "bad-kind", kinds = Kinds.Order().ToArray() }));
        if (prior is not null && prior.Kind != kind)
            return (null, new("A surface's kind cannot change; post a new id", new { reason = "kind-changed" }));
        if (kind == "frame" && carrier == "osc")
            return (null, new("A frame cannot come from an escape sequence", new { reason = "frame-not-allowed" }));
        placement ??= "panel";
        if (!Placements.Contains(placement))
            return (null, new("Unknown placement", new { reason = "bad-placement" }));
        state ??= "fresh";
        if (!States.Contains(state))
            return (null, new("'state' must be fresh or stale", new { reason = "bad-state" }));
        if (data is not { } d)
            return (null, new("Missing required 'data'", new { reason = "bad-data" }));
        var kept = pageOf is { PageOnShelf: true } && d.ValueKind == JsonValueKind.Object && Str(d, "html") is null ? pageOf : null;
        if (kept is null && CheckData(kind, d) is { } dataError)
            return (null, new(dataError, new { reason = "bad-data" }));

        List<SurfaceAction> parsed;
        if (keepActions && prior is not null) parsed = prior.Actions.ToList();
        else
        {
            var (list, error) = ParseActions(actions);
            if (error is not null) return (null, new(error, new { reason = "bad-actions" }));
            parsed = list!;
        }
        if (owner.IsChat && parsed.Any(a => a.Effect.Type == "command"))
            return (null, new("An agent chat has no terminal to type a command into: use an 'event' or 'open' action", new { reason = "bad-actions" }));

        // Bytes, as the limits it is held to are named (MaxPayloadBytes, MaxTotalBytes): counted in
        // chars, a payload of CJK or emoji text held up to three times what the store budgets.
        var page = kind == "frame" ? Str(d, "html") : null;
        var pageUtf8 = page is null ? null : Encoding.UTF8.GetBytes(page);
        var bytes = DataBytes(d, pageUtf8?.Length ?? kept?.PageBytes) + Utf8(title) + parsed.Sum(a => Utf8(a.Label) + Utf8(a.Effect.Target)
            + Utf8(a.Effect.Command) + 32);
        var record = new SurfaceRecord(id!, owner.Id, new SurfaceEmitter(owner.Id, owner.Name, owner.PaneId), carrier,
            kind, CleanText(title, MaxTitleChars), placement, d.Clone(), parsed, state, Store.NextSeq(), DateTime.UtcNow, bytes,
            PageHash: pageUtf8 is null ? kept?.PageHash : PageUploads.HashOf(pageUtf8), PageBytes: pageUtf8?.Length ?? kept?.PageBytes ?? 0,
            Keep: CleanText(keep, MaxTitleChars) is { Length: > 0 } reason ? reason : null);
        return (record, null);
    }

    // ---- surface.close / list -----------------------------------------------------------------

    /// <summary>
    /// Closes a surface. Three callers may, and the daemon tells them apart rather than taking the
    /// request's word for it:
    /// <list type="bullet">
    /// <item>the emitter closes its own (its token; <c>as</c> is only checked);</item>
    /// <item>the user's window closes ANY surface (<c>ownerProcessId</c> + <c>by:"user"</c>), which
    /// tells the emitter it was dismissed — <c>by:"user"</c> from anything but a window is refused;</item>
    /// <item>anyone authenticated closes a surface whose owner has GONE (<c>ownerProcessId</c>): a
    /// pinned card outlives its terminal on purpose, and nobody else is left to close it.</item>
    /// </list>
    /// A consent question (<see cref="UserConsent"/>) is the daemon's: the window's dismiss declines
    /// it, and nobody else closes it.
    /// </summary>
    private async Task HandleClose(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("id");
        var byUser = request.GetStringParam("by") == "user";
        var named = request.GetStringParam("ownerProcessId");
        string? ownerId;
        string reason;
        if (byUser)
        {
            if (!client.IsWindow) { await WindowOnlyAsync(client, request, ct); return; }
            ownerId = named;
            reason = "dismissed";
        }
        else if (named is not null && Store.IsOwnerGone(named))
        {
            ownerId = named;
            reason = "closed";
        }
        else
        {
            ownerId = (await OwnerAsync(client, request, ct))?.Id;
            reason = "closed";
        }
        if (ownerId is null) return;
        if (IsCleanId(id) && Store.Get(ownerId, id!) is { } record && UserConsent.IsConsent(record))
        {
            if (!byUser || (!TryAnswerDaemonQuestion(ownerId, id!, null)
                            && !Consent.TryAnswer(ownerId, id!, allow: false, by: DismissedBy(client))))
            { await NoSurfaceAsync(client, request, ct); return; }
            await client.ReplyAsync(request, new { closed = true, id, ownerProcessId = ownerId }, ct);
            return;
        }
        var closing = IsCleanId(id) ? Store.Get(ownerId, id!) : null;
        if (closing is not null) Delivery.FileAnswers(ownerId, closing.Id);
        // The user's dismissal goes the one answer path (the surface leaves, the emitter hears it, its post closes);
        // the emitter closing its own surface withdraws its question.
        if (closing is null || !(byUser && closing.Carrier != PromptCarrier ? Delivery.Dismiss(ownerId, id!) : Store.Remove(ownerId, id!, reason)))
        {
            await NoSurfaceAsync(client, request, ct);
            return;
        }
        if (!byUser) Delivery.Withdrawn(ownerId, id!);
        if (!byUser && named is not null && ownerId == named && Store.IsOwnerGone(named))
            ServerLog.Log($"surface.close: {named}/{id} closed for its gone owner by client {client.Id[..Math.Min(8, client.Id.Length)]}");
        await client.ReplyAsync(request, new { closed = true, id, ownerProcessId = ownerId }, ct);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // The GUI declares itself a window here as well as on desktop.subscribe: both are its first word
        // on a host, and only a window may answer for the user (surface.action, by:"user", consent).
        client.TryDeclareWindow(request);
        // It fetches a large page itself (page.read); a client that does not say so gets every page whole.
        var light = request.GetParam("pages") is { ValueKind: JsonValueKind.True };
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            if (light) _pageReaders[client.Id] = true;
            _subscribers[client.Id] = client;
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
            if (client.IsLocalWindow) Store.WindowSettled();
        }
        await client.ReplyAsync(request, new
        {
            surfaces = Store.List().Select(r => Wire(light ? r : Store.Whole(r), light)).ToArray(),
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    // ---- surface.action / waitEvent -----------------------------------------------------------

    /// <summary>
    /// The user pressed an action (or submitted a form, or a frame raised one). Only an <c>event</c>
    /// effect reaches the emitter; the GUI carries out the others itself and does not report them.
    /// A frame may raise an action it did not declare, under the reserved id <c>frame</c>.
    /// </summary>
    private async Task HandleAction(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // What the USER did: a terminal pressing its own (or another's) buttons would be an agent
        // answering for the user, which is exactly what a consent question must not allow. A window may say so on the
        // action itself (the web host's consent relay), as on surface.list; a terminal's connection never can.
        client.TryDeclareWindow(request);
        if (!client.IsWindow) { await WindowOnlyAsync(client, request, ct); return; }
        var ownerId = request.GetStringParam("ownerProcessId");
        var id = request.GetStringParam("id");
        var actionId = request.GetStringParam("actionId");
        if (ownerId is not null && IsCleanId(id) && ConsentSettled(ownerId, id!) is { } settled)
        {
            // First answer wins: another window, the phone or a double tap is told where, as the question's state.
            await RefuseAsync(client, request, settled, ct);
            return;
        }
        if (ownerId is null || !IsCleanId(id) || Store.Get(ownerId, id!) is not { } surface)
        {
            await RefuseAsync(client, request, new("No such surface", new { reason = "no-surface" }), ct);
            return;
        }
        if (surface.State == "closed")
        {
            await RefuseAsync(client, request, new("The surface is closed", new { reason = "closed" }), ct);
            return;
        }
        if (UserConsent.IsConsent(surface))
        {
            // A remote window (the user's phone, relayed by the web host) answers ONLY a UserConsent question, and only
            // with the web host's word that the device's user verified for THIS answer (a WebAuthn assertion bound to
            // the question and the decision): approvedBy names the device, and the answer is recorded with it. The
            // session server's other questions (overuse, auto-continue) are answered at the computer.
            if (!client.IsLocalWindow)
            {
                if (VerifiedDevice(request) is not { } device || !id!.StartsWith(UserConsent.IdPrefix, StringComparison.Ordinal)
                    || IsDaemonQuestionId(id) || actionId is not (UserConsent.AllowAction or UserConsent.DenyAction))
                {
                    await RefuseAsync(client, request, new("Answer this on the computer, or verify on the phone",
                        new { reason = "verification-required" }), ct);
                    return;
                }
                if (!Consent.TryAnswer(ownerId, id, actionId == UserConsent.AllowAction, by: $"device {device} (webauthn)"))
                {
                    await RefuseAsync(client, request, ConsentSettled(ownerId, id!) ?? new("No such action", new { reason = "no-action" }), ct);
                    return;
                }
                await client.ReplyAsync(request, new { delivered = true }, ct);
                return;
            }
            if (!TryAnswerDaemonQuestion(ownerId, id!, actionId)
                && (actionId is not (UserConsent.AllowAction or UserConsent.DenyAction)
                    || !Consent.TryAnswer(ownerId, id!, actionId == UserConsent.AllowAction)))
            {
                await RefuseAsync(client, request, ConsentSettled(ownerId, id!) ?? new("No such action", new { reason = "no-action" }), ct);
                return;
            }
            await client.ReplyAsync(request, new { delivered = true }, ct);
            return;
        }
        var declared = surface.Actions.FirstOrDefault(a => a.Id == actionId);
        var frameRaised = surface.Kind == "frame" && IsCleanId(actionId);
        if (declared is null && !frameRaised)
        {
            await RefuseAsync(client, request, new("No such action", new { reason = "no-action" }), ct);
            return;
        }
        if (declared is not null && declared.Effect.Type != "event")
        {
            await RefuseAsync(client, request, new("That action is not an event", new { reason = "not-an-event" }), ct);
            return;
        }
        var values = request.GetParam("values");
        if (values is { } v && Utf8(v.GetRawText()) > SurfaceStore.MaxValuesBytes)
        {
            await RefuseAsync(client, request, new("Values are too large",
                new { reason = "too-large", maxBytes = SurfaceStore.MaxValuesBytes }), ct);
            return;
        }
        if (Posts.AnswerFiles.Parse(request.GetParam("files")) is not { } references)
        {
            await RefuseAsync(client, request, new(Posts.AnswerFiles.BadMessage, new { reason = "bad-request" }), ct);
            return;
        }
        if (Posts.AnswerFiles.Forged(values))
        {
            await RefuseAsync(client, request, new(Posts.AnswerFiles.ReservedMessage, new { reason = "bad-request" }), ct);
            return;
        }
        // The answer is the emitter's now, through the one answer path: queued, its review submitted, its post
        // answered. A PART of an answer still being sent (an interview sketch's upload, `partial`) completes nothing.
        var partial = request.GetParam("partial") is { ValueKind: JsonValueKind.True };
#if STATEWALK_SEAMS
        StatewalkSeams.At("surface.action.checked");
#endif
        // Another press after one was given is the user changing their mind, and the window says so; without that it is a press too many.
        var change = request.GetParam("change") is { ValueKind: JsonValueKind.True } && declared is not null;
        Posts.AnswerFiles.Taking? files = null;
        if (references.Count > 0)
        {
            var questions = Posts.AnswerFiles.PageKeys(ownerId, id!, Delivery.Posts.OpenIn(ownerId, id!), values);
            files = partial ? null : FileSource?.TakeForAnswer(references, questions);
            if (files is null)
            {
                await RefuseAsync(client, request, new(Posts.AnswerFiles.GoneMessage, new { reason = Posts.AnswerFiles.GoneReason }), ct);
                return;
            }
            values = Posts.AnswerFiles.Into(values, files.Files);
        }
        using var held = files;
        var (result, answered) = Delivery.Deliver(ownerId, id!, actionId!, values, partial: partial, shown: surface, change: change);
        if (result == Posts.AnswerDelivery.Result.Changed)
        {
            if (Store.Get(ownerId, id!) is null)
            {
                await RefuseAsync(client, request, new("No such surface", new { reason = "no-surface" }), ct);
                return;
            }
            await RefuseAsync(client, request, new(Posts.PostRpcHandler.SupersededMessage, new { reason = Posts.PostRpcHandler.Superseded }), ct);
            return;
        }
        if (result == Posts.AnswerDelivery.Result.NotSaved)
        {
            await RefuseAsync(client, request, new(NotSavedMessage, new { reason = "not-saved" }), ct);
            return;
        }
        if (result == Posts.AnswerDelivery.Result.Answered)
        {
            if (Store.Get(ownerId, id!) is { Chosen: { } given, Review: null })
            {
                await RefuseAsync(client, request, new("You answered this already",
                    new { reason = "answer-given", actionId = given.ActionId, at = given.At.ToString("O") }), ct);
                return;
            }
            // First answer wins: told where it was given, as post.answer is, until the emitter posts the surface again.
            var first = Posts.PostRpcHandler.AlreadyAnswered(answered);
            await RefuseAsync(client, request, new(first.Message!, first.Data!), ct);
            return;
        }
        if (result == Posts.AnswerDelivery.Result.OwnerGone)
        {
            await RefuseAsync(client, request, new("The terminal that asked has ended, so nobody got this", new { reason = "owner-gone" }), ct);
            return;
        }
        if (result != Posts.AnswerDelivery.Result.Delivered)
        {
            await RefuseAsync(client, request, new("The terminal that asked has too many answers it has not read. Try again later",
                new { reason = "queue-full" }), ct);
            return;
        }
        files?.Given();
        ServerLog.Log($"surface.action: {ownerId}/{id} action={actionId}");
        var archiveId = answered?.Id;
        await client.ReplyAsync(request, new { delivered = true, archiveId }, ct);
    }

    /// <summary>
    /// A consent question that is already settled, as the refusal a later answer gets: <c>answered</c> with the client
    /// it was answered on, or <c>expired</c> (nobody answered in time, or the terminal went). Null while it is open.
    /// </summary>
    internal Refusal? ConsentSettled(string ownerProcessId, string id)
    {
        if (!id.StartsWith(UserConsent.IdPrefix, StringComparison.Ordinal) || Consent.SettledBy(ownerProcessId, id) is not { } by) return null;
        var on = UserConsent.OnOf(by);
        return on is null
            ? new Refusal("This question has ended", new { reason = "expired", on })
            : new Refusal($"Already answered {ClientKinds.Where(on)}", new { reason = "answered", on });
    }

    /// <summary>
    /// The paired device a remote window's consent answer names as verified (<c>approvedBy: {deviceId, method:
    /// "webauthn"}</c>, which the web host adds only after checking a fresh assertion), or null.
    /// </summary>
    private static string? VerifiedDevice(JsonRpcRequest request)
    {
        if (request.GetParam("approvedBy") is not { ValueKind: JsonValueKind.Object } by) return null;
        var method = by.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        var device = by.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return method == "webauthn" && device is { Length: > 2 and <= 64 } && device.StartsWith("d_", StringComparison.Ordinal)
               && device.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? device : null;
    }

    /// <summary>Who a dismissal of a consent question was, for the record.</summary>
    private static string DismissedBy(ServerClient client) =>
        client.WindowOrigin == WindowOrigin.Remote ? "remote window (dismissed)" : "window (dismissed)";

    /// <summary>What the user is told when their answer could not be written to disk, so it was not given.</summary>
    internal const string NotSavedMessage = "That computer could not save the answer (its disk may be full), so it was not sent. Try again";

    /// <summary>The ids a client acknowledges (<c>ack</c>, <c>ids</c>): null when absent, an error when malformed.</summary>
    private static (IReadOnlyList<string>? Ids, bool Bad) AckIds(JsonElement? el)
    {
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (null, false);
        if (el.Value.ValueKind != JsonValueKind.Array || el.Value.GetArrayLength() > SurfaceStore.MaxEventsPerOwner) return (null, true);
        var ids = new List<string>();
        foreach (var id in el.Value.EnumerateArray())
        {
            if (id.ValueKind != JsonValueKind.String || !IsCleanId(id.GetString())) return (null, true);
            ids.Add(id.GetString()!);
        }
        return (ids, false);
    }

    private static Task BadAckAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        RefuseAsync(client, request, new($"Acknowledge with a list of at most {SurfaceStore.MaxEventsPerOwner} event ids", new { reason = "bad-ack" }), ct);

    /// <summary><c>surface.ack {as?, ids}</c>: the caller has these events of its own; they are not returned again.</summary>
    private async Task HandleAck(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await OwnerAsync(client, request, ct) is not { } owner) return;
        var (ids, bad) = AckIds(request.GetParam("ids"));
        if (bad || ids is null) { await BadAckAsync(client, request, ct); return; }
        Store.Heard(owner.Id, ids);
        await client.ReplyAsync(request, new { acknowledged = ids.Count }, ct);
    }

    /// <summary>
    /// <c>surface.waitEvent {as?, surfaceId?, waitMs?, ack?}</c>: the user's acts on the caller's surfaces, oldest first.
    /// A client that sends <c>ack</c> (the ids it has, or an empty list) acknowledges: what it is given stays the
    /// daemon's, on disk, and is given again to the next wait until an <c>ack</c> here or <c>surface.ack</c> names it;
    /// the reply says <c>needsAck</c>. A client that does not (an older bctl) has an act once the reply is written to
    /// its connection, and keeps it for the next wait when that write fails.
    /// </summary>
    private async Task HandleWaitEvent(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (await OwnerAsync(client, request, ct) is not { } owner) return;
        var surfaceId = request.GetStringParam("surfaceId");
        if (surfaceId is not null && !IsCleanId(surfaceId))
        {
            await RefuseAsync(client, request, new("Invalid surface id", new { reason = "bad-id" }), ct);
            return;
        }
        var (ack, badAck) = AckIds(request.GetParam("ack"));
        if (badAck) { await BadAckAsync(client, request, ct); return; }
        if (ack is not null) Store.Heard(owner.Id, ack);
        var wait = TimeSpan.FromMilliseconds(Math.Clamp(GetIntParam(request, "waitMs") ?? 0, 0, (int)MaxWait.TotalMilliseconds));
        // A caller that knows the reply says `answered` is told at once, when an interview has its answer and nothing is left to hear.
        var tellAnswered = request.GetParam("tellAnswered") is { ValueKind: JsonValueKind.True };
        // An act it has not heard yet comes first: the question was answered, so this wait does not ask it again. Unless
        // the surface was redrawn since, for something new: then it asks that, and the old act is only handed over.
        var unheard = await Store.OfferEventsAsync(owner.Id, surfaceId, TimeSpan.Zero, claim: false, ct);
        var asksAnew = surfaceId is not null && unheard.Count > 0
            && Store.Get(owner.Id, surfaceId) is { Review: null, Chosen: null } redrawn && redrawn.UpdatedAt >= unheard[^1].At
            && !Store.IsHeldValue(owner.Id, unheard[^1].EventId); // its mail was read, and this is the wait for its value
        if (wait <= TimeSpan.Zero || (unheard.Count > 0 && !asksAnew))
        {
            var now = ack is null ? await Store.OfferEventsAsync(owner.Id, surfaceId, TimeSpan.Zero, claim: true, ct) : unheard;
            await GiveAsync(client, request, owner.Id, surfaceId, now, ack is not null, tellAnswered, ct);
            return;
        }
        if (surfaceId is not null && Store.ClosedAnswered(owner.Id, surfaceId)) { await ClosedItselfAsync(client, request, ct); return; }
        var answered = surfaceId is not null && Store.Get(owner.Id, surfaceId) is { IsAnsweredInterview: true };
        if (answered && tellAnswered && unheard.Count == 0)
        {
            await GiveAsync(client, request, owner.Id, surfaceId, unheard, ack is not null, tellAnswered, ct);
            return;
        }
        // Waiting on a surface it has up is waiting on the user: the terminal or chat says so (needs-input), and
        // the window rings its tab and notifies, as for any prompt (SurfaceOwner.BeginUserWait).
        var asks = !answered && wait > TimeSpan.Zero && surfaceId is not null && Store.Get(owner.Id, surfaceId) is { State: not "closed" } shown
            ? shown.Title ?? surfaceId
            : null;
        IReadOnlyList<SurfaceEvent> events = [];
        // The same evidence makes it a review panel: pending until the user answers or closes it, and
        // filed under the project its terminal is in now. A wait on a review already pending (a retry
        // after a timeout) keeps its first moment and its project.
        if (asks is not null && Store.Get(owner.Id, surfaceId!) is { } asked && !UserConsent.IsConsent(asked))
        {
            Store.Asks(owner.Id, surfaceId!, () => NewReview(owner));
            // Waiting on it is the daemon's proof it asks: it is a post now, in its project's queue.
            if (Store.Get(owner.Id, surfaceId!) is { Review: { State: SurfaceReview.Pending } review } waited)
                Delivery.Opened(waited, review.Cwd, review.Repo, owner.LaunchCwd);
        }
        // It closed since it was looked at above, before this wait could ask anew.
        if (surfaceId is not null && Store.ClosedAnswered(owner.Id, surfaceId)) { await ClosedItselfAsync(client, request, ct); return; }
        // Keyed by the surface: the answer settles it (Delivery → SettleUserWait) the moment it is recorded, so a
        // long-poll that outlives it (a second wait on this surface, a caller gone mid-poll) no longer counts.
        // One the user put off does not mark its terminal (PostRpcHandler's wait, the same).
        var endUserWait = asks is not null && !Delivery.Posts.IsPutOff(owner.Id, surfaceId!) ? owner.BeginUserWait(surfaceId!, asks, client.ReadLoopOver) : null;
        if (endUserWait is not null && Delivery.Posts.IsPutOff(owner.Id, surfaceId!)) Delivery.Settle(owner.Id, surfaceId!);
        try
        {
            var offered = Store.OfferEventsAsync(owner.Id, surfaceId, wait, claim: ack is null, ct);
            // The wait is in the store by now: an end from here on ends it, and one before this is seen here.
            if (!offered.IsCompleted) EndedMeanwhile(owner);
            events = await offered;
        }
        finally
        {
            endUserWait?.Invoke(events.Count > 0);
        }
        await GiveAsync(client, request, owner.Id, surfaceId, events, ack is not null, tellAnswered, ct);
    }

    /// <summary>
    /// Writes a wait's reply. For a client that does not acknowledge, the written reply is the acknowledgement. A reply
    /// nobody reads (the connection is gone) leaves the events for the next wait, and mails them.
    /// </summary>
    private async Task GiveAsync(ServerClient client, JsonRpcRequest request, string ownerId, string? surfaceId, IReadOnlyList<SurfaceEvent> events,
        bool acknowledges, bool tellAnswered, CancellationToken ct)
    {
        var said = new Dictionary<string, object?> { ["events"] = events.Select(EventWire).ToArray() };
        // No answer yet, and the user said when they will look at it: the asker can plan by that.
        if (events.Count == 0 && surfaceId is not null && Delivery.Posts.LastIn(ownerId, surfaceId) is { } post && Delivery.Posts.SnoozedUntil(post) is { } until)
            said["snoozedUntil"] = until;
        if (acknowledges) said["needsAck"] = true;
        if (tellAnswered && events.Count == 0 && surfaceId is not null && Store.Get(ownerId, surfaceId) is { IsAnsweredInterview: true })
            said["answered"] = true;
        // Asked before the write: a client that has read its reply may close at once. The wait outlives the connection, and
        // while it is open what the user does is not mailed (AnswerDelivery.Mailed), so a wait nobody reads says so below.
        var live = client.IsLiveHolder;
        var ids = events.Select(e => e.EventId).ToArray();
        // One that acknowledges is still given them until it does, and claims nothing.
        var given = acknowledges ? null : Store.Giving(ownerId, ids);
        var written = false;
        try
        {
            await client.WriteResponseAsync(request.Id, said, ct);
            written = live && !client.IsFaulted;
        }
        finally
        {
            if (events.Count > 0)
            {
                if (written) given?.Heard();
                else
                {
                    if (given is null) Store.Release(ownerId, ids);
                    else given.Lost();
                    ServerLog.Log($"surface.waitEvent: the reply to {ownerId} was lost; {ids.Length} act(s) kept for its next wait");
                }
            }
        }
    }
}
