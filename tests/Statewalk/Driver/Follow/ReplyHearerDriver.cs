using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/reply-has-a-hearer.kdl against <see cref="ResumableDaemon"/>: a terminal posts a notice whose button opens a file,
/// and the window reads it and replies. <c>endsResumable</c> records a claude conversation for the terminal before it ends;
/// <c>daemonDies</c> is another daemon over the same files, which settles in <c>takenBack</c> and <c>notThere</c>.
/// Observed: the post's last change a window was told of (post.get's words when it was told of none), and the mail that waits.
/// </summary>
sealed class ReplyHearerDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-notice-with-a-file";
    private const string Words = "leave it running until six";

    private readonly string _poster = "sw-poster-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<ResumableDaemon> _ended = [];
    private ResumableDaemon _daemon = new(directory, new FakeTimeProvider(DateTimeOffset.UtcNow));
    private bool _unknown;
    private string _post = "";

    public async Task<Reply?> StartAsync()
    {
        _daemon.Run(_poster, "poster", "bash");
        var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.post", new JsonObject
        {
            ["callerToken"] = ProcessTokens.Issue(_poster), ["kind"] = "action", ["title"] = "The nightly check found a problem", ["scope"] = "host",
            ["actions"] = new JsonArray(new JsonObject { ["id"] = "show", ["label"] = "Show details", ["effect"] = "open-file:/src/report.md" }),
        });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"the notice was refused: {refused.Code}");
        _post = frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
        return null;
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        ProcessTokens.Revoke(_poster);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "endsResumable":
                _daemon.Record(_poster, "claude", "--session-id", ResumableDaemon.Conversation);
                await _daemon.Follow.Schedule();
                return await _daemon.EndAsync(_poster) ? Reply.Done() : Reply.Fault("the terminal did not end");
            case "ends":
                return await _daemon.EndAsync(_poster) ? Reply.Done() : Reply.Fault("the terminal did not end");
            case "daemonDies":
                _daemon.Stop();
                _daemon.Messages.Mailboxes.Freeze();
                _ended.Add(_daemon);
                _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), settled: false);
                _unknown = true;
                return Reply.Done();
            case "takenBack":
            case "notThere":
                if (r.Action == "takenBack") _daemon.Run(_poster, "poster", "bash");
                await _daemon.SettleAsync();
                _unknown = false;
                return Reply.Done();
            case "read":
            case "readLate":
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.read", new JsonObject { ["ids"] = new JsonArray(_post) })) ?? Reply.Done();
            case "reply":
                return Rpc.Refusal(await SendAsync()) ?? Reply.Done();
            case "replyLate":
                return await RefusedAsync("poster-gone");
            case "replyEarly":
                return await RefusedAsync("starting");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task<System.Text.Json.JsonElement> SendAsync() =>
        Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.answer", new JsonObject { ["id"] = _post, ["text"] = Words });

    private async Task<Reply> RefusedAsync(string reason)
    {
        var frame = await SendAsync();
        var told = frame.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var why) ? why.GetString() : null;
        return told == reason ? Reply.Done() : Reply.Fault($"the reply was told '{told ?? "taken"}', not '{reason}'");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var post = _daemon.Posts.Store.Get(_post)!;
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Poster" => _unknown ? "Unknown" : _daemon.IsLive(_poster) ? "Running" : _daemon.Follow.AwaitsResume(_poster) ? "Resumable" : "Ended",
            "Notice" => !InboxRule.IsOpen(post) ? "Closed" : post.ReadAt is null ? "Unread" : "Read",
            "Box" => _daemon.ShownReplyable(_post) ? "Shown" : "Hidden",
            _ => post.Answer?.Text == Words ? "Kept" : "None",
        }));
    }
}
