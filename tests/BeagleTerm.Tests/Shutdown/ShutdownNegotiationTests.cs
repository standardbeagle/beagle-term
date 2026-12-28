using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>The window's half of a replacement: it waits for the DAEMON's go-ahead, and only a cancelled plan stops it.</summary>
public sealed class ShutdownNegotiationTests
{
    private static JsonRpcResponse Ok(string json) => new(1, JsonDocument.Parse(json).RootElement.Clone(), null);
    private static JsonRpcResponse Err() => new(1, null, new JsonRpcError(-32601, "Method not found"));

    private sealed class Daemon(params JsonRpcResponse[] answers)
    {
        public readonly List<string> Methods = [];
        private int _next;
        public Task<JsonRpcResponse> Send(string method, object? args, CancellationToken ct)
        {
            Methods.Add(method);
            return Task.FromResult(answers[Math.Min(_next++, answers.Length - 1)]);
        }
    }

    /// <summary>
    /// One second per delay, in step: time moves only once the code has armed its next delay. Advancing freely let a
    /// loaded machine run the clock past the plan's deadline between two polls, and the last poll never happened.
    /// </summary>
    private static async Task<bool> Run(Daemon d)
    {
        var time = new ArmedTime();
        var task = ShutdownNegotiation.WaitForGoAheadAsync(d.Send, "newer build", TimeSpan.FromSeconds(1), null, CancellationToken.None, time);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        var fired = 0;
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (time.Armed > fired)
            {
                fired++;
                time.Advance(TimeSpan.FromSeconds(1));
            }
            else await Task.WhenAny(task, Task.Delay(1));
        }
        return await task.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AnOlderDaemonThatDoesNotKnowTheMethod_IsReplacedAtOnce()
    {
        var d = new Daemon(Err());
        Assert.True(await Run(d));
        Assert.Equal(["server.announceShutdown"], d.Methods);
    }

    [Fact]
    public async Task APlanThatProceedsImmediately_GoesAheadWithoutPolling()
    {
        var d = new Daemon(Ok("""{"pending":false,"proceeding":true,"remainingMs":0}"""));
        Assert.True(await Run(d));
        Assert.Single(d.Methods);
    }

    [Fact]
    public async Task APendingPlan_IsWaitedOn_UntilTheDaemonSaysItIsProceeding()
    {
        var d = new Daemon(
            Ok("""{"pending":true,"remainingMs":30000}"""),
            Ok("""{"pending":true,"plan":{"remainingMs":20000}}"""),
            Ok("""{"pending":false,"proceeding":true,"plan":{"state":"proceeding"}}"""));
        Assert.True(await Run(d));
        Assert.Equal(["server.announceShutdown", "server.shutdownStatus", "server.shutdownStatus"], d.Methods);
    }

    [Fact]
    public async Task APlanTheUserCancelled_KeepsTheOldServer()
    {
        var d = new Daemon(
            Ok("""{"pending":true,"remainingMs":30000}"""),
            Ok("""{"pending":true,"plan":{"remainingMs":20000}}"""),
            Ok("""{"pending":false,"proceeding":false}"""));
        Assert.False(await Run(d));
    }

    [Fact]
    public async Task ADaemonThatStopsAnswering_DoesNotHoldTheReplacementHostage()
    {
        var d = new Daemon(Ok("""{"pending":true,"remainingMs":30000}"""), Err());
        Assert.True(await Run(d));
    }

    private const string Asks = """{"pending":true,"plan":{"remainingMs":0,"askUnsaved":true,"unsaved":[{"processId":"a"}]}}""";

    /// <summary>The question has no deadline: this side used to replace 30 s after the plan's own.</summary>
    [Fact]
    public async Task WhileTheDaemonAsksAboutUnsavedText_NoTimeIsAGoAhead()
    {
        var d = new Daemon([Ok("""{"pending":true,"remainingMs":0,"plan":{"askUnsaved":true}}"""),
            .. Enumerable.Repeat(Ok(Asks), 120), Ok("""{"pending":false,"proceeding":false}""")]);
        Assert.False(await Run(d));
        Assert.Equal(122, d.Methods.Count);
    }

    /// <summary>"When idle", chosen after "now": the plan has no deadline any more, and asks nothing yet.</summary>
    [Fact]
    public async Task APlanSwitchedToIdle_IsWaitedForAsLongAsItTakes()
    {
        var d = new Daemon([Ok("""{"pending":true,"remainingMs":30000,"plan":{"askUnsaved":true}}"""),
            .. Enumerable.Repeat(Ok("""{"pending":true,"plan":{"askUnsaved":true,"untilIdle":true,"working":1}}"""), 200),
            Ok("""{"pending":false,"proceeding":false}""")]);
        Assert.False(await Run(d));
    }

    /// <summary>A lost reply says nothing about the plan: the server is asked what it holds.</summary>
    [Theory]
    [InlineData("""{"pending":true,"plan":{"askUnsaved":true}}""", false)] // it took it, and was cancelled later
    [InlineData("""{"pending":false,"proceeding":false}""", false)] // it did not take it
    [InlineData(null, true)] // it answers nothing at all: replaced, as before
    public async Task WhenTheReplyToTheAnnouncementIsLost_TheServerSaysWhatItHolds(string? status, bool replaces)
    {
        var asked = 0;
        Task<JsonRpcResponse> Send(string method, object? args, CancellationToken ct)
        {
            if (method == "server.announceShutdown" || status is null) throw new IOException("lost");
            return Task.FromResult(Ok(asked++ == 0 ? status : """{"pending":false,"proceeding":false}"""));
        }
        Assert.Equal(replaces, await ShutdownNegotiation.WaitForGoAheadAsync(Send, "r", TimeSpan.FromMilliseconds(1), null, CancellationToken.None));
    }

    /// <summary>The bridge ends a request that takes too long as cancelled, though nobody cancelled the wait.</summary>
    [Theory]
    [InlineData("server.announceShutdown")]
    [InlineData("server.shutdownStatus")]
    public async Task ARequestThatTakesTooLong_ReplacesNothing_AndEndsThePlan(string slow)
    {
        var methods = new List<string>();
        Task<JsonRpcResponse> Send(string method, object? args, CancellationToken ct)
        {
            methods.Add(method);
            if (method == slow) throw new TaskCanceledException();
            return Task.FromResult(Ok(method == "server.announceShutdown" ? """{"pending":true,"remainingMs":30000,"plan":{"id":"sd-1","askUnsaved":true}}"""
                : """{"pending":false,"proceeding":false}"""));
        }
        Assert.False(await ShutdownNegotiation.WaitForGoAheadAsync(Send, "r", TimeSpan.FromMilliseconds(1), null, CancellationToken.None));
        Assert.Equal(slow == "server.shutdownStatus", methods.Contains("server.cancelShutdown"));
    }

    /// <summary>The question can be open unseen when the bridge breaks, so from a daemon that may ask silence is no go-ahead.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADaemonThatMayAsk_AndStopsAnswering_IsNotReplaced(bool seen)
    {
        var d = new Daemon([Ok("""{"pending":true,"remainingMs":30000,"plan":{"id":"sd-1","askUnsaved":true}}"""), .. seen ? [Ok(Asks)] : Array.Empty<JsonRpcResponse>(), Err()]);
        Assert.False(await Run(d));
        Assert.Equal("server.cancelShutdown", d.Methods[^1]); // or it would go on asking for nothing
    }

    /// <summary>The window ends the plan it started when its upgrade does not come, by its id; a plan it only joined is another's.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAPlanStartedHere_IsKnownForTakingBack(bool joined)
    {
        var plans = new List<string>();
        var d = new Daemon(Ok($$"""{"id":"sd-1","pending":false,"proceeding":true,"alreadyPending":{{(joined ? "true" : "false")}}}"""));
        Assert.True(await ShutdownNegotiation.WaitForGoAheadAsync(d.Send, "r", null, null, CancellationToken.None, onPlan: plans.Add));
        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Replace,
            await ShutdownNegotiation.WaitUntilIdleAsync(d.Send, "r", null, null, CancellationToken.None, onPlan: plans.Add));
        Assert.Equal(joined ? "" : "sd-1,sd-1", string.Join(",", plans));
    }

    /// <summary>
    /// A window that restarted, or lost its connection, knows no id: the automatic upgrade's own plan is found on the server, or it would
    /// hold every chat's queue with nobody left to end it. Any other plan is left alone.
    /// </summary>
    [Theory]
    [InlineData("window", ShutdownNegotiation.AutomaticReason, true, true)]
    [InlineData("operator", ShutdownNegotiation.AutomaticReason, true, false)]
    [InlineData("window", "replaced by a newer build", true, false)]
    [InlineData("window", ShutdownNegotiation.AutomaticReason, false, false)]
    public async Task AnAutomaticUpgradesPlan_IsEndedByTheNextWindowToo(string by, string reason, bool live, bool ended)
    {
        var d = new Daemon(Ok($$$"""{"pending":false,"proceeding":true,"plan":{"id":"sd-1","action":"replace","requestedBy":"{{{by}}}","reason":"{{{reason}}}","liveUpgrade":{{{(live ? "true" : "false")}}}}}"""),
            Ok("""{"cancelled":true}"""));
        await ShutdownNegotiation.GiveUpAsync(d.Send, null, "not now", CancellationToken.None);
        Assert.Equal(ended ? "server.shutdownStatus,server.cancelShutdown" : "server.shutdownStatus", string.Join(",", d.Methods));
    }

    /// <summary>
    /// The user keeps the older server. The window that announced the plan also ends one that proceeds. A choice made before this
    /// connection ends the replace it meant, and not a stop or a replace that somebody else asked for since.
    /// </summary>
    [Theory]
    [InlineData(false, false, "replace", "window", "server.cancelShutdown")]
    [InlineData(true, false, "replace", "window", "server.cancelShutdown,server.cancelShutdown+notComing")]
    [InlineData(true, true, "replace", "window", "server.shutdownStatus,server.cancelShutdown,server.cancelShutdown+notComing")]
    [InlineData(false, true, "replace", "window", "server.shutdownStatus,server.cancelShutdown")]
    [InlineData(false, true, "replace", "operator", "server.shutdownStatus")]
    [InlineData(false, true, "stop", "window", "server.shutdownStatus")]
    public async Task KeepingTheServer_EndsThePlanToReplaceIt(bool own, bool late, string action, string by, string expected)
    {
        var d = new ByMethod(new()
        {
            ["server.shutdownStatus"] = [Ok($$$"""{"pending":true,"plan":{"id":"sd-1","action":"{{{action}}}","requestedBy":"{{{by}}}"}}""")],
            ["server.cancelShutdown"] = [Ok("""{"cancelled":false,"reason":"proceeding","id":"sd-1"}""")],
        });
        await ShutdownNegotiation.KeepServerAsync(d.Send, own ? "sd-1" : null, late, CancellationToken.None);
        Assert.Equal(expected, string.Join(",", d.Calls.Select(c => c.Method + (c.Args.Contains("\"notComing\":true") ? "+notComing" : ""))));
    }

    /// <summary>Chosen on the alert of one plan: the server is asked to end that one, and refuses when another has taken its place.</summary>
    [Fact]
    public async Task KeepingTheServer_NamesThePlanTheUserWasShown()
    {
        var d = new ByMethod(new() { ["server.cancelShutdown"] = [Ok("""{"cancelled":true}""")] });
        await ShutdownNegotiation.KeepServerAsync(d.Send, null, onlyAWindowsReplace: false, CancellationToken.None, shownPlan: "sd-7");
        Assert.Contains("\"id\":\"sd-7\"", Assert.Single(d.Calls).Args);
    }

    // ---- replace when idle -------------------------------------------------------------------------------

    /// <summary>A daemon that answers by method, each method's answers in turn (the last repeats).</summary>
    private sealed class ByMethod(Dictionary<string, JsonRpcResponse[]> answers)
    {
        public readonly List<(string Method, string Args)> Calls = [];
        private readonly Dictionary<string, int> _next = [];
        public Task<JsonRpcResponse> Send(string method, object? args, CancellationToken ct)
        {
            Calls.Add((method, args is null ? "" : JsonSerializer.Serialize(args)));
            if (!answers.TryGetValue(method, out var list)) return Task.FromResult(Err());
            var i = _next.GetValueOrDefault(method);
            _next[method] = i + 1;
            return Task.FromResult(list[Math.Min(i, list.Length - 1)]);
        }
    }

    /// <summary>
    /// Advances fake time one second at a time until the wait under test completes. The delays it awaits
    /// (<c>Task.Delay(…, TimeProvider)</c>) resume on the thread pool, so a second advanced before the code got back to
    /// its next delay is a second it never saw. This used to stop after a fixed number of advances and then wait for
    /// real time: under full-suite load the continuations fell behind, the advances ran out, and the test sat out
    /// its two-minute hang bound (twice in one day, each time a different test of this class). So it keeps advancing
    /// as long as it takes, bounded by wall-clock time instead, and gives each continuation a real moment to land.
    /// </summary>
    private static async Task<T> Drive<T>(Task<T> task, FakeTimeProvider time)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(task, Task.Delay(1));
        }
        return await task.WaitAsync(TestTimeouts.Hang);
    }

    private const string Preview = """{"total":2,"working":1,"needsInput":0,"idle":1,"terminals":[]}""";

    [Fact]
    public async Task WhenIdle_AsksTheDaemonForAnUntilIdlePlan_AndWaitsPastAnyGrace_UntilItProceeds()
    {
        var pending = Ok("""{"pending":true,"plan":{"untilIdle":true,"action":"replace"}}""");
        var statuses = Enumerable.Repeat(pending, 300).Append(Ok("""{"pending":false,"proceeding":true,"plan":{"state":"proceeding"}}""")).ToArray();
        var d = new ByMethod(new()
        {
            ["server.shutdownPreview"] = [Ok(Preview)],
            ["server.announceShutdown"] = [Ok("""{"pending":true,"untilIdle":true}""")],
            ["server.shutdownStatus"] = statuses,
        });
        var time = new FakeTimeProvider();
        var outcome = await Drive(ShutdownNegotiation.WaitUntilIdleAsync(d.Send, "newer build", TimeSpan.FromSeconds(1), null, CancellationToken.None, time), time);

        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Replace, outcome);
        var announce = d.Calls.Single(c => c.Method == "server.announceShutdown");
        Assert.Contains("\"untilIdle\":true", announce.Args);
        Assert.Contains("\"action\":\"replace\"", announce.Args);
        // Five minutes of polls — ten times the 30s grace — and it was never treated as a go-ahead.
        Assert.True(d.Calls.Count(c => c.Method == "server.shutdownStatus") > 300);
    }

    [Fact]
    public async Task WhenIdle_ACancelledPlan_KeepsTheOldServer()
    {
        var d = new ByMethod(new()
        {
            ["server.shutdownPreview"] = [Ok(Preview)],
            ["server.announceShutdown"] = [Ok("""{"pending":true,"untilIdle":true}""")],
            ["server.shutdownStatus"] = [Ok("""{"pending":true,"plan":{"untilIdle":true}}"""), Ok("""{"pending":false,"proceeding":false}""")],
        });
        var time = new FakeTimeProvider();
        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Keep,
            await Drive(ShutdownNegotiation.WaitUntilIdleAsync(d.Send, "r", TimeSpan.FromSeconds(1), null, CancellationToken.None, time), time));
    }

    [Fact]
    public async Task WhenIdle_ADaemonThatStopsAnswering_IsNeverAGoAhead()
    {
        var d = new ByMethod(new()
        {
            ["server.shutdownPreview"] = [Ok(Preview)],
            ["server.announceShutdown"] = [Ok("""{"pending":true,"untilIdle":true}""")],
            ["server.shutdownStatus"] = [Ok("""{"pending":true,"plan":{"untilIdle":true}}"""), Err()],
        });
        var time = new FakeTimeProvider();
        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Abandoned,
            await Drive(ShutdownNegotiation.WaitUntilIdleAsync(d.Send, "r", TimeSpan.FromSeconds(1), null, CancellationToken.None, time), time));
    }

    [Fact]
    public async Task WhenIdle_AnOlderDaemon_IsNeverAnnouncedTo_AndIsWatchedFromHere_UntilNothingIsBusy()
    {
        // A daemon without the preview predates untilIdle: an announce would be a plain 30s replace.
        var d = new ByMethod(new()
        {
            ["process.listActivity"] =
            [
                Ok("""{"processes":[{"processId":"a","name":"claude","state":"working"},{"processId":"b","name":"bash","state":"idle"}]}"""),
                Ok("""{"processes":[{"processId":"a","name":"claude","state":"needs-input"}]}"""),
                Ok("""{"processes":[{"processId":"a","name":"claude","state":"idle"},{"processId":"f","name":"feed","state":"working","readonly":true}]}"""),
            ],
        });
        var time = new FakeTimeProvider();
        var outcome = await Drive(ShutdownNegotiation.WaitUntilIdleAsync(d.Send, "r", TimeSpan.FromSeconds(1), null, CancellationToken.None, time), time);

        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Replace, outcome);
        Assert.DoesNotContain(d.Calls, c => c.Method == "server.announceShutdown");
        Assert.Equal(3, d.Calls.Count(c => c.Method == "process.listActivity"));
    }

    [Fact]
    public async Task Resume_PicksUpOnlyAnUntilIdleReplace_AndNeverStartsOne()
    {
        var none = new ByMethod(new() { ["server.shutdownStatus"] = [Ok("""{"pending":false,"proceeding":false}""")] });
        Assert.Null(await ShutdownNegotiation.ResumeUntilIdleAsync(none.Send, TimeSpan.FromSeconds(1), null, CancellationToken.None));

        var grace = new ByMethod(new() { ["server.shutdownStatus"] = [Ok("""{"pending":true,"plan":{"action":"replace","untilIdle":false}}""")] });
        Assert.Null(await ShutdownNegotiation.ResumeUntilIdleAsync(grace.Send, TimeSpan.FromSeconds(1), null, CancellationToken.None));

        // An automatic upgrade that could not be taken back: "Later" must not turn into a replace when the chats are done.
        var automatic = new ByMethod(new()
        {
            ["server.shutdownStatus"] = [Ok($$$"""{"pending":false,"proceeding":true,"plan":{"action":"replace","untilIdle":true,"id":"sd-1","requestedBy":"window","liveUpgrade":true,"reason":"{{{ShutdownNegotiation.AutomaticReason}}}"}}""")],
            ["server.cancelShutdown"] = [Ok("""{"cancelled":true}""")],
        });
        Assert.Null(await ShutdownNegotiation.ResumeUntilIdleAsync(automatic.Send, TimeSpan.FromSeconds(1), null, CancellationToken.None));
        Assert.Contains(automatic.Calls, c => c.Method == "server.cancelShutdown"); // nor may it go on holding the queues

        var held = new ByMethod(new()
        {
            ["server.shutdownStatus"] =
            [
                Ok("""{"pending":true,"plan":{"action":"replace","untilIdle":true}}"""),
                Ok("""{"pending":false,"proceeding":true,"plan":{"action":"replace","untilIdle":true,"state":"proceeding"}}"""),
            ],
        });
        var time = new FakeTimeProvider();
        Assert.Equal(ShutdownNegotiation.IdleWaitOutcome.Replace,
            await Drive(ShutdownNegotiation.ResumeUntilIdleAsync(held.Send, TimeSpan.FromSeconds(1), null, CancellationToken.None, time), time));
        Assert.DoesNotContain(held.Calls, c => c.Method == "server.announceShutdown");
    }

    [Fact]
    public void LegacyPreview_CountsLikeTheDaemon_AndSkipsReadOnlyFeeds()
    {
        var p = LegacyPreview.FromActivity(JsonDocument.Parse(
            """{"processes":[{"processId":"a","name":"claude","state":"working"},{"processId":"b","state":"needs-input"},{"processId":"c","name":"bash","state":"idle"},{"processId":"f","state":"working","readonly":true}]}""").RootElement);
        Assert.Equal((3, 1, 1, 1), (p.Total, p.Working, p.NeedsInput, p.Idle));
        Assert.True(p.Busy);
        var wire = JsonSerializer.Serialize(p.Wire());
        Assert.Contains("\"legacy\":true", wire);
        Assert.Contains("\"name\":\"b\"", wire);
    }
}
