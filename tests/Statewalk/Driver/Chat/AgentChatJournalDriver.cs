using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/agent-chat-journal.kdl: the journal behind every agent chat (<see cref="AgentSessionJournal"/>) over a real
/// <see cref="TranscriptStore"/> in the run's temp directory. The driver plays the agent and calls the journal where AcpRpcHandler
/// does: a create is ReserveCreate, then CommitCreate or, when the agent did not start, MarkExited and RollbackCreate.
///
/// Bindings: leaves = DetachClient; attaches = TryAttach and the whole replay; says = RecordAndResolveOwner; agentEnds =
/// MarkExited; sweep = PruneExited with a cutoff that has passed; close = ForgetAsync; restart = a second store and journal over
/// the same files, read back as a daemon does at its start.
/// Observed: the chat's entry, its owner, and each line, which has to be in the file and in what an attach would replay.
/// </summary>
sealed class AgentChatJournalDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "an-agent-chat";
    private const string Chat = "sw-chat";
    private const string Client = "sw-window";

    private readonly HashSet<string> _said = new(StringComparer.Ordinal);
    private TranscriptStore _store = new(directory);
    private AgentSessionJournal _journal = null!;
    private AgentSessionEntry? _starting, _before;
    private bool _restarted, _resumed;

    public void Dispose() => _store.DisposeAsync().AsTask().GetAwaiter().GetResult();

    public Task<Reply?> StartAsync()
    {
        _journal = new AgentSessionJournal("acp", _store);
        return Task.FromResult(Reserve() ?? Commit());
    }

    private Reply? Reserve()
    {
        _starting = _journal.ReserveCreate(Chat, Client, "sw-agent", null, out _before);
        return _starting is null ? Reply.Refused("exists", "the chat could not be reserved") : null;
    }

    private Reply? Commit()
    {
        _resumed = _before is not null;
        _journal.CommitCreate(_starting!, "sw-conversation");
        _starting = null;
        return null;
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
                return Reserve() ?? Reply.Done();
            case "resumed":
                return Commit() ?? Reply.Done();
            case "resumeFails":
                _journal.MarkExited(Chat);
                _journal.RollbackCreate(_starting!, _before);
                _starting = null;
                return Reply.Done();
            case "close":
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
                (_restarted, _resumed) = (true, false);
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
                if (_starting is not null) return Reply.Ok("Resuming");
                return Reply.Ok(!known ? "Closed" : entry.Recovered ? "Recovered" : entry.ExitedAt is not null ? "Ended" : "Running");
            case "Window": return Reply.Ok(_journal.OwnerOf(Chat) switch { null => "Away", Client => "Holds", var other => $"Other({other})" });
        }
        if (!_said.Contains(instance)) return Reply.Ok("Unsaid");
        await _store.FlushAsync();
        var line = LineOf(instance);
        var onFile = (await _store.LoadAsync("acp", Chat))?.Lines.Contains(line) == true;
        // While it is being resumed nobody can attach. A chat that was resumed under its own id replays only what came since; the
        // app never does that (a resumed chat has an id of its own), so there the file alone is asked.
        var shown = !known || _starting is not null || _resumed ? onFile : entry.SnapshotAndObserve(_ => { }).Contains(line);
        return Reply.Ok((onFile, shown) switch { (true, true) => "Said", (false, false) => "Gone", var (f, s) => $"Other(file {f}, replay {s})" });
    }
}
