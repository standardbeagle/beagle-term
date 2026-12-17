using System.Text.Json;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A machine's polls overlap — the loop, "Retry now", the spawn gate, a handover's explicit poll — and each one's
/// `tman queue` is a picture of the machine when it ran, not when the poll finishes. Three races of that, each
/// forced here by holding one poll inside its tman call (FleetMachinePoller.Run) while another runs or tman changes:
/// a poll that finishes late must not replace a later one's picture; a report printed before a hold was admitted must
/// not end it; and a poll that finds the capability probe running reads its answers, not its defaults.
/// (tests/Statewalk/models/machine-poll-race.kdl models the first two.)
/// </summary>
public sealed class FleetPollRaceTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    /// <summary>An <c>agents</c> queue with <paramref name="admitted"/> admitted bookings carrying the given bthold labels.</summary>
    private static string Report(params string[] admittedLabels) => JsonSerializer.Serialize(new
    {
        schema = 2,
        queues = new object[]
        {
            new
            {
                name = "agents",
                budget = new { cores = 8, memMb = 8192, slots = 4 },
                booked = new { cores = 0, memMb = 0, slots = admittedLabels.Length },
                free = new { cores = 8, memMb = 8192, slots = 4 - admittedLabels.Length },
                admitted = admittedLabels.Select((label, i) => new Dictionary<string, object?>
                {
                    ["id"] = "th-" + i, ["state"] = "admitted", ["hold"] = true, ["slots"] = 1,
                    ["labels"] = new Dictionary<string, string> { ["kind"] = "agent", ["bthold"] = label },
                }).ToArray(),
                waiting = Array.Empty<object>(),
            },
        },
    });

    private const string Help = "usage: tman hold [--json] [--wait] [--running]; tman hold transfer <id> --pid N";

    [Fact]
    public async Task APollThatFinishesLate_DoesNotReplaceALaterPollsPicture()
    {
        var time = new FakeTimeProvider(T0);
        var poller = new FleetMachinePoller(new FakeTransport("box"), TimeSpan.FromSeconds(15), time);
        var first = new TaskCompletionSource();
        var queue = Report();
        var calls = 0;
        poller.Run = async (_, args, _, _) =>
        {
            if (args[0] == "queue")
            {
                var printed = queue;  // what tman prints is the machine as it is now
                if (Interlocked.Increment(ref calls) == 1) await first.Task.WaitAsync(Bound);
                return new TmanResult(0, printed, "", false, false);
            }
            return new TmanResult(0, args[0] == "ls" ? "{\"runs\":[],\"holds\":[]}" : "", "", false, false);
        };

        var slow = poller.PollOnceAsync(CancellationToken.None);       // printed the queue empty, then stalls
        while (Volatile.Read(ref calls) == 0) await Task.Delay(5);
        queue = Report("someone");
        time.Advance(TimeSpan.FromSeconds(1));
        await poller.PollOnceAsync(CancellationToken.None);            // a later poll sees the booking
        Assert.Single(poller.Last.Queue!.Queues[0].Entries);
        first.SetResult();
        await slow.WaitAsync(Bound);
        Assert.Single(poller.Last.Queue!.Queues[0].Entries);
        Assert.Equal(T0 + TimeSpan.FromSeconds(1), poller.Last.PolledAt);
    }

    [Fact]
    public async Task AReportPrintedBeforeAHoldWasAdmitted_DoesNotEndIt_HoweverLateThePollFinishes()
    {
        var time = new FakeTimeProvider(T0);
        var launcher = new FakeLauncher();
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, launcher,
            transportOf: s => new FakeTransport(s.Name), time: time, startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var queue = Report("someone");
        TaskCompletionSource? stallLs = null;
        poller.Run = async (_, args, _, _) =>
        {
            switch (args[0])
            {
                case "queue": return new TmanResult(0, queue, "", false, false);
                case "ls":
                    if (stallLs is { } stall) await stall.Task.WaitAsync(Bound);
                    return new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false);
                default: return new TmanResult(0, Help, "", false, false);
            }
        };
        await poller.PollOnceAsync(CancellationToken.None);
        alloc.Holds.RunTman = (_, _, _, _) => Task.FromResult(new TmanResult(0, "", "", false, false));

        var gate = alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => alloc.Holds.List().FirstOrDefault());
        Assert.True(hold.Detached);

        // A poll prints the queue (the hold not admitted yet: not in it), then spends its time on `tman ls`...
        queue = Report("someone", "another");
        stallLs = new TaskCompletionSource();
        var poll = poller.PollOnceAsync(CancellationToken.None);
        // ...while tman admits the hold, and more than ten seconds pass.
        launcher.Last().Exit.TrySetResult(0);
        Assert.True((await gate.WaitAsync(Bound)).Start);
        time.Advance(TimeSpan.FromSeconds(12));
        stallLs.SetResult();
        await poll.WaitAsync(Bound);

        Assert.Equal("held", hold.State);
        Assert.Contains(alloc.Holds.List(), h => h.Id == hold.Id);
    }

    [Fact]
    public async Task APollThatFindsTheCapabilityProbeRunning_WaitsForItsAnswers()
    {
        var poller = new FleetMachinePoller(new FakeTransport("box"), TimeSpan.FromSeconds(15), new FakeTimeProvider(T0));
        var probing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var helps = 0;
        poller.Run = async (_, args, _, _) =>
        {
            switch (args[0])
            {
                case "queue": return new TmanResult(0, Report(), "", false, false);
                case "ls": return new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false);
                default:
                    if (Interlocked.Increment(ref helps) == 1) { probing.SetResult(); await release.Task.WaitAsync(Bound); }
                    return new TmanResult(0, Help, "", false, false);
            }
        };
        // The adopter's first loop poll is in its probe when the handover's explicit poll runs.
        var first = poller.PollOnceAsync(CancellationToken.None);
        await probing.Task.WaitAsync(Bound);
        var second = poller.PollOnceAsync(CancellationToken.None);
        release.SetResult();
        var answer = await second.WaitAsync(Bound);
        await first.WaitAsync(Bound);
        Assert.True(answer.Caps.HoldWait);
        Assert.True(answer.Caps.HoldTransfer);
    }

    private static async Task<FleetHold> Until(Func<FleetHold?> find)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            if (find() is { } h) return h;
            await Task.Delay(5);
        }
        throw new Xunit.Sdk.XunitException("no hold appeared");
    }
}
