using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/agent-chat-journal.kdl: the journal behind every agent chat (<see cref="AgentSessionJournal"/>) over a real
/// <see cref="TranscriptStore"/> in the run's temp directory. The driver plays the agent and calls the journal where AcpRpcHandler
/// does: a create is ReserveCreate, then CommitCreate or, when the agent did not start, MarkExited and RollbackCreate. It plays
/// the window too: a resume is a create under an id of its own, and an answer that the conversation was taken up closes the old chat.
///
/// Bindings: leaves = DetachClient; attaches = TryAttach and the whole replay; says = RecordAndResolveOwner; agentEnds =
/// MarkExited; sweep = PruneExited with a cutoff that has passed; close and supersede = ForgetAsync; takesUp = CommitCreate and every line said again; restart = a second store and journal over
/// the same files, read back as a daemon does at its start.
/// Observed: the chat's entry, its owner, the agent's id for the conversation, without which nothing can be resumed, and each
/// line, which has to be in a chat's file and in what an attach to that chat would replay.
/// </summary>
sealed class AgentChatJournalDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "an-agent-chat";
    private const string Chat = "sw-chat";
    private const string Conversation = "sw-conversation";
    private const string Client = "sw-window";

    private readonly HashSet<string> _said = new(StringComparer.Ordinal);
    private TranscriptStore _store = new(directory);
    private AgentSessionJournal _journal = null!;
    private AgentSessionEntry? _starting, _before;
    private string _next = "";
    private int _resumes;
    private bool _restarted, _closedByUser, _tookUp;

    public void Dispose() => _store.DisposeAsync().AsTask().GetAwaiter().GetResult();

    public Task<Reply?> StartAsync()
    {
        _journal = new AgentSessionJournal("acp", _store);
        var refused = Reserve(Chat);
        if (refused is null) Commit(Conversation);
        return Task.FromResult(refused);
    }

    private Reply? Reserve(string id)
    {
        _starting = _journal.ReserveCreate(id, Client, "sw-agent", null, out _before);
        return _starting is null ? Reply.Refused("exists", "the chat could not be reserved") : null;
    }

    private void Commit(string conversation)
    {
        _journal.CommitCreate(_starting!, conversation);
        _starting = null;
    }

    private static string LineOf(string instance) => $"{{\"said\":\"{instance}\"}}";

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "agentEnds":
                _journal.MarkExited(Chat);
                return Reply.Done();
            case "sweep":
                return _journal.PruneExited(DateTime.UtcNow.AddMinutes(1)) == 1 ? Reply.Done() : Reply.Refused("not-retired", "the sweep left the chat");
            case "resume":
                _next = $"sw-next-{++_resumes}";
                return Reserve(_next) ?? Reply.Done();
            case "takesUp":
                Commit(Conversation);
                foreach (var said in _said) _journal.RecordAndResolveOwner(_next, LineOf(said));
                _tookUp = true;
                return Reply.Done();
            case "refuses":
                Commit("sw-another-conversation");
                return Reply.Done();
            case "fails":
                _journal.MarkExited(_next);
                _journal.RollbackCreate(_starting!, _before);
                _starting = null;
                return Reply.Done();
            case "supersede":
                return await _journal.ForgetAsync(Chat) ? Reply.Done() : Reply.Refused("not-found", "there was no chat to close");
            case "close":
                _closedByUser = true;
                return await _journal.ForgetAsync(Chat) ? Reply.Done() : Reply.Refused("not-found", "there was no chat to close");
            case "leaves":
                _journal.DetachClient(Client);
                return Reply.Done();
            case "attaches":
            {
                var claimed = _journal.TryAttach(Chat, Client, null);
                if (claimed.Entry is not { } entry) return Reply.Refused("not-found", "the chat could not be attached");
                long cursor = 0;
                while (entry.TakeReplayBatch(claimed.ReplayWindow, ref cursor) is { Count: > 0 }) { }
                return entry.TryEndReplay(claimed.ReplayWindow, cursor) ? Reply.Done() : Reply.Fault("the replay did not end");
            }
            case "says":
                _said.Add(r.Instance!);
                _journal.RecordAndResolveOwner(Chat, LineOf(r.Instance!));
                return Reply.Done();
            case "restart":
                await _store.FlushAsync();
                await _store.DisposeAsync();
                _starting = null;
                _store = new TranscriptStore(directory);
                _journal = new AgentSessionJournal("acp", _store);
                _journal.RecoverFromStore();
                _restarted = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var known = _journal.TryGet(Chat, out var entry);
        switch (machine)
        {
            case "Server": return Reply.Ok(_restarted ? "Second" : "First");
            case "Chat":
                if (!known) return Reply.Ok(_closedByUser ? "Closed" : "Superseded");
                if (entry.AgentSessionId != Conversation) return Reply.Ok($"Other(cannot be resumed: {entry.AgentSessionId ?? "no id"})");
                return Reply.Ok(entry.Recovered ? "Recovered" : entry.ExitedAt is not null ? "Ended" : "Running");
            case "Next":
                if (_starting is not null) return Reply.Ok("Starting");
                return Reply.Ok(!_journal.TryGet(_next, out var next) ? "None" : next.AgentSessionId == Conversation ? "Resumed" : "Anew");
            case "Window": return Reply.Ok(_journal.OwnerOf(Chat) switch { null => "Away", Client => "Holds", var other => $"Other({other})" });
        }
        if (!_said.Contains(instance)) return Reply.Ok("Unsaid");
        await _store.FlushAsync();
        var line = LineOf(instance);
        var (inChat, inNext) = (await KeptAsync(Chat, line), _tookUp ? await KeptAsync(_next, line) : "Gone");
        return Reply.Ok(inChat == "Said" || inNext == "Said" ? "Said" : inChat == "Gone" ? inNext : inChat);
    }

    private async Task<string> KeptAsync(string chat, string line)
    {
        var onFile = (await _store.LoadAsync("acp", chat))?.Lines.Contains(line) == true;
        var shown = _journal.TryGet(chat, out var entry) && entry.SnapshotAndObserve(_ => { }).Contains(line);
        return (onFile, shown) switch { (true, true) => "Said", (false, false) => "Gone", var (f, sh) => $"Other(file {f}, replay {sh})" };
    }
}
