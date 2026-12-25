using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StatusItems;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.StatusItems;

/// <summary>
/// <c>status.*</c> over the wire: a terminal's own items (proven by its token), the window's subscription, and the
/// commands a window configures, run by the daemon.
/// </summary>
public class StatusRpcTests
{
    private sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public string Text => Encoding.UTF8.GetString(Sink.ToArray());
    }

    private static Peer NewPeer()
    {
        var sink = new MemoryStream();
        return new Peer(new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static async Task Call(StatusRpcHandler h, Peer p, string method, string json)
    {
        using var doc = JsonDocument.Parse(json);
        await h.HandleAsync(method, p.Client, new JsonRpcRequest(1, method, doc.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>A terminal of this daemon: its id and the token it proves itself with.</summary>
    private sealed class Terminal : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Token { get; }
        public Terminal() => Token = ProcessTokens.Issue(Id);
        public void Dispose() => ProcessTokens.Revoke(Id);
    }

    private static string Set(Terminal t, string key, string text, string extra = "") =>
        $$"""{"callerToken":"{{t.Token}}","key":"{{key}}","text":{{JsonSerializer.Serialize(text)}}{{extra}}}""";

    private static int Count(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        using var cts = TestTimeouts.HangToken();
        while (!condition())
        {
            if (cts.IsCancellationRequested) Assert.Fail($"never: {what}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ATerminal_SetsItsItem_AndASetOfTheSameKeyReplacesItInPlace()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var window = NewPeer();
        await Call(h, window, "status.list", """{"subscribe":true,"window":true}""");
        Assert.Contains("\"items\":[]", window.Text);

        var cli = NewPeer();
        await Call(h, cli, "status.set", Set(t, "usage", "$1.00", ""","tone":"ok","title":"spend today\nby model" """));
        await Call(h, cli, "status.set", Set(t, "usage", "$1.20"));
        var item = Assert.Single(h.Store.List());
        Assert.Equal(("usage", "$1.20", t.Id), (item.Key, item.Text, item.OwnerProcessId));
        Assert.Equal(StatusClickActions.Focus, item.ClickAction);
        Assert.Contains("status.changed", window.Text);
        Assert.Contains(BeagleTerm.SessionServer.SessionServer.InstanceId, window.Text);

        // A watch loop setting the same text again changes nothing a window sees: no broadcast.
        var before = Count(window.Text, "status.changed");
        await Call(h, cli, "status.set", Set(t, "usage", "$1.20"));
        Assert.Equal(before, Count(window.Text, "status.changed"));

        h.CleanupClient(window.Client.Id);
        Assert.Equal(0, h.SubscriberCountForTest);
    }

    [Fact]
    public async Task AnItem_GoesWithItsTerminal_OrWhenItClearsIt_AndOnlyItsOwnerCanClear()
    {
        using var h = new StatusRpcHandler();
        using var a = new Terminal();
        using var b = new Terminal();
        var cli = NewPeer();
        await Call(h, cli, "status.set", Set(a, "one", "1"));
        await Call(h, cli, "status.set", Set(a, "two", "2", ""","click":"htop" """));
        await Call(h, NewPeer(), "status.set", Set(b, "one", "b's"));
        Assert.Equal(3, h.Store.List().Count);
        Assert.Equal(StatusClickActions.Run, h.Store.Get(StatusItemStore.PushedId(a.Id, "two"))!.ClickAction);

        // b clearing "one" clears b's own; a's stays.
        var other = NewPeer();
        await Call(h, other, "status.clear", $$"""{"callerToken":"{{b.Token}}","key":"one"}""");
        Assert.Contains("\"cleared\":true", other.Text);
        Assert.NotNull(h.Store.Get(StatusItemStore.PushedId(a.Id, "one")));
        Assert.Null(h.Store.Get(StatusItemStore.PushedId(b.Id, "one")));

        h.OnProcessGone(a.Id);
        Assert.Empty(h.Store.List());
    }

    [Fact]
    public async Task ARequestWithoutATerminalsToken_ActsAsNobody()
    {
        using var h = new StatusRpcHandler();
        var p = NewPeer();
        await Call(h, p, "status.set", """{"key":"k","text":"t"}""");
        Assert.Contains(CallerIdentity.NoIdentity.Reason, p.Text);
        await Call(h, p, "status.set", """{"callerToken":"not-a-token","key":"k","text":"t"}""");
        await Call(h, p, "status.clear", """{"key":"k"}""");
        Assert.Equal(3, Count(p.Text, CallerIdentity.NoIdentity.Reason));
        Assert.Empty(h.Store.List());
    }

    [Theory]
    [InlineData("bad key", "t", "", "bad-key")]
    [InlineData("k", "  \n ", "", "bad-text")]
    [InlineData("k", "t", ""","tone":"red" """, "bad-tone")]
    [InlineData("k", "t", ""","click":"a\nb" """, "bad-click")]
    public async Task AnItem_ThatIsWrongInItself_IsRefusedNamingWhy(string key, string text, string extra, string reason)
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var p = NewPeer();
        await Call(h, p, "status.set", $$"""{"callerToken":"{{t.Token}}","key":{{JsonSerializer.Serialize(key)}},"text":{{JsonSerializer.Serialize(text)}}{{extra}}}""");
        Assert.Contains($"\"reason\":\"{reason}\"", p.Text);
        Assert.Empty(h.Store.List());
    }

    [Fact]
    public async Task ALongText_IsCut_AndTheReplySaysSo_AndATerminalHoldsABoundedNumber()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var p = NewPeer();
        await Call(h, p, "status.set", Set(t, "long", new string('x', 500)));
        Assert.Contains("\"truncated\":true", p.Text);
        Assert.Equal(StatusItemText.MaxTextChars, Assert.Single(h.Store.List()).Text.Length);

        for (var i = 1; i < StatusItemStore.MaxPerProcess; i++) await Call(h, p, "status.set", Set(t, $"k{i}", "v"));
        await Call(h, p, "status.set", Set(t, "one-too-many", "v"));
        Assert.Contains("too-many", p.Text);
        Assert.Equal(StatusItemStore.MaxPerProcess, h.Store.List().Count);
        // Replacing one it holds is not a new one.
        await Call(h, p, "status.set", Set(t, "k1", "w"));
        Assert.Equal("w", h.Store.Get(StatusItemStore.PushedId(t.Id, "k1"))!.Text);
    }

    // ---- configured commands ------------------------------------------------------------------------

    private sealed class FakeRuns
    {
        public int Calls;
        public Func<StatusCommandSpec, CancellationToken, Task<StatusCommandResult>> Next =
            (_, _) => Task.FromResult(new StatusCommandResult("first\nsecond\n", "", 0, false, false, false));

        public Task<StatusCommandResult> Run(StatusCommandSpec spec, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Next(spec, ct);
        }
    }

    private static (StatusRpcHandler Handler, FakeRuns Runs, FakeTimeProvider Time) Rig()
    {
        var time = new FakeTimeProvider();
        var store = new StatusItemStore(time);
        var runs = new FakeRuns();
        return (new StatusRpcHandler(store, new StatusCommandRunner(store, time, runs.Run)), runs, time);
    }

    private const string OneCommand = """{"window":true,"items":[{"id":"ai","label":"AI","command":"ai-usage","intervalSeconds":30}]}""";

    [Fact]
    public async Task OnlyTheDesktopWindow_ConfiguresCommands()
    {
        var (h, runs, _) = Rig();
        using var _h = h;
        var cli = NewPeer();
        await Call(h, cli, "status.configure", """{"items":[{"id":"ai","command":"ai-usage","intervalSeconds":30}]}""");
        Assert.Contains("not-window", cli.Text);

        var remote = NewPeer();
        await Call(h, remote, "status.configure", """{"window":true,"remote":true,"items":[{"id":"ai","command":"x","intervalSeconds":30}]}""");
        Assert.Contains("not-window", remote.Text);

        // A terminal that claims to be a window after showing its token is still a terminal.
        using var t = new Terminal();
        var sly = NewPeer();
        await Call(h, sly, "status.set", Set(t, "k", "v"));
        await Call(h, sly, "status.configure", $$"""{"window":true,"callerToken":"{{t.Token}}","items":[{"id":"ai","command":"x","intervalSeconds":30}]}""");
        Assert.Contains("not-window", sly.Text);

        Assert.Equal(0, runs.Calls);
        Assert.Empty(h.Runner.ConfiguredIds);
    }

    [Theory]
    [InlineData("""[{"id":"a","command":""}]""", "items[0].command")]
    [InlineData("""[{"id":"a","command":"x","intervalSeconds":1}]""", "items[0].intervalSeconds")]
    [InlineData("""[{"id":"a","command":"x","timeoutSeconds":999}]""", "items[0].timeoutSeconds")]
    [InlineData("""[{"id":"a","command":"x"},{"id":"a","command":"y"}]""", "items[1].id")]
    [InlineData("""{"id":"a"}""", "items")]
    public async Task AConfiguredCommand_ThatIsWrong_IsRefusedNamingTheField(string items, string field)
    {
        var (h, _, _) = Rig();
        using var _h = h;
        var w = NewPeer();
        await Call(h, w, "status.configure", $$"""{"window":true,"items":{{items}}}""");
        Assert.Contains($"\"field\":{JsonSerializer.Serialize(field)}", w.Text);
        Assert.Empty(h.Runner.ConfiguredIds);
    }

    [Fact]
    public async Task AConfiguredCommand_ShowsItsLastLine_AndRunsAgainOnItsInterval()
    {
        var (h, runs, time) = Rig();
        using var _h = h;
        var w = NewPeer();
        await Call(h, w, "status.configure", OneCommand);
        Assert.Contains("\"configured\":1", w.Text);
        await Until(() => h.Store.Get("c:ai")?.Text == "second", "the first run's last line");
        var item = h.Store.Get("c:ai")!;
        Assert.Equal(("AI", StatusClickActions.Rerun, (string?)null, false), (item.Label, item.ClickAction, item.Tone, item.Running));

        runs.Next = (_, _) => Task.FromResult(new StatusCommandResult("third\n", "", 0, false, false, false));
        // The loop may not be waiting yet when the first result shows: the clock moves until the next run lands.
        await Until(() => { time.Advance(TimeSpan.FromSeconds(30)); return h.Store.Get("c:ai")?.Text == "third"; }, "the next tick");
        Assert.True(runs.Calls >= 2);
    }

    /// <summary>A command taken out by one window and configured by another at the same moment is on the bar: it is configured.</summary>
    [Fact]
    public void ACommandConfiguredAgainWhileItIsTakenOut_KeepsItsItem()
    {
        var store = new StatusItemStore();
        var spec = new StatusCommandSpec("ai", "AI", "ai-usage", 30, 10);
        var again = false;
        StatusCommandRunner runner = null!;
        using var _runner = runner = new StatusCommandRunner(store, new FakeTimeProvider(), (_, ct) =>
        {
            // The stopped run is told of its end while the first window's change is still being made.
            if (!again) ct.Register(() => { again = true; runner.Configure("w2", [spec]); });
            return new TaskCompletionSource<StatusCommandResult>().Task;
        });
        runner.Configure("w1", [spec]);
        runner.Configure("w1", []);

        Assert.True(again);
        Assert.Equal(["ai"], runner.ConfiguredIds);
        Assert.NotNull(store.Get("c:ai"));
    }

    [Fact]
    public void ACommandTakenOutWhileItsResultIsPut_LeavesNoItem()
    {
        var clock = new AskedClock();
        var store = new StatusItemStore();
        using var runner = new StatusCommandRunner(store, clock, (_, _) => Task.FromResult(new StatusCommandResult("text", "", 0, false, false, false)));
        runner.Configure("w1", [new StatusCommandSpec("ai", "AI", "ai-usage", IntervalSeconds: null, 10)]);
        // The time is read once a result is there: the window leaves at that moment.
        clock.Asked = () => { clock.Asked = null; runner.Release("w1"); };
        Assert.Equal("started", runner.RunNow("ai"));

        Assert.Null(clock.Asked);
        Assert.Empty(runner.ConfiguredIds);
        Assert.Null(store.Get("c:ai"));
    }

    private sealed class AskedClock : TimeProvider
    {
        public Action? Asked;
        public override DateTimeOffset GetUtcNow()
        {
            Asked?.Invoke();
            return DateTimeOffset.UnixEpoch;
        }
    }

    [Fact]
    public async Task AFailedRun_IsAWarning_WithTheErrorOutputInItsTooltip()
    {
        var (h, runs, _) = Rig();
        using var _h = h;
        runs.Next = (_, _) => Task.FromResult(new StatusCommandResult("partial\n", "boom: no token\n", 2, false, false, false));
        await Call(h, NewPeer(), "status.configure", OneCommand);
        await Until(() => h.Store.Get("c:ai")?.Tone == "warn", "the warning");
        var item = h.Store.Get("c:ai")!;
        Assert.Equal("partial", item.Text);
        Assert.Contains("Exited with 2", item.Title);
        Assert.Contains("boom: no token", item.Title);

        Assert.Equal(("timed out", "warn"), (StatusCommandRunner.Describe(new("x", "", "slow", 30, 3), new("", "", -1, true, false, false)).Text,
            StatusCommandRunner.Describe(new("x", "", "slow", 30, 3), new("", "", -1, true, false, false)).Tone));
        Assert.Equal("no output", StatusCommandRunner.Describe(new("x", "", "quiet", 30, 3), new("\n", "", 0, false, false, false)).Text);
        Assert.Equal("failed to start", StatusCommandRunner.Describe(new("x", "", "nope", 30, 3), new("", "", -1, false, false, true)).Text);
    }

    [Fact]
    public async Task RunsNeverStack_ATickOrAClickOnARunningCommandIsSkipped()
    {
        var (h, runs, time) = Rig();
        using var _h = h;
        var gate = new TaskCompletionSource<StatusCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        runs.Next = (_, _) => gate.Task;
        var w = NewPeer();
        await Call(h, w, "status.configure", OneCommand);
        await Until(() => runs.Calls == 1, "the first run");

        // The interval passes while it is still running: the loop waits for it rather than starting another.
        time.Advance(TimeSpan.FromSeconds(90));
        await Call(h, w, "status.run", """{"window":true,"id":"c:ai"}""");
        Assert.Contains("\"state\":\"running\"", w.Text);
        Assert.Equal(1, runs.Calls);

        runs.Next = (_, _) => Task.FromResult(new StatusCommandResult("done\n", "", 0, false, false, false));
        gate.SetResult(new StatusCommandResult("slow\n", "", 0, false, false, false));
        await Until(() => h.Store.Get("c:ai")?.Text == "slow", "the slow run's result");

        await Call(h, w, "status.run", """{"window":true,"id":"ai"}""");
        await Until(() => h.Store.Get("c:ai")?.Text == "done", "the clicked run");
        Assert.Equal(2, runs.Calls);

        await Call(h, w, "status.run", """{"window":true,"id":"c:nope"}""");
        Assert.Contains("not-found", w.Text);
        var cli = NewPeer();
        await Call(h, cli, "status.run", """{"id":"c:ai"}""");
        Assert.Contains("not-window", cli.Text);
    }

    [Fact]
    public async Task ACommand_RunsWhileAWindowThatConfiguredItIsConnected_AndStopsWithTheLast()
    {
        var (h, _, _) = Rig();
        using var _h = h;
        var one = NewPeer();
        var two = NewPeer();
        await Call(h, one, "status.configure", OneCommand);
        await Call(h, two, "status.configure", OneCommand);
        await Until(() => h.Store.Get("c:ai") is not null, "the item");

        h.CleanupClient(one.Client.Id);
        Assert.Equal(["ai"], h.Runner.ConfiguredIds);
        Assert.NotNull(h.Store.Get("c:ai"));

        // The second window's settings no longer list it: it stops, and its item goes.
        await Call(h, two, "status.configure", """{"window":true,"items":[]}""");
        Assert.Empty(h.Runner.ConfiguredIds);
        Assert.Null(h.Store.Get("c:ai"));
    }

    [Fact]
    public async Task AnEditedCommand_ReplacesItsItemInPlace()
    {
        var (h, runs, _) = Rig();
        using var _h = h;
        var w = NewPeer();
        await Call(h, w, "status.configure", OneCommand);
        await Until(() => h.Store.Get("c:ai")?.Text == "second", "the first run");
        runs.Next = (spec, _) => Task.FromResult(new StatusCommandResult($"ran {spec.Command}\n", "", 0, false, false, false));
        await Call(h, w, "status.configure", """{"window":true,"items":[{"id":"ai","label":"AI","command":"ai-usage --short","intervalSeconds":30}]}""");
        await Until(() => h.Store.Get("c:ai")?.Text == "ran ai-usage --short", "the edited command's run");
        Assert.Single(h.Store.List());
    }

    [Fact]
    public async Task ReorderedCommands_ReorderTheBar_WithoutRunningAnythingAgain()
    {
        var (h, runs, _) = Rig();
        using var _h = h;
        var w = NewPeer();
        const string ab = """{"window":true,"items":[{"id":"a","label":"A","command":"a","intervalSeconds":null},{"id":"b","label":"B","command":"b","intervalSeconds":null}]}""";
        const string ba = """{"window":true,"items":[{"id":"b","label":"B","command":"b","intervalSeconds":null},{"id":"a","label":"A","command":"a","intervalSeconds":null}]}""";
        await Call(h, w, "status.configure", ab);
        Assert.Equal(["c:a", "c:b"], h.Store.List().Select(i => i.Id));
        var changes = 0;
        h.Store.Changed += () => Interlocked.Increment(ref changes);

        await Call(h, w, "status.configure", ba);
        Assert.Equal(["c:b", "c:a"], h.Store.List().Select(i => i.Id));
        Assert.True(changes > 0, "a reorder is announced to the windows");
        Assert.Equal(0, runs.Calls);
        Assert.Equal(["a", "b"], h.Runner.ConfiguredIds.Order());

        // The same order again announces nothing.
        changes = 0;
        await Call(h, w, "status.configure", ba);
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task AClickOnlyCommand_WaitsForTheClick()
    {
        var (h, runs, _) = Rig();
        using var _h = h;
        var w = NewPeer();
        await Call(h, w, "status.configure", """{"window":true,"items":[{"id":"deploy","label":"Deploy","command":"deploy-status","intervalSeconds":null}]}""");
        var idle = h.Store.Get("c:deploy")!;
        Assert.Equal(("", false), (idle.Text, idle.Running));
        Assert.Contains("Click to run", idle.Title);
        Assert.Equal(0, runs.Calls);

        await Call(h, w, "status.run", """{"window":true,"id":"c:deploy"}""");
        await Until(() => h.Store.Get("c:deploy")?.Text == "second", "the clicked run");
    }

    [Fact]
    public async Task TheRealRunner_RunsWithoutAProfile_AndTakesTheLastLine_AndStopsARunPastItsTimeout()
    {
        var store = new StatusItemStore();
        using var runner = new StatusCommandRunner(store);
        runner.Configure("window", [
            new StatusCommandSpec("echo", "", "echo first && echo second", 3600, 30),
            new StatusCommandSpec("slow", "", OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30", 3600, 1),
        ]);
        await Until(() => store.Get("c:echo")?.Text == "second", "the real command's last line");
        Assert.Null(store.Get("c:echo")!.Tone);
        await Until(() => store.Get("c:slow")?.Tone == "warn", "the timed-out run");
        Assert.Contains("Timed out after 1s", store.Get("c:slow")!.Title);
    }
}
