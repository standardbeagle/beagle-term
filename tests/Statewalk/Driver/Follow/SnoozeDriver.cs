using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/snoozed-comes-back.kdl against <see cref="ResumableDaemon"/>: a terminal's question under a key, which the user puts off
/// for an hour. The posts read the test clock, which goes on over the daemons; <c>daemonDies</c> is another daemon over the same
/// files, which takes the terminal over and settles in <c>settles</c> and <c>settlesLate</c>.
/// </summary>
sealed class SnoozeDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-question-to-put-off";
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly List<ResumableDaemon> _ended = [];
    private ResumableDaemon? _daemon;
    private bool _starting;
    private bool _waiting;
    private int _words;
    private int _times;
    private string _post = "";

    private ResumableDaemon Daemon => _daemon!;

    public async Task<Reply?> StartAsync()
    {
        _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), postTime: _time);
        Daemon.Run(_asker, "asker", "bash");
        var (id, refused) = await AskAsync();
        _post = id ?? "";
        return refused is null ? null : Reply.Fault($"the question was refused: {refused.Code}");
    }

    public void Dispose()
    {
        foreach (var d in _ended) d.Dispose();
        _daemon?.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    /// <summary>The question, each time with other words, under one key.</summary>
    private async Task<(string? Id, Reply? Refused)> AskAsync()
    {
        var frame = await Rpc.CallAsync(Daemon.Posts, Daemon.NewPeer(), "notice.post", new JsonObject
        {
            ["callerToken"] = ProcessTokens.Issue(_asker), ["kind"] = "action", ["title"] = "Ship it?", ["scope"] = "host", ["key"] = "ship",
            ["body"] = $"Build {++_words} is ready.",
            ["question"] = new JsonObject
            {
                ["options"] = new JsonArray(
                    new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" }),
            },
        });
        return Rpc.Refusal(frame) is { } refused ? (null, refused)
            : (frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString(), null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "opens":
                return await UserAsync("post.read", new JsonObject());
            case "marksRead":
                return await UserAsync("post.read", new JsonObject { ["clear"] = true });
            case "snoozes":
                // Another moment each time, never later than the hour the clock then moves: the same time again would change nothing.
                return await SnoozeAsync(new JsonObject { ["until"] = (_time.GetUtcNow() + Hour - TimeSpan.FromSeconds(++_times)).ToString("o") });
            case "wakes":
                return await SnoozeAsync(new JsonObject());
            case "answers":
                return Rpc.Refusal(await Daemon.AnswerAsync(_post)) ?? Reply.Done();
            case "withdraws":
                return Rpc.Refusal(await Rpc.CallAsync(Daemon.Posts, Daemon.NewPeer(), "notice.withdraw",
                    new JsonObject { ["callerToken"] = ProcessTokens.Issue(_asker), ["id"] = _post })) ?? Reply.Done();
            case "corrects":
            case "correctsSnoozed":
                var (id, refused) = await AskAsync();
                return refused ?? (id == _post ? Reply.Done() : Reply.Fault("the question asked again became another post"));
            case "hourPasses":
            case "hourPassesOff":
                _time.Advance(Hour);
                return Reply.Done();
            case "daemonDies":
                Daemon.Stop();
                Daemon.Messages.Mailboxes.Freeze();
                _ended.Add(Daemon);
                _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), settled: false, postTime: _time);
                _starting = true;
                return Reply.Done();
            case "settles":
            case "settlesLate":
                Daemon.Run(_asker, "asker", "bash");
                await Daemon.SettleAsync();
                _starting = false;
                return Reply.Done();
            case "findsAnother":
                Daemon.HoldsAll(false);
                _waiting = true;
                return Reply.Done();
            case "anotherLetsGo":
                Daemon.HoldsAll(true);
                _waiting = false;
                return Reply.Done();
            case "anotherLetsGoLate":
                Daemon.HoldsAll(true);
                _waiting = false;
                // Nobody tells the posts: their own alarm finds it out.
                _time.Advance(PostStore.SnoozeCheck);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>The daemon answers with how many it put off or brought back: none is its refusal.</summary>
    private async Task<Reply> SnoozeAsync(JsonObject args)
    {
        args["ids"] = new JsonArray(_post);
        var frame = await Rpc.CallAsync(Daemon.Posts, Daemon.Window, "post.snooze", args);
        return Rpc.Refusal(frame) ?? (frame.GetProperty("result").GetProperty("snoozed").GetInt32() == 0 ? Reply.Refused("nothing", "no post changed") : Reply.Done());
    }

    private async Task<Reply> UserAsync(string method, JsonObject args)
    {
        args["ids"] = new JsonArray(_post);
        return Rpc.Refusal(await Rpc.CallAsync(Daemon.Posts, Daemon.Window, method, args)) ?? Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var post = Daemon.Posts.Store.Get(_post);
        var gone = post is null || post.State != Post.Open;
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Daemon" => _starting ? "Starting" : _waiting ? "Waiting" : "Up",
            "Message" => gone ? "Gone" : Listing(Daemon.Shown(_post)),
            "Mark" => gone || post!.ReadAt is not null ? "Seen" : "New",
            _ => gone || Daemon.Posts.Store.SnoozedUntil(post!) is not { } until ? "Off" : until > _time.GetUtcNow().UtcDateTime ? "Running" : "Passed",
        }));
    }

    /// <summary>Where the window has it. Its list and its count are one word of the daemon's, and a time never stands beside a listed post.</summary>
    private static string Listing(JsonElement p)
    {
        bool Is(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        var snoozed = p.TryGetProperty("snoozedUntil", out var until) && until.ValueKind == JsonValueKind.String;
        if (Is("needsYou") == Is("cleared")) return "Contradictory";
        return snoozed ? Is("cleared") ? "Snoozed" : "Contradictory" : Is("cleared") ? "PutAway" : "Listed";
    }
}
