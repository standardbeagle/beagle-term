using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-copy.kdl against a ChatQueueService that is left alone at any moment of a chat's restart, and the next one over the
/// same files. Two prompts are queued: the model's, and a second that stays, by which the queue's files and chats are told apart when the
/// first has left. The agents are in a turn until a step ends that.
///
/// Bindings:
///   write-new, delete-old            AdoptAsync, held at chat.queue.copied between the two files, and let go
///   use-id-again                     the queue's op add under the old id
///   read-…                           the next service; for -held it can't open the file under the old id
///   compare, compare-other           that file is let go, and the clock runs until the server has read it
///   delete-named                     the clock runs past the next tries at saving
///   send, send-after-delete, comes-due   OnTurnEndedAsync(done)
///   remove, send-anyway              the queue's ops remove and sendUnsaved
///
/// The driver's own: a server that does not name the old id, which is this one with the name taken out of the new file; and that the user
/// sent the prompt, not the queue by itself. Name and Compared say what the next server found, so they look at the files as the first one left them.
/// </summary>
sealed class ChatQueueCopyDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-with-queued-prompts-is-restarted";

    private const string Old = "chat", New = "chat-again", Restart = "restart", Copied = "chat.queue.copied";
    private const string Prompt = "the first prompt", Later = "the second prompt", Others = "another chat's prompt";

    private readonly QueueFiles _files = new(root);
    private readonly SeamControl _seams = new();
    private QueueServer _first = null!;
    private QueueServer? _next;
    private Task _restart = Task.CompletedTask;
    private bool _older, _down, _reused, _byUser;
    private (string Files, string Name)? _atEnd;

    public async Task<Reply?> StartAsync()
    {
        _first = new QueueServer(root);
        await _first.Queue.ApplyAsync(Old, "add", Prompt, null);
        await _first.Queue.ApplyAsync(Old, "add", Later, null);
        return null;
    }

    public void Dispose()
    {
        _seams.Dispose();
        try { _restart.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        _first?.Dispose();
        _next?.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "older-server":
                _older = true;
                return Reply.Done();
            case "write-new":
                _seams.Arm(Restart, Copied);
                _restart = SeamControl.Start(Restart, () => _first.Queue.AdoptAsync(New, Old, contextRestored: true));
                await _seams.ParkedOrEndedAsync(Restart, _restart);
                if (_older && _files.Of(New) is { } written) _files.Rewrite(written, written.Header with { FormerKeys = null });
                return Reply.Done();
            case "delete-old":
                _seams.Go(Restart);
                await _restart.WaitAsync(Waits.Bound);
                return Reply.Done();
            case "use-id-again":
                await _first.Queue.ApplyAsync(Old, "add", Others, null);
                _reused = true;
                return Reply.Done();
            case "end":
                _atEnd = (FilesState(), NameState());
                _down = true;
                return Reply.Done();
            case "read-old" or "read-new" or "read-both" or "read-both-unnamed" or "read-other": return await NextAsync(held: null);
            case "read-both-held" or "read-other-held": return await NextAsync(held: Old);
            case "delete-named": return await DeleteNamedAsync();
        }
        if (_next is not { } next) return Reply.Unsupported($"no binding for {r.Machine}.{r.Action} without a next server");
        switch (r.Action)
        {
            case "compare" or "compare-other":
                var due = PromptState() == "Due";
                next.LetGo();
                // When it does not get through with the file, what is observed says how far it came.
                await next.LaterAsync(() => next.HasRead(Old) && !next.Queue.IsBehindForTests(New)
                        && (r.Action == "compare" || next.Lists(Old, Others)) && (!due || next.Agent.Given(Prompt) > 0));
                return Reply.Done();
            case "send" or "send-after-delete":
                await next.TurnEndsAsync(next.Lists(New, Prompt) ? New : Old);
                return Reply.Done();
            case "comes-due":
                await next.TurnEndsAsync(New, staysIdle: true);
                return Reply.Done();
            case "remove":
                await next.Queue.ApplyAsync(New, "remove", null, (string)next.Queue.Snapshot(New).Items.First(i => (string)i["text"]! == Prompt)["id"]!);
                return Reply.Done();
            case "send-anyway":
                await next.Queue.ApplyAsync(New, "sendUnsaved", null, null);
                _byUser = true;
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply> NextAsync(string? held)
    {
        _next = new QueueServer(root, held);
        _down = false;
        // The chats' agents run again, as after a live upgrade: their queues go on when a turn ends.
        foreach (var chat in new[] { Old, New }) await _next.Queue.ContinueAfterHandoverAsync(chat);
        return Reply.Done();
    }

    private async Task<Reply> DeleteNamedAsync()
    {
        if (_next is not { } next) return Reply.Refused("no-server", "no next server has read the files");
        var had = _files.Of(Old) is not null;
        for (var i = 0; i < 3; i++)
        {
            next.Clock.Advance(TimeSpan.FromMinutes(1));
            await next.Queue.HoldAsync(New, () => null).WaitAsync(Waits.Bound);
        }
        return had && _files.Of(Old) is null ? Reply.Done() : Reply.Refused("kept", "the server deletes no file");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Server" => Reply.Ok(_down ? "Down" : _next is null ? "Serving" : "Next"),
        "Files" => Reply.Ok(FilesState()),
        "Name" => Reply.Ok(_atEnd?.Name ?? NameState()),
        "Compared" => Reply.Ok(ComparedState()),
        "Listed" => Reply.Ok(ListedState()),
        "Prompt" => Reply.Ok(PromptState()),
        "Mark" => Reply.Ok(_files.IsMarked(Old) ? "Behind" : "None"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string FilesState() => (_files.Of(Old), _files.Of(New)) switch
    {
        ({ } old, null) when old.Lists(Later) => "OnlyOld",
        ({ } old, { } now) when old.Lists(Later) && now.Lists(Later) => "Both",
        ({ } old, { } now) when old.Lists(Others) && now.Lists(Later) => "Reused",
        (null, { } now) when now.Lists(Later) => _reused ? "OthersLost" : "OnlyNew",
        _ => "the prompts are lost",
    };

    private string NameState() => _files.Of(New) is { } file
        ? file.Header.FormerKeys?.Contains(Old) == true ? "Named" : "Missing"
        : _older ? "Missing" : "Named";

    private string ComparedState()
    {
        if (_next is not { } next || _atEnd is not { Files: "Both" or "Reused", Name: "Named" } || !next.HasRead(Old)) return "NotYet";
        return next.Lists(Old, Others) ? "OtherPrompts" : "SamePrompt";
    }

    private string ListedState() => _next is not { } next ? "Nowhere" : (next.Lists(Old, Later), next.Lists(New, Later)) switch
    {
        (true, false) => "OldChat",
        (false, true) => "NewChat",
        (true, true) => "BothChats",
        _ => "no chat shows the prompts",
    };

    private string PromptState()
    {
        var given = _first.Agent.Given(Prompt) + (_next?.Agent.Given(Prompt) ?? 0);
        if (given > 0) return given > 1 ? "sent twice" : _byUser ? "Left" : "Sent";
        if (_down) return _files.All().Any(f => f.Lists(Prompt)) ? "Waiting" : "lost";
        var server = _next ?? _first;
        if (!server.Lists(New, Prompt) && !server.Lists(Old, Prompt)) return "Left";
        return server.Queue.Snapshot(New).Paused == ChatQueuePauses.NotSaved ? "Due" : "Waiting";
    }
}
