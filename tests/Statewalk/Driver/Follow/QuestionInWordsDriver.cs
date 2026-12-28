using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/question-in-words.kdl against <see cref="ResumableDaemon"/>: a terminal posts two updates, one that asks in its title and one
/// that only informs, and a question with options. What the user does at the terminal reaches them through <see cref="InboxFollow"/>, as the daemon wires it, on a
/// clock that runs ahead of the posts'. Observed: the post, and Needs you as the host lists it and as the phone is told it.
/// </summary>
sealed class QuestionInWordsDriver : IScenarioDriver
{
    public const string Fixture = "a-question-in-words";

    private readonly string _poster = "sw-poster-" + Guid.NewGuid().ToString("N")[..8];
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ResumableDaemon _daemon;
    private readonly InboxFollow _inbox;
    private string _question = "", _news = "", _other = "";
    private long _look;

    public QuestionInWordsDriver(string directory)
    {
        _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow));
        _inbox = new InboxFollow(_daemon.Posts.Store, _time, startTimer: false);
        // As SessionServer.WireInboxFollow does, on this thread.
        var told = _daemon.Posts.Delivery.Answered;
        _daemon.Posts.Delivery.Answered = pid =>
        {
            told?.Invoke(pid);
            _inbox.Answered(pid);
        };
    }

    public async Task<Reply?> StartAsync()
    {
        _daemon.Run(_poster, "poster", "bash");
        foreach (var title in new[] { "The branch is green. Shall I merge it?", "The branch is green." })
        {
            var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.post", new JsonObject
            {
                ["callerToken"] = ProcessTokens.Issue(_poster), ["kind"] = "update", ["title"] = title, ["scope"] = "host",
            });
            if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"the notice was refused: {refused.Code}");
            var id = frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
            if (_question.Length == 0) _question = id;
            else _news = id;
        }
        var (other, no) = await _daemon.AskAsync(ProcessTokens.Issue(_poster));
        _other = other ?? "";
        return no;
    }

    public void Dispose()
    {
        _inbox.Dispose();
        _daemon.Dispose();
        ProcessTokens.Revoke(_poster);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        // The act comes after what was posted, whatever the machine's clock did meanwhile.
        _time.Advance(TimeSpan.FromSeconds(30));
        switch (r.Action)
        {
            case "types":
            case "typesLater":
                _inbox.Acted(_poster);
                return Reply.Done();
            case "looks":
                _inbox.Look("window", "page", ++_look, [_poster]);
                _time.Advance(InboxFollow.LookDwell + TimeSpan.FromSeconds(1));
                _inbox.Evaluate();
                _inbox.Look("window", "page", ++_look, []);
                return Reply.Done();
            case "opens":
                return Done(await CallAsync("post.read", new JsonObject { ["ids"] = new JsonArray(_question) }));
            case "putsAway":
                return Done(await CallAsync("post.read", new JsonObject { ["ids"] = new JsonArray(_question), ["clear"] = true }));
            case "dismisses":
                return Done(await CallAsync("post.dismiss", new JsonObject { ["ids"] = new JsonArray(_question) }));
            case "answersAnother":
                return Done(await _daemon.AnswerAsync(_other));
            case "replies":
                return Done(await CallAsync("post.answer", new JsonObject { ["id"] = _question, ["text"] = "yes, merge it" }));
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task<JsonElement> CallAsync(string method, JsonObject args) => Rpc.CallAsync(_daemon.Posts, _daemon.Window, method, args);

    private static Reply Done(JsonElement frame) => Rpc.Refusal(frame) ?? Reply.Done();

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var question = _daemon.Posts.Store.Get(_question);
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Question" => question is null ? "Dismissed" : question.Resolved is not null ? "Answered" : question.ClearedAt is not null ? "PutAway" : "Asking",
            "Seen" => question is { ReadAt: null } ? "Unseen" : "Seen",
            "News" => ListedAs(_news) != "Gone" ? "Listed" : _daemon.Posts.Store.Get(_news)!.ReadAt is null ? "Unread" : "Read",
            "Another" => _daemon.Posts.Store.Get(_other)!.Answer is null ? "Waits" : "Told",
            _ => ListedAs(_question),
        }));
    }

    /// <summary>Whether a post is under Needs you: in the host's list, and by its own word to a client that reads no list.</summary>
    private string ListedAs(string id)
    {
        var store = _daemon.Posts.Store;
        var inList = NeedsYou.Decide(new(store.List(), [], []), []).NeedsYou.Any(i => i.NoticeId == id);
        var told = store.Get(id) is { } post && store.NeedsYou(post);
        return inList != told ? $"in the list: {inList}, told to the phone: {told}" : inList ? "Listed" : "Gone";
    }
}
