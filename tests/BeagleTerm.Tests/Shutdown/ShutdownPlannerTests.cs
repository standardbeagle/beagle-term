using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Events;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// The daemon's pending-shutdown state machine, driven with a fake host and a fake clock:
/// announce, pending, when-idle, the deadline, cancel, and the one mailbox note per terminal.
/// </summary>
public sealed class ShutdownPlannerTests
{
    private sealed class FakeHost : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<(string Id, string Text)> Mail = [];
        public readonly List<(string Type, object Data)> Emitted = [];
        public readonly List<(string Method, object Payload)> Notified = [];
        public readonly List<string> FinalStops = [];
        public readonly EventBus Bus = new();
        public readonly List<BeagleEvent> Events = [];

        public IReadOnlyList<ShutdownTerminal> Terminals() => Live.ToList();
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) { Mail.Add((processId, text)); return Task.FromResult(true); }
        public void Emit(string type, object data)
        {
            Emitted.Add((type, data));
            if (Bus.Emit(type, EventSubject.None, data) is { } e) Events.Add(e);
        }
        public void NotifyClients(string method, object payload) => Notified.Add((method, payload));
        public Task FinalStopAsync(string reason, CancellationToken ct) { FinalStops.Add(reason); return Task.CompletedTask; }

        public void Set(string id, string state)
        {
            Live.RemoveAll(t => t.ProcessId == id);
            Live.Add(new ShutdownTerminal(id, "%" + id, "term-" + id, state));
        }
    }

    private static ShutdownRequest Req(string action = ShutdownPlanner.ActionStop, int graceSeconds = 30, bool whenIdle = false,
        bool immediately = false) => new(action, "test reason", TimeSpan.FromSeconds(graceSeconds), whenIdle, immediately, null, "window");

    private static (ShutdownPlanner Planner, FakeHost Host, FakeTimeProvider Time) Make()
    {
        var host = new FakeHost();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return (new ShutdownPlanner(host, time, startTimer: false), host, time);
    }

    [Fact]
    public async Task Announce_StartsAPendingPlan_MailsEveryTerminalOnce_AndTellsTheStreamAndTheClients()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        host.Set("b", "idle");

        var r = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));

        Assert.False(r.AlreadyPending);
        Assert.Equal(ShutdownPlanner.StatePending, r.Plan.State);
        Assert.Equal(1, r.Plan.Working);
        Assert.Equal(["a", "b"], host.Mail.Select(m => m.Id).Order());
        Assert.All(host.Mail, m => Assert.Contains("[beagleterm shutdown]", m.Text));
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.PendingEvent);
        Assert.Contains(host.Notified, n => n.Method == ShutdownPlanner.PendingEvent);
        Assert.Empty(host.FinalStops);

        // A second announce joins the plan and tells nobody again.
        var again = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        Assert.True(again.AlreadyPending);
        Assert.Equal(r.Plan.Id, again.Plan.Id);
        Assert.Equal(2, host.Mail.Count);
        Assert.Single(host.Emitted, e => e.Type == ShutdownPlanner.PendingEvent);
    }

    [Fact]
    public async Task ATerminalThatAppearsLater_IsToldOnTheNextTick_Once()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req());
        host.Set("late", "working");

        time.Advance(TimeSpan.FromSeconds(1));
        await planner.TickAsync();
        await planner.TickAsync();

        Assert.Single(host.Mail, m => m.Id == "late");
        Assert.Single(host.Mail, m => m.Id == "a");
    }

    [Fact]
    public async Task AStop_ProceedsAtTheDeadline_AndRunsItsFinalStepAfterTheDeadlineOnly()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 30));

        time.Advance(TimeSpan.FromSeconds(29));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);

        time.Advance(TimeSpan.FromSeconds(2));
        await planner.TickAsync();
        Assert.Equal(["test reason"], host.FinalStops);
        var proceeding = host.Emitted.Single(e => e.Type == ShutdownPlanner.ProceedingEvent);
        Assert.Contains("deadline", System.Text.Json.JsonSerializer.Serialize(proceeding.Data));
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
    }

    [Fact]
    public async Task WhenIdle_ProceedsAsSoonAsNothingIsWorking_AndNeedsInputCountsAsReady()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "idle");
        await planner.AnnounceAsync(Req(whenIdle: true));

        time.Advance(TimeSpan.FromSeconds(5));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);

        host.Set("a", "needs-input");
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task WhenIdle_StillGivesUpAtTheDeadline()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(graceSeconds: 10, whenIdle: true));

        time.Advance(TimeSpan.FromSeconds(11));
        await planner.TickAsync();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task JoiningAPendingPlanWithWhenIdle_SwitchesIt_AndImmediatelyProceedsNow()
    {
        var (planner, host, _) = Make();
        host.Set("a", "working");
        var first = await planner.AnnounceAsync(Req());
        Assert.False(first.Plan.WhenIdle);

        var switched = await planner.AnnounceAsync(Req(whenIdle: true));
        Assert.True(switched.AlreadyPending);
        Assert.True(switched.Plan.WhenIdle);
        Assert.Empty(host.FinalStops);

        var now = await planner.AnnounceAsync(Req(immediately: true));
        Assert.NotNull(now.FinalStop);
        await now.FinalStop!();
        Assert.Single(host.FinalStops);
    }

    [Fact]
    public async Task Cancel_EndsAPendingPlan_AndSaysSoOnTheStream_AndNothingProceedsAfter()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        var r = await planner.AnnounceAsync(Req());

        var wrong = planner.Cancel("sd-other", "window", null);
        Assert.False(wrong.Cancelled);
        Assert.Equal("other-plan", wrong.Why);

        var cancelled = planner.Cancel(r.Plan.Id, "window", "changed my mind");
        Assert.True(cancelled.Cancelled);
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.CancelledEvent);
        Assert.Contains(host.Notified, n => n.Method == ShutdownPlanner.CancelledEvent);
        Assert.Null(planner.Current());

        time.Advance(TimeSpan.FromMinutes(5));
        await planner.TickAsync();
        Assert.Empty(host.FinalStops);
        Assert.False(planner.Cancel(null, "window", null).Cancelled);
    }

    [Fact]
    public async Task AProceedingPlan_CannotBeCancelled_AndExpiresIfNothingEndsIt()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, graceSeconds: 0));

        // A replace is released to the replacer: no final step of the daemon's own.
        Assert.Empty(host.FinalStops);
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Equal("proceeding", planner.Cancel(null, "window", null).Why);

        time.Advance(ShutdownPlanner.ProceedingHold + TimeSpan.FromSeconds(1));
        await planner.TickAsync();
        Assert.Null(planner.Current());
        Assert.Contains(host.Emitted, e => e.Type == ShutdownPlanner.CancelledEvent);
    }

    [Fact]
    public async Task NothingToWarn_ProceedsInsideTheAnnounce()
    {
        var (planner, host, _) = Make();
        var r = await planner.AnnounceAsync(Req());
        Assert.NotNull(r.FinalStop);
        Assert.Equal(ShutdownPlanner.StateProceeding, r.Plan.State);
        Assert.Empty(host.Mail);
    }

    [Fact]
    public async Task EveryEventItEmits_ValidatesAgainstTheSchemaFixture()
    {
        var (planner, host, time) = Make();
        host.Set("a", "working");
        host.Set("b", "needs-input");
        var first = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        planner.Cancel(first.Plan.Id, "window", "no");
        await planner.AnnounceAsync(Req(graceSeconds: 5));
        time.Advance(TimeSpan.FromSeconds(6));
        await planner.TickAsync();

        var types = host.Events.Select(e => e.Type).ToHashSet();
        Assert.Contains(ShutdownPlanner.PendingEvent, types);
        Assert.Contains(ShutdownPlanner.CancelledEvent, types);
        Assert.Contains(ShutdownPlanner.ProceedingEvent, types);
        foreach (var e in host.Events)
            Assert.Empty(EventSchemaTests.ErrorsOf(EventSchemaTests.OnTheWire(e)));
    }

    [Fact]
    public void TheReasonIsOneBoundedLine()
    {
        Assert.Equal("a b", ShutdownPlanner.Clean("a\nb"));
        Assert.Equal(ShutdownPlanner.MaxReasonChars, ShutdownPlanner.Clean(new string('x', 5000)).Length);
        Assert.Equal("shutdown requested", ShutdownPlanner.Clean("  "));
    }
}
