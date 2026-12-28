using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Events;

/// <summary>
/// The event log is incidental data: one file per UTC day, whole days past retention removed, the
/// oldest days removed when the total is over the bound, and an append that still cannot fit dropped
/// and counted rather than written past the bound. A query reads back only the days it covers.
/// </summary>
public sealed class EventLogTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("eventlog");
    private string _dir => _dirTemp.Path;

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    private static BeagleEvent Event(long seq, DateTimeOffset at, string type = EventTypes.Custom, string? pid = null) =>
        new("e-test-" + seq, seq, at.ToUnixTimeMilliseconds(), type, new EventSubject(pid), new { seq }, null);

    [Fact]
    public async Task Events_GoToTheFileOfTheirUtcDay_AndQueryReadsThemBack()
    {
        var day1 = new DateTimeOffset(2026, 11, 27, 23, 59, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(day1.AddDays(1));
        await using var log = new EventLog(_dir, time: time);
        log.Append(Event(1, day1, pid: "p1"));
        log.Append(Event(2, day1.AddMinutes(2), pid: "p1"));     // the next UTC day
        log.Append(Event(3, day1.AddMinutes(3), pid: "p2"));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        Assert.True(File.Exists(Path.Combine(_dir, "2026-11-27.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "2026-11-28.jsonl")));

        var (filter, _) = EventFilter.Parse(["process:p1"], []);
        var got = await log.QueryAsync(filter!, day1.AddHours(-1).ToUnixTimeMilliseconds(), long.MaxValue, 10, CancellationToken.None);
        Assert.Equal(["e-test-1", "e-test-2"], got.Select(e => e.GetProperty("id").GetString()));
    }

    /// <summary>What ended by itself is known by its id for as long as the log has it; what was killed or lost is not said to have ended.</summary>
    [Fact]
    public async Task HowProcessesEnded_IsReadBackById_AndOnlyTheirOwnEnds()
    {
        var at = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await using var log = new EventLog(_dir, time: new FakeTimeProvider(at));
        void Exited(string id, int daysAgo, int? exitCode, string? cause) => log.Append(new("e-" + id, 1, at.AddDays(-daysAgo).ToUnixTimeMilliseconds(),
            EventTypes.ProcessExited, new EventSubject(id), new { exitCode, outcome = new { outcome = "x", cause } }, null));
        Exited("done", 2, 0, null);
        Exited("failed", 0, 3, "exit-3");
        Exited("unknown", 0, null, "exit-unknown");
        Exited("killed", 0, 137, "killed-sigkill");
        Exited("hung-up", 0, 129, "signal-1");
        Exited("stopped", 0, 143, "interrupted");
        Exited("lost", 0, null, "lost");
        Exited("closed-by-user", 0, 143, "cancelled");
        log.Append(new("e-taken-down", 1, at.ToUnixTimeMilliseconds(), EventTypes.ProcessExited, new EventSubject("taken-down"),
            new { exitCode = 0, serverStopping = true, outcome = new { outcome = "x" } }, null));
        Exited("not-asked", 0, 0, null);
        log.Append(Event(9, at, pid: "runs"));

        // This server's own ends, and the next server's reading of the files.
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);
        await using var next = new EventLog(_dir, time: new FakeTimeProvider(at));
        foreach (var asked in new[] { log, next })
        {
            var ends = await asked.EndsOfAsync(new HashSet<string> { "done", "failed", "unknown", "killed", "hung-up", "stopped", "lost", "closed-by-user", "taken-down", "runs", "never" }, CancellationToken.None);
            Assert.Equal(new Dictionary<string, int?> { ["closed-by-user"] = null, ["done"] = 0, ["failed"] = 3, ["unknown"] = null }, ends.OrderBy(e => e.Key).ToDictionary());
        }
    }

    /// <summary>The log is kept for days: what a program or an agent said is in it as a length only. A custom event is its sender's to word.</summary>
    [Fact]
    public async Task WhatAProgramSaid_IsOnlyALengthOnDisk()
    {
        var at = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await using var log = new EventLog(_dir, time: new FakeTimeProvider(at));
        var ms = at.ToUnixTimeMilliseconds();
        log.Append(new("e-test-1", 1, ms, EventTypes.ProcessNotify, new EventSubject("p1"), new { title = "SECRET", body = "SECRET", state = "idle" }, null));
        log.Append(new("e-test-2", 2, ms, EventTypes.Custom, new EventSubject("p1"), new { title = "mine", said = "published" }, null));
        log.Append(new("e-test-3", 3, ms, "server.shutdownPending", EventSubject.None, new { terminals = new[] { new { processId = "p-9", name = "SECRET" } } }, null));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        var file = await File.ReadAllTextAsync(Path.Combine(_dir, "2026-11-28.jsonl"));
        Assert.DoesNotContain("SECRET", file);
        Assert.Contains("p-9", file);
        Assert.Contains("(6 chars)", file);
        Assert.Contains("\"state\":\"idle\"", file);
        Assert.Contains("published", file);
        Assert.Equal(3, file.Trim().Split('\n').Length);
    }

    /// <summary>
    /// A lease holder's name is its terminal's title, which a shell sets to the command line it runs; reasons are free
    /// text. The disk keeps their length and the program, while subscribers and the ring have them in full.
    /// </summary>
    [Fact]
    public async Task ALeasesHolderAndReason_AreOnlyALengthOnDisk_AndTheProgramIsNamed()
    {
        var at = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await using var log = new EventLog(_dir, time: new FakeTimeProvider(at));
        var bus = new EventBus();
        var table = new BeagleTerm.SessionServer.Fleet.FleetLeaseTable(null, [new("basebox-win", "e2e-windows")]);
        using (var fleet = new BeagleTerm.SessionServer.Fleet.FleetRpcHandler(table, null, new DesktopChangeFeed(), _ => true, _ => "claude")
               { Bus = bus, ProgramOf = pid => pid == "p4" ? "npm" : null })
        {
            var holder = new BeagleTerm.SessionServer.Fleet.FleetHolder("local", "p4", "npm run e2e --token=SECRET");
            table.Request(holder, "basebox-win", "because SECRET");
            table.Request(holder, "e2e-windows", "also SECRET");
            table.Request(new("other-host", "p4", "SECRET"), "basebox-win", null);
            fleet.OnProcessGone("p4");
        }
        var leases = bus.Recent(EventFilter.Everything);
        Assert.Equal([EventTypes.FleetLeased, EventTypes.FleetQueued, EventTypes.FleetReleased], leases.Select(e => e.Type).Distinct().Order());
        Assert.Contains(leases, e => JsonRpcProtocol.SerializeValue(e.Wire()).Contains("--token=SECRET", StringComparison.Ordinal));

        var host = new BeagleTerm.SessionServer.Shutdown.DaemonShutdownHost(null!, null!, bus, () => [], _ => Task.CompletedTask);
        foreach (var type in new[] { "server.shutdownPending", "server.shutdownCancelled", "server.shutdownProceeding" })
            host.Emit(type, new { action = "stop", reason = "SECRET" });
        foreach (var e in bus.Recent(EventFilter.Everything)) log.Append(e with { At = at.ToUnixTimeMilliseconds() });
        log.Append(new("e-9", 9, at.ToUnixTimeMilliseconds(), EventTypes.ProcessNotify, new EventSubject("p1"), new { reason = "paused" }, null));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        var lines = (await File.ReadAllTextAsync(Path.Combine(_dir, "2026-11-28.jsonl"))).Trim().Split('\n');
        Assert.Equal(leases.Count + 4, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("SECRET", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("\"holderName\":\"(26 chars)\"", StringComparison.Ordinal)
            && l.Contains("\"holderProgram\":\"npm\"", StringComparison.Ordinal) && l.Contains("\"holderProcessId\":\"p4\"", StringComparison.Ordinal));
        Assert.All(lines.Where(l => l.Contains("other-host", StringComparison.Ordinal)), l => Assert.DoesNotContain("\"npm\"", l));
        Assert.Contains(lines, l => l.Contains("\"reason\":\"paused\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DaysPastRetention_AreRemoved_AndNothingElseInTheDirectory()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "2026-11-01.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(_dir, "2026-11-25.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "mine");
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await using var log = new EventLog(_dir, days: 7, time: new FakeTimeProvider(now));

        log.Append(Event(1, now));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        Assert.False(File.Exists(Path.Combine(_dir, "2026-11-01.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "2026-11-25.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "notes.txt")));
    }

    [Fact]
    public async Task OverTheSizeBound_TheOldestDayGoes_AndWhatStillCannotFitIsDroppedAndCounted()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "2026-11-27.jsonl");
        File.WriteAllText(old, new string('x', 60 * 1024) + "\n");
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await using var log = new EventLog(_dir, maxBytes: 64 * 1024, time: new FakeTimeProvider(now));

        // Fill today well past the bound: yesterday is removed first, then today's overflow is dropped.
        for (var i = 0; i < 2000; i++) log.Append(Event(i, now));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        Assert.False(File.Exists(old));
        var today = new FileInfo(Path.Combine(_dir, "2026-11-28.jsonl"));
        Assert.True(today.Length <= 64 * 1024);
        Assert.True(log.Dropped > 0);
    }

    [Fact]
    public async Task ALowDisk_DropsAppends_InsteadOfFillingIt()
    {
        var now = DateTimeOffset.UtcNow;
        var guard = new DiskSpaceGuard(_dir, 1024, "event log writes", freeBytes: _ => 0);
        await using var log = new EventLog(_dir, time: new FakeTimeProvider(now), disk: guard);

        log.Append(Event(1, now));
        await log.FlushAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, log.Dropped);
        Assert.False(Directory.Exists(_dir) && Directory.EnumerateFiles(_dir).Any());
    }
}
