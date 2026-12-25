using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What the daemon's activity tick keeps about a terminal's turns, across a live upgrade (docs/design/live-upgrade.md §4):
/// no output says it again, and the daemon that took the terminal over used to make it up when it started.
/// tests/Statewalk/models/handover-turn-times.kdl walks the same through every order of a turn and two upgrades.
/// </summary>
public class HandoverTurnTests
{
    private static readonly DateTime T0 = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    internal sealed class SilentPty : IPtyConnection
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SilentPty() => ReaderStream = new Silent(_never.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() => _never.TrySetResult();

        private sealed class Silent(Task never) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) { await never.WaitAsync(ct); return 0; }
            public override int Read(byte[] b, int o, int c) { never.GetAwaiter().GetResult(); return 0; }
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    /// <summary>One daemon's half of a terminal: its handler, its tick and its events.</summary>
    private sealed class Holder : IDisposable
    {
        public const string Id = "turns-p1";
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly ProcessRpcHandler Handler;
        public readonly ActivityPublisher Publisher;
        public readonly ActivityLedger Ledger = new();
        public readonly ManagedProcess Process;

        public Holder(TimeProvider clock)
        {
            Handler = new ProcessRpcHandler(new(), Clients) { ActivityClock = clock };
            Publisher = new ActivityPublisher(Handler) { Ledger = Ledger };
            Handler.TurnStartedAt = Publisher.TurnStartedAt;
            Handler.StateSince = Publisher.StateSince;
            Process = new ManagedProcess(new ProcessModel
            {
                Id = Id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
                StartedAt = T0, Cols = 100, Rows = 30,
            }, new SilentPty(), onExited: null) { ProcessTable = () => [], StatusClock = clock };
        }

        public void Dispose()
        {
            Publisher.Dispose();
            Process.Dispose();
        }
    }

    private static HandedProcess OverTheWire(HandedProcess p) =>
        JsonSerializer.Deserialize<HandedProcess>(JsonSerializer.Serialize(p, HandoverManifest.Json), HandoverManifest.Json)!;

    private static Holder Adopt(HandedProcess handed, FakeTimeProvider clock)
    {
        var next = new Holder(clock);
        next.Process.RestoreActivity(handed.Activity, clock.GetUtcNow().UtcDateTime);
        using (next.Publisher.HoldTicks()) next.Handler.AdoptHandedOver(next.Process, handed);
        return next;
    }

    private static Holder Start(FakeTimeProvider clock)
    {
        var first = new Holder(clock);
        first.Handler.SeedProcessForTest(first.Process);
        return first;
    }

    private static void Report(Holder h, string state, string hook, string? said, DateTime at)
    {
        h.Process.ReportLifecycle(state, hook, said, at);
        h.Publisher.Poll(at);
    }

    /// <summary>What a client is told of the terminal: its last push and its listing row.</summary>
    private static async Task<(JsonElement Push, JsonElement Row)> ToldAsync(Holder h, DateTime tick)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(client.TryDeclareWindow());
        h.Clients[client.Id] = client;
        List<JsonElement> Lines() => [.. Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())];
        h.Publisher.Poll(tick);
        await EventWaiters.WaitForConditionAsync(() => Lines().Any(l => l.TryGetProperty("method", out var m) && m.GetString() == "process.activity"),
            TestTimeouts.Hang, "the push of the terminal's state", TimeSpan.FromMilliseconds(10));
        await h.Handler.HandleAsync("process.listActivity", client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "process.listActivity", new { }))!, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var lines = Lines();
        return (lines.Last(l => l.TryGetProperty("method", out var m) && m.GetString() == "process.activity").GetProperty("params"),
            lines.Single(l => l.TryGetProperty("result", out _)).GetProperty("result").GetProperty("processes")[0]);
    }

    [Fact]
    public async Task ClientsAreToldSinceWhenItStandsAsItDoes_AlsoByTheDaemonThatTookItOver()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.NeedsInput, "hook:Notification", "Allow?", T0);
        Report(donor, ActivityClassifier.NeedsInput, "hook:Notification", "Allow it now?", T0.AddMinutes(5));
        clock.SetUtcNow(T0.AddHours(3));
        var since = ActivityPublisher.WireMs(T0);

        using var adopter = Adopt(OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)), clock);
        var (push, row) = await ToldAsync(adopter, T0.AddHours(3));
        foreach (var told in new[] { push, row })
        {
            Assert.Equal(ActivityClassifier.NeedsInput, told.GetProperty("state").GetString());
            Assert.Equal(since, told.GetProperty("stateSince").GetInt64());
        }
    }

    [Fact]
    public void AStateTheTickHasNotSeen_HasNoTimeYet()
    {
        var clock = new FakeTimeProvider(T0);
        using var h = Start(clock);
        Report(h, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0);
        Assert.Equal(ActivityPublisher.WireMs(T0), h.Publisher.StateSince(Holder.Id, ActivityClassifier.Working));
        Assert.Null(h.Publisher.StateSince(Holder.Id, ActivityClassifier.NeedsInput));
        Assert.Null(h.Publisher.StateSince("no-such", ActivityClassifier.Working));
    }

    [Fact]
    public void ARunningTurn_KeepsItsStart_AndSinceWhenItWorks()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.NeedsInput, "hook:Notification", "Allow?", T0);
        Report(donor, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0.AddMinutes(1));
        donor.Publisher.Poll(T0.AddMinutes(20));
        clock.SetUtcNow(T0.AddMinutes(21));

        using var adopter = Adopt(OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)), clock);

        // Before its first tick and after it: a window that lists it at once is told the same.
        Assert.Equal(T0.AddMinutes(1), adopter.Publisher.TurnStartedAt(Holder.Id));
        adopter.Publisher.Poll(T0.AddMinutes(22));
        Assert.Equal(T0.AddMinutes(1), adopter.Publisher.TurnStartedAt(Holder.Id));
        var time = adopter.Ledger.Get(Holder.Id)!;
        Assert.Equal(ActivityClassifier.Working, time.State);
        Assert.Equal(T0.AddMinutes(1), time.StateSince);
        Assert.Equal(T0, time.LastNeedsInputAt);
    }

    [Fact]
    public void AnUnreadEndedTurn_StaysInTheInbox_AndIsReadByItsOwnTime()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0);
        Report(donor, ActivityClassifier.Idle, "hook:Stop", "Want me to commit it?", T0.AddMinutes(3));
        var outcome = donor.Publisher.OutcomeOf(Holder.Id)!;
        clock.SetUtcNow(T0.AddMinutes(5));

        using var adopter = Adopt(OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)), clock);
        var askedAbout = 0;
        adopter.Publisher.ReadOnArrival = (_, _) => { askedAbout++; return true; };
        adopter.Publisher.Poll(T0.AddMinutes(6));

        Assert.Equal(outcome, adopter.Publisher.OutcomeOf(Holder.Id));
        // It appeared on the donor: a window that looks at the terminal now did not see it end.
        Assert.Equal(0, askedAbout);
        Assert.Null(adopter.Publisher.TurnStartedAt(Holder.Id));
        Assert.True(adopter.Publisher.Settle(Holder.Id, ActivityPublisher.WireMs(outcome.At)));
    }

    [Fact]
    public void ATurnThatEndsDuringTheUpgrade_IsNews()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0);
        clock.SetUtcNow(T0.AddMinutes(5));
        using var adopter = Adopt(OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)), clock);

        Report(adopter, ActivityClassifier.Idle, "hook:Stop", "done", T0.AddMinutes(5));

        Assert.Equal("done", adopter.Publisher.OutcomeOf(Holder.Id)?.Said);
    }

    [Fact]
    public void AnOlderDonorThatSaysNothing_IsUnknownSince_NeverTheUpgradesTime()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0);
        clock.SetUtcNow(T0.AddMinutes(5));
        var older = donor.Handler.DescribeForHandover(donor.Process, 0, -1, null) with { Turn = null, Attention = null };

        using var adopter = Adopt(OverTheWire(older), clock);
        adopter.Publisher.Poll(T0.AddMinutes(6));
        Assert.Equal(ActivityClassifier.Working, adopter.Ledger.Get(Holder.Id)!.State);
        Assert.Null(adopter.Publisher.TurnStartedAt(Holder.Id));
        Assert.Null(adopter.Ledger.Get(Holder.Id)!.StateSince);

        // The daemon after that one knows no more, and says so.
        using var third = Adopt(OverTheWire(adopter.Handler.DescribeForHandover(adopter.Process, 0, -1, null)), clock);
        third.Publisher.Poll(T0.AddMinutes(7));
        Assert.Null(third.Publisher.TurnStartedAt(Holder.Id));
        Assert.Null(third.Ledger.Get(Holder.Id)!.StateSince);

        // What begins here is known here.
        Report(third, ActivityClassifier.Idle, "hook:Stop", "done", T0.AddMinutes(8));
        Assert.Equal(T0.AddMinutes(8), third.Ledger.Get(Holder.Id)!.StateSince);
        Report(third, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0.AddMinutes(9));
        Assert.Equal(T0.AddMinutes(9), third.Publisher.TurnStartedAt(Holder.Id));
    }

    [Fact]
    public void AfterAnOlderDonor_ATurnTheAgentSaysBeganHere_IsKnownAtOnce()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        clock.SetUtcNow(T0.AddMinutes(5));
        var older = donor.Handler.DescribeForHandover(donor.Process, 0, -1, null) with { Turn = null, Attention = null };

        using var adopter = Adopt(OverTheWire(older), clock);
        adopter.Publisher.Poll(T0.AddMinutes(6));
        // No Stop seen first: the prompt itself says the turn begins now.
        Report(adopter, ActivityClassifier.Working, ActivityPublisher.TurnBeginsSource, null, T0.AddMinutes(7));
        Assert.Equal(T0.AddMinutes(7), adopter.Publisher.TurnStartedAt(Holder.Id));
    }

    [Fact]
    public async Task ATickThatListedTheTerminalsBeforeAnAdoption_DoesNotForgetWhatItWasHanded()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        Report(donor, ActivityClassifier.Working, "hook:UserPromptSubmit", null, T0);
        var handed = OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null));

        using var adopter = new Holder(clock);
        using var other = new Holder(clock);
        // A tick of the adopter that is in the middle of another terminal.
        using var inTick = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        adopter.Handler.SeedProcessForTest(other.Process);
        adopter.Handler.MailboxActivity = (_, _) => { inTick.Set(); goOn.Wait(Helpers.TestTimeouts.Hang); };
        var tick = Task.Run(() => adopter.Publisher.Poll(T0));
        Assert.True(inTick.Wait(Helpers.TestTimeouts.Hang));
        var held = Task.Run(() => adopter.Publisher.HoldTicks(Helpers.TestTimeouts.Hang));
        Assert.False(held.IsCompleted);
        goOn.Set();
        using (await held.WaitAsync(Helpers.TestTimeouts.Hang))
        {
            Assert.True(tick.IsCompleted || await Task.WhenAny(tick, Task.Delay(Helpers.TestTimeouts.Hang)) == tick);
            adopter.Publisher.Restore("another", handed.Turn, T0, 0);
        }
        Assert.Equal(T0, adopter.Publisher.TurnStartedAt("another"));
    }

    [Fact]
    public void WhatElseNoOutputSaysAgain_IsHandedOver()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        donor.Process.ReportSteps(3, 7);
        donor.Process.Draft.ObserveUser("git pu"u8);

        using var adopter = Adopt(OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)), clock);

        Assert.Equal((3, 7), adopter.Process.Steps);
        // The user's unsent line still holds a typed message back, for the rest of its window and no longer.
        Assert.Equal(6, adopter.Process.Draft.Length);
        Assert.True(adopter.Process.Draft.IsOpen(TimeSpan.FromMinutes(1)));
        adopter.Process.Draft.ObserveUser("\r"u8);
        Assert.False(adopter.Process.Draft.IsOpen(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void AParentToldThatItsChildWaits_IsNotToldAgain()
    {
        var clock = new FakeTimeProvider(T0);
        using var donor = Start(clock);
        donor.Process.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:Notification", "Allow?", T0);
        var handed = OverTheWire(donor.Handler.DescribeForHandover(donor.Process, 0, -1, null)) with
        {
            ProvenParent = "parent", Attention = new HandedAttention(Waiting: true, Noted: true, T0),
        };
        using var adopter = Adopt(OverTheWire(handed), clock);
        var notes = new List<ProcessRpcHandler.AttentionNote>();
        adopter.Handler.AttentionNoted = notes.Add;

        adopter.Publisher.Poll(T0.AddMinutes(1));
        Assert.Empty(notes);
        Assert.Equal(handed.Attention, adopter.Handler.DescribeForHandover(adopter.Process, 0, -1, null).Attention);

        // The next wait is news.
        Report(adopter, ActivityClassifier.Working, "hook:PreToolUse", null, T0.AddMinutes(2));
        Report(adopter, ActivityClassifier.NeedsInput, "hook:Notification", "Allow?", T0.AddMinutes(3));
        Assert.Single(notes);
    }

    /// <summary>The holders above wire the two times themselves; a daemon that did not would list every terminal without.</summary>
    [Fact]
    public async Task The_daemon_lists_terminals_with_the_times_its_tick_keeps()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        daemon.StartActivityPublisher();
        Assert.NotNull(daemon.ProcessHandlerForTests.StateSince);
        Assert.NotNull(daemon.ProcessHandlerForTests.TurnStartedAt);
    }
}
