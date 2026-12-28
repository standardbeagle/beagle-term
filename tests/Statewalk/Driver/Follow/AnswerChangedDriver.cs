using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.ProgramQuestion;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answer-changed-race.kdl: two questions asked under a key, a notice with options of a claude terminal and a round of
/// the open question protocol, taken through each step together. Each has a daemon of its own: one daemon takes one answer
/// at a time, and both stand at <c>post.answer.addressed</c>, where the window's post.answer has read the question.
/// <c>changed</c> asks another one under the same key.
/// Observed: each window's reply, and the title and the answer of what stands in the store.
/// </summary>
sealed class AnswerChangedDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-question-a-program-may-change";
    private const string Point = "post.answer.addressed";

    private readonly SeamControl _seams = new();
    private readonly Asked[] _asked = [new Notice(Path.Combine(directory, "notice")), new Round(Path.Combine(directory, "round"))];

    public async Task<Reply?> StartAsync()
    {
        foreach (var q in _asked)
        {
            await q.Daemon.SpawnAsync(q.Asker, "asker", "claude", "--session-id", ResumableDaemon.Conversation);
            await q.AskAsync(Asked.First);
        }
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        foreach (var q in _asked)
            switch (r.Action)
            {
                case "changed":
                    var before = q.Post;
                    await q.AskAsync(Asked.Second);
                    if (q.Post != before) return Reply.Fault($"the {q.Name} was not changed in place");
                    break;
                case "checked":
                case "again":
                    q.AnsweredTitle = q.Stored.Title!;
                    _seams.Arm(q.Name, Point);
                    q.Answer = Flight.Send(q.Name, q.Daemon.Posts, q.Daemon.Window, "post.answer", q.Reply);
                    if (!await _seams.UntilParkedAsync(q.Name, Point)) return Reply.Fault($"the answer to the {q.Name} never read it");
                    break;
                case "save":
                case "saveSecond":
                case "saveOutdated":
                    if (!_seams.Go(q.Name)) return Reply.Fault($"the answer to the {q.Name} is not parked");
                    await q.Answer!.Reply.WaitAsync(TimeSpan.FromSeconds(20));
                    break;
                default:
                    return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
            }
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var seen = _asked.Select(q => machine == "Question" ? QuestionOf(q) : AnswerOf(q)).ToList();
        return Task.FromResult(Reply.Ok(seen[0] == seen[1] ? seen[0] : $"Other(notice {seen[0]}, round {seen[1]})"));
    }

    private static string QuestionOf(Asked q) => q.Stored is { Answer: not null } answered
        ? answered.Title == q.AnsweredTitle ? "Answered" : "WrongAnswer"
        : q.Stored.Title == Asked.First ? "Asked" : "Changed";

    private string AnswerOf(Asked q) => q.Answer is null ? "Unsent"
        : _seams.ParkedAt(q.Name) is not null ? q.Stored.Title == q.AnsweredTitle ? "Checked" : "Outdated"
        : q.Answer.Outcome switch { "" => "Given", "superseded" => "Refused", var other => $"Other({other ?? "unanswered"})" };

    public void Dispose()
    {
        _seams.Dispose();
        foreach (var q in _asked)
        {
            q.Daemon.Dispose();
            ProcessTokens.Revoke(q.Asker);
        }
    }

    /// <summary>One question, asked under a key: the way it is asked and answered.</summary>
    private abstract class Asked(string name, string directory)
    {
        public const string First = "Ship it?", Second = "Delete it?";

        public string Name { get; } = name;
        public ResumableDaemon Daemon { get; } = new(directory, new FakeTimeProvider(DateTimeOffset.UtcNow));
        public string Asker { get; } = $"sw-{name}-" + Guid.NewGuid().ToString("N")[..8];
        public string Post { get; protected set; } = "";
        public BeagleTerm.SessionServer.Posts.Post Stored => Daemon.Posts.Store.Get(Post)!;
        /// <summary>The title of the question the latest answer was given to.</summary>
        public string AnsweredTitle { get; set; } = "";
        public Flight? Answer { get; set; }

        /// <summary>Asks under the key; a refusal throws.</summary>
        public abstract Task AskAsync(string title);
        public abstract JsonObject Reply { get; }

        protected static JsonArray Options() => new(
            new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" });
    }

    private sealed class Notice(string directory) : Asked("notice", directory)
    {
        public override async Task AskAsync(string title)
        {
            var posted = await Rpc.CallAsync(Daemon.Posts, Daemon.NewPeer(), "notice.post", new JsonObject
            {
                ["callerToken"] = ProcessTokens.Issue(Asker), ["kind"] = "action", ["title"] = title, ["scope"] = "host", ["key"] = "q",
                ["question"] = new JsonObject { ["options"] = Options() },
            });
            Post = posted.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
        }

        public override JsonObject Reply => ResumableDaemon.AnswerOf(Post);
    }

    private sealed class Round(string directory) : Asked("round", directory)
    {
        private readonly PqConnection _program = new();

        public override async Task AskAsync(string title)
        {
            var line = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "question.ask",
                ["params"] = new JsonObject
                {
                    ["token"] = ProcessTokens.IssueQuestion(Asker), ["title"] = title, ["key"] = "q",
                    ["questions"] = new JsonArray(new JsonObject { ["id"] = "answer", ["kind"] = "choice", ["options"] = Options() }),
                },
            }.ToJsonString();
            using var reply = JsonDocument.Parse((await Daemon.Questions.HandleLineAsync(_program, line, CancellationToken.None))!);
            var id = reply.RootElement.GetProperty("result").GetProperty("id").GetString();
            Post = Daemon.Posts.Store.List(filter: p => p.Round?.RoundId == id).Single().Id;
        }

        public override JsonObject Reply => new()
        {
            ["id"] = Post, ["answers"] = new JsonObject { ["answer"] = new JsonObject { ["choices"] = new JsonArray("yes") } },
        };
    }
}
