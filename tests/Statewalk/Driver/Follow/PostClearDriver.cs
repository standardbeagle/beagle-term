using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.ProgramQuestion;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/post-clear-race.kdl against <see cref="ResumableDaemon"/>: four questions of one terminal, each under a key of its own,
/// taken through each step together: one is put away with "Clear", one with options is dismissed, and so is one asked in words. The
/// fourth is a round of the open question protocol, changed in place by a path of its own, and put away.
/// <c>presses</c> reads the version from the post as the window was told of it; nothing reaches the daemon until the clear lands.
/// Observed: the title of what stands there and whether the daemon calls it cleared, and how many the reply says were.
/// </summary>
sealed class PostClearDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-question-cleared-while-it-changes";
    private const string First = "The branch is green. Shall I merge it?", Second = "The branch is red. Shall I delete it?";

    private sealed class Asked(string key, string method, string count, bool options, bool round = false)
    {
        public string Key => key;
        public string Method => method;
        /// <summary>The field of the reply that says how many posts the act changed.</summary>
        public string Count => count;
        public bool Options => options;
        public bool Round => round;
        public string Id { get; set; } = "";
        /// <summary>What was on the screen when the user pressed, and its version.</summary>
        public string? SeenTitle { get; set; }
        public string? SeenVersion { get; set; }
        /// <summary>How many the daemon says it cleared; null while the clear is on its way.</summary>
        public int? Taken { get; set; }
    }

    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Asked[] _asked =
    [
        new("put-away", "post.read", "read", options: true),
        new("dismissed", "post.dismiss", "dismissed", options: true),
        new("in-words", "post.dismiss", "dismissed", options: false),
        new("round", "post.read", "read", options: true, round: true),
    ];
    private readonly PqConnection _program = new();
    private ResumableDaemon? _daemon;

    private ResumableDaemon Daemon => _daemon!;

    public async Task<Reply?> StartAsync()
    {
        _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), postTime: _time);
        Daemon.Run(_asker, "asker", "bash");
        foreach (var q in _asked)
            if (await AskAsync(q, First) is { } fault) return fault;
        return null;
    }

    public void Dispose()
    {
        _daemon?.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    private async Task<Reply?> AskAsync(Asked q, string title)
    {
        var id = q.Round ? await AskRoundAsync(q, title) : await PostAsync(q, title);
        if (q.Id.Length > 0 && q.Id != id) return Reply.Fault($"the question {q.Key} was not changed in place");
        q.Id = id;
        return null;
    }

    private async Task<string> AskRoundAsync(Asked q, string title)
    {
        var line = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "question.ask",
            ["params"] = new JsonObject
            {
                ["token"] = ProcessTokens.IssueQuestion(_asker), ["title"] = title, ["key"] = q.Key,
                ["questions"] = new JsonArray(new JsonObject { ["id"] = "answer", ["kind"] = "choice", ["options"] = Options() }),
            },
        }.ToJsonString();
        using var reply = JsonDocument.Parse((await Daemon.Questions.HandleLineAsync(_program, line, CancellationToken.None))!);
        var round = reply.RootElement.GetProperty("result").GetProperty("id").GetString();
        return Daemon.Posts.Store.List(filter: p => p.Round?.RoundId == round).Single().Id;
    }

    private static JsonArray Options() => new(
        new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" });

    /// <summary>Posts it; a refusal throws.</summary>
    private async Task<string> PostAsync(Asked q, string title)
    {
        var args = new JsonObject
        {
            ["callerToken"] = ProcessTokens.Issue(_asker), ["kind"] = "action", ["title"] = title, ["scope"] = "host", ["key"] = q.Key,
        };
        if (q.Options)
            args["question"] = new JsonObject { ["options"] = Options() };
        var frame = await Rpc.CallAsync(Daemon.Posts, Daemon.NewPeer(), "notice.post", args);
        return frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        if (r.Action == "asksAnew") _time.Advance(TimeSpan.FromSeconds(1));
        foreach (var q in _asked)
            switch (r.Action)
            {
                case "asksAnew":
                    if (await AskAsync(q, Second) is { } fault) return fault;
                    break;
                case "presses":
                case "pressesAgain":
                    var shown = Daemon.Shown(q.Id);
                    (q.SeenTitle, q.SeenVersion, q.Taken) = (shown.GetProperty("title").GetString(), shown.GetProperty("postedAt").GetString(), null);
                    break;
                case "lands":
                case "landsSecond":
                case "landsLate":
                    var args = new JsonObject { ["ids"] = new JsonArray(q.Id), ["versions"] = new JsonObject { [q.Id] = q.SeenVersion } };
                    if (q.Method == "post.read") args["clear"] = true;
                    var frame = await Rpc.CallAsync(Daemon.Posts, Daemon.Window, q.Method, args);
                    if (Rpc.Refusal(frame) is { } refused) return refused;
                    q.Taken = frame.GetProperty("result").GetProperty(q.Count).GetInt32();
                    break;
                default:
                    return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
            }
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var seen = _asked.Select(q => machine == "Question" ? QuestionOf(q) : ClearOf(q)).ToList();
        return Task.FromResult(Reply.Ok(seen.Distinct().Count() == 1 ? seen[0]
            : $"Other({string.Join(", ", _asked.Zip(seen, (q, s) => $"{q.Key} {s}"))})"));
    }

    private string QuestionOf(Asked q)
    {
        if (Daemon.Posts.Store.Get(q.Id) is not { } post) return "Gone";
        if (Daemon.Posts.Store.Cleared(post)) return post.Title == q.SeenTitle ? "Cleared" : "ClearedUnseen";
        return post.Title == First ? "First" : "Second";
    }

    private string ClearOf(Asked q) => q.SeenTitle is null ? "Unsent"
        : q.Taken is { } taken ? taken == 1 ? "Taken" : "NotTaken"
        : Daemon.Posts.Store.Get(q.Id)?.Title == q.SeenTitle ? "Sent" : "Late";
}
