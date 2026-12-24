using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// What the user cleared or ignored of the terminals that need them (<see cref="WaitAttention"/>), and
/// <c>process.setAttention</c>, which says so. The races are walked by tests/Statewalk/models/needs-you-clear-race.kdl.
/// </summary>
public class WaitAttentionTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc);
    private const string Id = "p1";

    /// <summary>A wait read off the screen; <paramref name="reported"/> makes it one the program said itself.</summary>
    private static ActivityClassifier.Verdict Waits(string words, bool reported = false) =>
        new(ActivityClassifier.NeedsInput, words, ReportedAt: reported ? T0 : null);
    private static readonly ActivityClassifier.Verdict Works = new(ActivityClassifier.Working);

    /// <summary>A terminal whose first ask was cleared at T0.</summary>
    private static (WaitAttention Waits, long Ask) Cleared(string words = "Allow?", bool reported = false)
    {
        var waits = new WaitAttention();
        var ask = waits.Observe(Id, Waits(words, reported), 0, T0)!.Ask!.Value;
        Assert.True(waits.Clear(Id, ask));
        return (waits, ask);
    }

    [Fact]
    public void AClearedAsk_StaysCleared_HoweverOftenItIsReportedOrRedrawn()
    {
        var (waits, ask) = Cleared();
        for (var s = 1; s <= 60; s++)
            Assert.Equal(new WaitAttention.View(ask, Cleared: true, Ignored: false), waits.Observe(Id, Waits($"Allow? {s}s", reported: s == 30), 0, T0.AddSeconds(s)));
    }

    [Fact]
    public void ARedrawThatReadsAsWorkingForAMoment_IsTheSameAsk()
    {
        var (waits, ask) = Cleared();
        Assert.Null(waits.Observe(Id, Works, 0, T0.AddSeconds(10)));
        Assert.Equal(new WaitAttention.View(ask, true, false), waits.Observe(Id, Waits("Allow ?"), 0, T0.AddSeconds(11)));
    }

    [Fact]
    public void AScreenThatCannotBeRead_DoesNotEndTheAsk()
    {
        var (waits, ask) = Cleared();
        waits.Observe(Id, ActivityClassifier.Verdict.UnknownVerdict, 0, T0.AddSeconds(1));
        Assert.Equal(new WaitAttention.View(ask, true, false), waits.Observe(Id, Waits("Allow?"), 0, T0.AddMinutes(5)));
    }

    [Theory]
    [InlineData("answered")]      // the same words after a key that can answer
    [InlineData("other words")]   // the program itself says something else
    [InlineData("worked")]        // it stopped waiting for longer than a redraw
    [InlineData("paused")]        // a redraw's pause, and then other words
    public void ANewAsk_Shows_AfterTheLastWasCleared(string how)
    {
        var (waits, ask) = Cleared(reported: true);
        var next = how switch
        {
            "answered" => waits.Observe(Id, Waits("Allow?", reported: true), 1, T0.AddSeconds(1)),
            "other words" => waits.Observe(Id, Waits("Delete it?", reported: true), 0, T0.AddSeconds(1)),
            "worked" => After(Works, 1, waits.Observe, Waits("Allow?"), 4),
            _ => After(Works, 1, waits.Observe, Waits("Delete it?"), 2),
        };
        Assert.False(next!.Cleared);
        Assert.True(next.Ask > ask);
        // What was cleared late is over: the clear that names it leaves the new one showing.
        Assert.False(waits.Clear(Id, ask));
        Assert.False(waits.Of(Id)!.Cleared);

        static WaitAttention.View? After(ActivityClassifier.Verdict first, int at,
            Func<string, ActivityClassifier.Verdict, long, DateTime, WaitAttention.View?> observe, ActivityClassifier.Verdict then, int later)
        {
            observe(Id, first, 0, T0.AddSeconds(at));
            return observe(Id, then, 0, T0.AddSeconds(later));
        }
    }

    [Fact]
    public void AQuestionThatReplacesAClearedOne_WithNoKeyAndNoPauseSeen_Shows()
    {
        // Answered with the mouse, or given up on by the program, between two ticks.
        var (waits, ask) = Cleared("Allow this edit?");
        var next = waits.Observe(Id, Waits("Run the tests?"), 0, T0.AddSeconds(1))!;
        Assert.False(next.Cleared);
        Assert.True(next.Ask > ask);
    }

    [Fact]
    public void AnAskKnownByNoWords_IsNotTheQuestionThatFollows()
    {
        var (waits, ask) = Cleared("> ");
        Assert.True(waits.Observe(Id, Waits("> "), 0, T0.AddSeconds(1))!.Cleared);
        var next = waits.Observe(Id, Waits("Allow network access?"), 0, T0.AddSeconds(2))!;
        Assert.False(next.Cleared);
        Assert.True(next.Ask > ask);
    }

    [Theory]
    [InlineData("")]
    [InlineData("> ")]
    [InlineData("Allow")]
    public void AHalfDrawnReading_DoesNotLetTheNextQuestionPassForTheClearedOne(string half)
    {
        var (waits, ask) = Cleared("Allow this edit?");
        Assert.True(waits.Observe(Id, Waits(half), 0, T0.AddSeconds(1))!.Cleared);
        var next = waits.Observe(Id, Waits("Allow network access?"), 0, T0.AddSeconds(2))!;
        Assert.False(next.Cleared);
        Assert.True(next.Ask > ask);
    }

    [Fact]
    public void TheProgramsWords_AndTheScreens_AreNotComparedWithEachOther()
    {
        var (waits, ask) = Cleared("Allow this edit?");
        var cleared = new WaitAttention.View(ask, true, false);
        Assert.Equal(cleared, waits.Observe(Id, Waits("Claude needs your permission", reported: true), 0, T0.AddSeconds(1)));
        Assert.Equal(cleared, waits.Observe(Id, Waits("Allow this edit?"), 0, T0.AddSeconds(2)));
        Assert.False(waits.Observe(Id, Waits("Run the tests?"), 0, T0.AddSeconds(3))!.Cleared);
    }

    [Fact]
    public void AnAskThatHadStopped_IsNotWaitingAtTheNextDaemon_AndWhatComesLaterIsAnother()
    {
        var (donor, ask) = Cleared();
        donor.Observe(Id, Works, 0, T0.AddSeconds(1));
        var next = new WaitAttention();
        next.Restore(Id, JsonSerializer.Deserialize<HandedWait>(
            JsonSerializer.Serialize(donor.Describe(Id, 0), HandoverManifest.Json), HandoverManifest.Json), 0);
        Assert.Null(next.Of(Id));
        var later = next.Observe(Id, Waits("Allow?"), 0, T0.AddSeconds(30))!;
        Assert.False(later.Cleared);
        Assert.True(later.Ask > ask);
    }

    [Fact]
    public void TwoAsksWithinAMillisecond_AndAClockThatWentBack_NeverShareAnId()
    {
        var (waits, ask) = Cleared();
        var second = waits.Observe(Id, Waits("Allow?"), 1, T0)!;
        var third = waits.Observe(Id, Waits("Allow?"), 2, T0.AddHours(-1))!;
        Assert.True(ask < second.Ask && second.Ask < third.Ask);
        Assert.False(third.Cleared);
    }

    [Fact]
    public void AnIgnoredTerminal_StaysIgnored_ThroughEveryAsk_UntilItIsTurnedBackOn()
    {
        var waits = new WaitAttention();
        waits.Ignore(Id, true);
        // Said while it waits on nothing too: the user finds it in the ignored list and can turn it back on.
        Assert.Equal(new WaitAttention.View(null, false, true), waits.Observe(Id, Works, 0, T0));
        Assert.True(waits.Observe(Id, Waits("Allow?"), 0, T0.AddSeconds(5))!.Ignored);
        Assert.True(waits.Observe(Id, Waits("Allow?"), 1, T0.AddSeconds(9))!.Ignored);

        waits.Ignore(Id, false);
        // The ask it still waits on was never cleared: it shows.
        Assert.False(waits.Of(Id)!.Ignored);
        Assert.False(waits.Of(Id)!.Cleared);
    }

    [Fact]
    public void ATerminalThatIsGone_IsForgotten()
    {
        var (waits, _) = Cleared();
        waits.Retain(new HashSet<string>());
        Assert.Null(waits.Of(Id));
        Assert.Null(waits.Describe(Id, 0));
    }

    [Fact]
    public void TheNextDaemon_KeepsTheClear_AndCountsKeysFromItsOwnZero()
    {
        var (donor, ask) = Cleared();
        donor.Observe(Id, Waits("Allow?"), 0, T0.AddSeconds(5));
        donor.Ignore(Id, true);
        var handed = JsonSerializer.Deserialize<HandedWait>(
            JsonSerializer.Serialize(donor.Describe(Id, 0), HandoverManifest.Json), HandoverManifest.Json);

        var next = new WaitAttention();
        next.Restore(Id, handed, answers: 40);
        Assert.Equal(new WaitAttention.View(ask, true, true), next.Observe(Id, Waits("Allow?"), 40, T0.AddMinutes(1)));
        Assert.False(next.Observe(Id, Waits("Allow?"), 41, T0.AddMinutes(2))!.Cleared);
    }

    [Fact]
    public void AKeyThatAnsweredBetweenTheLastTickAndTheHandover_IsCounted()
    {
        var (donor, _) = Cleared();
        var next = new WaitAttention();
        next.Restore(Id, donor.Describe(Id, answers: 1), answers: 0);
        Assert.False(next.Observe(Id, Waits("Allow?"), 0, T0.AddMinutes(1))!.Cleared);
    }

    // ── process.setAttention, over a handler and its tick ───────────────────────────────────────

    private sealed class Rig : IDisposable
    {
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly ProcessRpcHandler Handler;
        public readonly ActivityPublisher Publisher;
        public readonly ManagedProcess Process;
        public readonly MemoryStream WindowSink = new(), AgentSink = new();
        public readonly ServerClient Window, Agent;
        private int _id;

        public Rig()
        {
            Handler = new ProcessRpcHandler(new(), Clients);
            Publisher = new ActivityPublisher(Handler);
            Process = new ManagedProcess(new BeagleTerm.Sessions.ProcessModel
            {
                Id = Id, SessionManagerId = "sm", Kind = BeagleTerm.Sessions.ProcessKind.Pty, Command = "claude", Name = "claude",
                StartedAt = T0, Cols = 100, Rows = 30,
            }, new Sessions.HandoverTurnTests.SilentPty(), onExited: null) { ProcessTable = () => [] };
            Handler.SeedProcessForTest(Process);
            Window = Client(WindowSink);
            Agent = Client(AgentSink);
            Assert.True(Window.TryDeclareWindow());
        }

        private ServerClient Client(MemoryStream sink)
        {
            var c = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            return Clients[c.Id] = c;
        }

        public void Ask(DateTime at)
        {
            Process.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:Notification", "Allow?", at);
            Publisher.Poll(at);
        }

        public async Task<JsonElement> CallAsync(ServerClient from, string method, object args)
        {
            var id = ++_id;
            await Handler.HandleAsync(method, from, new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            return Lines(ReferenceEquals(from, Window) ? WindowSink : AgentSink)
                .Last(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
        }

        public static List<JsonElement> Lines(MemoryStream sink) =>
            Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

        public void Dispose() { Publisher.Dispose(); Process.Dispose(); }
    }

    private static string? Reason(JsonElement frame) =>
        frame.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    [Fact]
    public async Task AClear_IsAnswered_AndPushedToEveryWindow_WhileTheTerminalStillNeedsInput()
    {
        using var rig = new Rig();
        rig.Ask(T0);
        var listed = await rig.CallAsync(rig.Window, "process.listActivity", new { window = true });
        var ask = listed.GetProperty("result").GetProperty("processes")[0].GetProperty("attention").GetProperty("ask").GetInt64();

        var reply = (await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = ask, window = true })).GetProperty("result");
        Assert.True(reply.GetProperty("cleared").GetBoolean());
        Assert.True(reply.GetProperty("attention").GetProperty("cleared").GetBoolean());

        rig.Publisher.Poll(T0.AddSeconds(1));
        JsonElement? push = null;
        await EventWaiters.WaitForConditionAsync(() =>
        {
            push = Rig.Lines(rig.WindowSink).Where(l => l.TryGetProperty("method", out var m) && m.GetString() == "process.activity")
                .Select(l => (JsonElement?)l.GetProperty("params")).LastOrDefault(p => p!.Value.GetProperty("attention").GetProperty("cleared").GetBoolean());
            return push is not null;
        }, TestTimeouts.Hang, "the push that says it was cleared", TimeSpan.FromMilliseconds(10));
        Assert.Equal(ActivityClassifier.NeedsInput, push!.Value.GetProperty("state").GetString());
    }

    [Fact]
    public async Task WhatTheUserPutAway_IsWrittenDownAtOnce_AndAPressThatChangedNothingIsNot()
    {
        using var rig = new Rig();
        rig.Ask(T0);
        var ask = rig.Handler.AttentionOf!(Id)!.Ask!.Value;
        var written = 0;
        rig.Handler.AttentionChanged = () => { written++; return Task.CompletedTask; };
        await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = ask - 1, window = true });
        Assert.Equal(0, written);
        await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = ask, window = true });
        await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, ignored = true, window = true });
        Assert.Equal(2, written);
    }

    [Fact]
    public async Task AClearThatNamesAnAskAlreadyOver_SaysSo_AndLeavesTheNextShowing()
    {
        using var rig = new Rig();
        rig.Ask(T0);
        var reply = (await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = 1L, window = true })).GetProperty("result");
        Assert.False(reply.GetProperty("cleared").GetBoolean());
        Assert.False(reply.GetProperty("attention").GetProperty("cleared").GetBoolean());
    }

    [Fact]
    public async Task TheCountsAndLabelsOfAPutAwayAsk_AreAnIdleTerminals_WhileWhatActsOnItReadsTheTruth()
    {
        using var rig = new Rig();
        rig.Ask(DateTime.UtcNow);
        var ask = rig.Handler.AttentionOf!(Id)!.Ask!.Value;
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Handler.ProjectTerminalOf(rig.Process).State);
        Assert.Equal("needs-input", rig.Handler.ActivityStateOf(Id));

        await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = ask, window = true });

        var project = rig.Handler.ProjectTerminalOf(rig.Process);
        Assert.Equal(ActivityClassifier.Idle, project.State);
        Assert.Equal(ActivityWhy.Idle, project.Why!.Level);
        Assert.Equal("ready", rig.Handler.ActivityStateOf(Id));
        Assert.Equal("Waiting on you (cleared)", rig.Handler.BacklogWhyOf(Id)!.Headline);
        Assert.Equal("needs-input", rig.Handler.BacklogFactsOf(Id)!.Activity);
    }

    [Fact]
    public async Task AnAgent_MayNotHideAnAsk()
    {
        using var rig = new Rig();
        rig.Ask(T0);
        Assert.Equal("window-only", Reason(await rig.CallAsync(rig.Agent, "process.setAttention", new { processId = Id, ignored = true })));
        Assert.False(rig.Handler.AttentionOf!(Id)!.Ignored);
    }

    [Fact]
    public async Task ARequestThatSaysNothing_OrNamesNoTerminal_IsRefused()
    {
        using var rig = new Rig();
        Assert.Equal("bad-request", Reason(await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, window = true })));
        Assert.Equal("bad-request", Reason(await rig.CallAsync(rig.Window, "process.setAttention", new { processId = Id, clear = 1L, ignored = true, window = true })));
        Assert.Equal("not-found", Reason(await rig.CallAsync(rig.Window, "process.setAttention", new { processId = "gone", ignored = true, window = true })));
    }
}
