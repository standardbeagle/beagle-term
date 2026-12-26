using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/errand-stands.kdl against <see cref="ResumableDaemon"/>: a release that waits for the user's approval on GitHub, posted under
/// a key by a terminal. <see cref="ErrandWatch"/> asks a <c>gh</c> that reads the place when it is asked and answers when the model lets it.
/// </summary>
sealed class ErrandDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-release-to-approve";

    /// <summary>One request: what the place said when it was asked, held until <see cref="Release"/>.</summary>
    private sealed class HeldGh(Func<bool> asks) : IGitHubCli
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool? _waits;
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _release.TrySetResult();

        public async Task<CliAnswer?> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            // One look is one answer, however many requests it takes.
            var waits = _waits ??= asks();
            var said = args[^1].EndsWith("/pending_deployments", StringComparison.Ordinal) ? """[{"reviewers":[{"type":"User"}]}]"""
                : args[^1].EndsWith("/approvals", StringComparison.Ordinal) ? "[]"
                : waits ? """{"status":"waiting","conclusion":null}""" : """{"status":"completed","conclusion":"success"}""";
            Asked.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return new CliAnswer(said, "", 0);
        }
    }

    private readonly string _poster = "sw-poster-" + Guid.NewGuid().ToString("N")[..8];
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly List<ResumableDaemon> _ended = [];
    private ResumableDaemon? _daemon;
    private (HeldGh Gh, ErrandWatch Watch, Task Done, bool SawAsks, string Url)? _look;
    private bool _asks = true;
    private bool _runs = true;
    private int _release;
    private string _post = "";

    private ResumableDaemon Daemon => _daemon!;
    private string Url => $"https://github.com/acme/web/actions/runs/{_release}";

    public async Task<Reply?> StartAsync()
    {
        _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), postTime: _time);
        Daemon.Run(_poster, "poster", "bash");
        return await PostAsync();
    }

    public void Dispose()
    {
        _look?.Gh.Release();
        _look?.Watch.Dispose();
        foreach (var d in _ended) d.Dispose();
        _daemon?.Dispose();
        ProcessTokens.Revoke(_poster);
    }

    /// <summary>The next release under the one key. Null, or the refusal.</summary>
    private async Task<Reply?> PostAsync()
    {
        _release++;
        var frame = await Rpc.CallAsync(Daemon.Posts, Daemon.NewPeer(), "notice.post", new JsonObject
        {
            ["callerToken"] = ProcessTokens.Issue(_poster), ["title"] = $"Approve release {_release}", ["scope"] = "host", ["key"] = "release",
            ["errand"] = new JsonObject { ["url"] = Url },
        });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"the errand was refused: {refused.Code}");
        _post = frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "opens":
                return await UserAsync("post.read", new JsonObject());
            case "marksRead":
                return await UserAsync("post.read", new JsonObject { ["clear"] = true });
            case "dismisses":
                return await UserAsync("post.dismiss", new JsonObject());
            case "snoozes":
                return await UserAsync("post.snooze", new JsonObject { ["until"] = (_time.GetUtcNow() + TimeSpan.FromHours(1)).ToString("o") });
            case "wakes":
                return await UserAsync("post.snooze", new JsonObject());
            case "approves":
                _asks = false;
                return Reply.Done();
            case "reposts":
                _asks = true;
                return await PostAsync() ?? Reply.Done();
            case "looks":
            case "looksDone":
                var gh = new HeldGh(() => _asks);
                var watch = new ErrandWatch(Daemon.Posts.Store, gh, _time);
                var look = watch.LookAsync(CancellationToken.None);
                if (await Task.WhenAny(gh.Asked.Task, look, Task.Delay(TimeSpan.FromSeconds(20))) != gh.Asked.Task) return Reply.Fault("the place was not looked at");
                _look = (gh, watch, look, _asks, Url);
                return Reply.Done();
            case "lookEnds":
            case "lookEndsDone":
            case "lookEndsStale":
                await EndLookAsync();
                return Reply.Done();
            case "posterEnds":
                _runs = false;
                return await Daemon.EndAsync(_poster) ? Reply.Done() : Reply.Fault("the terminal did not end");
            case "daemonDies":
                Daemon.Stop();
                Daemon.Messages.Mailboxes.Freeze();
                // What the dead one still learns reaches nobody.
                if (_look is not null) await EndLookAsync();
                _ended.Add(Daemon);
                _daemon = new ResumableDaemon(directory, new FakeTimeProvider(DateTimeOffset.UtcNow), settled: false, postTime: _time);
                if (_runs) Daemon.Run(_poster, "poster", "bash");
                await Daemon.SettleAsync();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task EndLookAsync()
    {
        var look = _look!.Value;
        look.Gh.Release();
        await look.Done.WaitAsync(TimeSpan.FromSeconds(20));
        look.Watch.Dispose();
        _look = null;
    }

    private async Task<Reply> UserAsync(string method, JsonObject args)
    {
        args["ids"] = new JsonArray(_post);
        return Rpc.Refusal(await Rpc.CallAsync(Daemon.Posts, Daemon.Window, method, args)) ?? Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Daemon" => "Up",
        "Poster" => _runs ? "Runs" : "Ended",
        "Place" => _asks ? "Asks" : "Done",
        "Look" => _look is not { } look ? "None" : look.SawAsks ? "SawAsks" : look.Url == Url ? "SawDone" : "Stale",
        _ => Daemon.Posts.Store.Get(_post) is not { InQueue: true } ? "Gone" : Listing(Daemon.Shown(_post)),
    }));

    /// <summary>Where the window has it: the line stands exactly while it is counted.</summary>
    private static string Listing(JsonElement p)
    {
        bool Is(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        if (!p.TryGetProperty("errand", out var e) || e.ValueKind != JsonValueKind.Object || e.GetProperty("state").GetString() != "waiting") return "Contradictory";
        var snoozed = p.TryGetProperty("snoozedUntil", out var until) && until.ValueKind == JsonValueKind.String;
        return snoozed != Is("needsYou") && snoozed == Is("cleared") ? snoozed ? "PutOff" : "Standing" : "Contradictory";
    }
}
