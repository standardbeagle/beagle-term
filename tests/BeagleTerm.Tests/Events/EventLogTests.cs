using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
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
