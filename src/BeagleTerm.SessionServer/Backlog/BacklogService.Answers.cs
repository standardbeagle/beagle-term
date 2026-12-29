using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// What the user answered to an agent that had ended (<see cref="AnswerHandoff"/>; statewalk model <c>answer-handoff</c>): it goes on
/// with the item that agent worked on, which is started again with it, or with a new one.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>The conversation a process runs, as far as told (<see cref="ConversationFollow.ConversationRunBy"/>).</summary>
    internal Func<string, string?> ConversationOf { get; set; } = _ => null;

    /// <summary>The item a terminal works on, for what it asks (<see cref="Post.Work"/>): the one it was started for, else the one whose conversation it resumed.</summary>
    public PostWork? WorkOf(string processId)
    {
        var items = _store.List();
        var item = items.FirstOrDefault(i => i.IsActive && i.ProcessId == processId)
            ?? (ConversationOf(processId) is { } conversation ? items.LastOrDefault(i => i.Conversation == conversation) : null);
        return item is null ? null : new PostWork(item.Id, item.Source?.Ref);
    }

    /// <summary>A process runs a conversation: if an item's agent does, the item remembers it, also when that agent goes on to another.</summary>
    internal void Runs(string processId, string conversation)
    {
        lock (_gate)
        {
            if (_queueIsOld || _unread || IsFrozen) return;
            if (_store.List().FirstOrDefault(i => i.IsActive && i.ProcessId == processId) is { } item && item.Conversation != conversation)
                _store.Commit(put: [item with { Conversation = conversation }]);
        }
    }

    /// <summary>
    /// The items that have some of these acts, by act; null: this server does not know its queue yet. With the agent of one that took it
    /// only after that agent had begun, also when it has ended since.
    /// </summary>
    public IReadOnlyDictionary<string, AnswerCarrier>? CarriersOf(IReadOnlyCollection<string> acts)
    {
        lock (_gate)
        {
            if (_queueIsOld || _unread) return null;
            var by = new Dictionary<string, AnswerCarrier>(StringComparer.Ordinal);
            foreach (var item in _store.List())
                foreach (var a in item.UserAnswers ?? [])
                {
                    if (!acts.Contains(a.EventId)) continue;
                    var late = !item.IsWaiting && item.StartedAt is { } began && a.At > began;
                    by[a.EventId] = new(new(item.Id, item.Title, Now), late ? item.ProcessId : null);
                }
            return by;
        }
    }

    /// <summary>
    /// Puts answers on the item they belong to, on disk: the asker's own, else one that has others of the same asker, else a new one. An
    /// ended item is in line again. Null: not now, and nothing was changed. An act an item has already is not added twice.
    /// </summary>
    public AnswerCarrier? Carry(AnswersToCarry given, Func<string, string?> agentFor)
    {
        BacklogItem? updated = null;
        List<string> covered = [];
        lock (_gate)
        {
            if (_queueIsOld || _unread || IsFrozen || !_store.IsPersistent) return null;
            // Asked before posts recorded their item: the one its terminal was started for.
            var id = given.ItemId ?? _store.List().LastOrDefault(i => i.ProcessId == given.Asker)?.Id;
            var item = id is not null && _store.Get(id) is { } own && !IsClosedThere(own) ? own
                : _store.List().LastOrDefault(i => i.Project == given.Project && !IsClosedThere(i) && i.UserAnswers?.Any(a => a.Asker == given.Asker) == true);
            // Only one item settles all of a project's old branches: an ended one's answers go to the one there is by now.
            if (item is { SettlesBranches: true, State: BacklogStates.Failed or BacklogStates.Finished }) item = SettlerOfAll(_store.List(), item.Project) ?? item;
            if (item is not null)
            {
                // Its task is being closed in its tracker just now, or its last agent may still be at work, which the user settles.
                if (_completing.Contains(item.Id) || item.MayBeRunning) return null;
                // Mid-start its agent may or may not get it; and one whose end this server has not heard of yet is about to be over.
                if (item.State == BacklogStates.Starting || (item.State == BacklogStates.Running && (item.ProcessId is null || item.ProcessId == given.Asker))) return null;
                var again = item.State is BacklogStates.Failed or BacklogStates.Finished ? BackAsNew(item) : item with { Move = EditedIn(item) };
                updated = again with { UserAnswers = WithAnswers(item.UserAnswers, given.Answers) };
                if (updated is { SettlesBranches: true, IsWaiting: true }) covered = CoveredBySettlerOfAll(_store.List(), updated.Project);
                if (!_store.Commit(put: [updated], remove: covered)) return null;
            }
        }
        if (updated is not null)
        {
            foreach (var gone in covered) Removed?.Invoke(gone);
            Changed?.Invoke(updated);
            if (updated.IsWaiting)
            {
                Nudge();
                LookSoon();
            }
            return new(new(updated.Id, updated.Title, Now), updated.IsWaiting ? null : updated.ProcessId);
        }
        var (outcome, made) = Add(new AddRequest(given.Project, given.ProjectName, agentFor(given.Project), given.Prompt, Cut(given.Title, BacklogNames.MaxTitleChars), Cwd: null,
            BacklogPriority.Normal, Estimate: null, Desktop: null, new BacklogSource("answer", null, null), UserAnswers: WithAnswers(null, given.Answers)));
        if (made is null) ServerLog.Log($"backlog: no item could be made for what {given.Asker} was answered ({outcome}); tried again");
        return made is null ? null : new(new(made.Id, made.Title, Now), null);
    }

    /// <summary>It is all that has what the user answered: it is not dropped for something else.</summary>
    private static bool HasAnswers(BacklogItem item) => item.UserAnswers is { Count: > 0 };

    /// <summary>Its task is closed in the tracker it came from: no agent could take it again.</summary>
    private static bool IsClosedThere(BacklogItem item) => item.Lease?.State == BacklogLease.Completed;

    private List<CarriedAnswer> WithAnswers(IReadOnlyList<CarriedAnswer>? had, IReadOnlyList<CarriedAnswer> more) =>
        [.. (had ?? []).Where(a => more.All(m => m.EventId != a.EventId)), .. more.Select(a => a with { At = Now })];

    private static string Cut(string title, int max) => title.Length <= max ? title : title[..(max - 1)].TrimEnd() + "…";

    /// <summary>What its next agent is told of them, after its task.</summary>
    private static string AnswersNote(BacklogItem item) => item.UserAnswers is { Count: > 0 } answers ? "\n\n" + AnswerHandoff.NoteOf(answers, item.Id) : "";
}
