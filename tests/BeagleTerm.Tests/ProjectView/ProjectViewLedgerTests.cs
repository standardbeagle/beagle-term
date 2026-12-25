using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>The project view's daemon-side ledgers and readers: activity time, turns, process trees, CPU rates, commits.</summary>
public sealed class ProjectViewLedgerTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ActivityLedger_ChargesEachStateTheTimeUntilTheNextObservation()
    {
        var ledger = new ActivityLedger();
        ledger.Observe("p", ActivityClassifier.Working, "claude", T0);
        ledger.Observe("p", ActivityClassifier.Working, null, T0.AddSeconds(10));
        ledger.Observe("p", ActivityClassifier.NeedsInput, null, T0.AddSeconds(20));
        ledger.Observe("p", ActivityClassifier.Idle, null, T0.AddSeconds(25));
        ledger.Observe("p", ActivityClassifier.Idle, null, T0.AddSeconds(26));

        var t = ledger.Get("p")!;
        Assert.Equal(20_000, t.WorkingMs);
        Assert.Equal(5_000, t.NeedsInputMs);
        Assert.Equal(1_000, t.IdleMs);
        Assert.Equal(T0.AddSeconds(20), t.LastNeedsInputAt);
        Assert.Equal(ActivityClassifier.Idle, t.State);
        Assert.Equal(T0.AddSeconds(25), t.StateSince);
        Assert.Equal("claude", t.Agent);
    }

    [Fact]
    public void ActivityLedger_DoesNotChargeTimeNobodyObserved_AndForgetsGoneTerminals()
    {
        var ledger = new ActivityLedger();
        ledger.Observe("p", ActivityClassifier.Working, null, T0);
        ledger.Observe("p", ActivityClassifier.Working, null, T0.AddHours(3)); // the host slept
        Assert.Equal((long)ActivityLedger.MaxGap.TotalMilliseconds, ledger.Get("p")!.WorkingMs);

        ledger.Retain(new HashSet<string>());
        Assert.Null(ledger.Get("p"));
    }

    [Fact]
    public void ActivityLedger_NumbersEachTimeItsTotalsBeginAtZero()
    {
        var ledger = new ActivityLedger();
        ledger.Observe("p", ActivityClassifier.NeedsInput, null, T0);
        ledger.Observe("p", ActivityClassifier.NeedsInput, null, T0.AddSeconds(10));
        var before = ledger.Get("p")!;

        ledger.Retain(new HashSet<string>());
        ledger.Observe("p", ActivityClassifier.NeedsInput, null, T0.AddSeconds(20));
        var woken = ledger.Get("p")!;
        Assert.Equal((10_000, 0), (before.NeedsInputMs, woken.NeedsInputMs));
        Assert.True(woken.Start > before.Start);
        ledger.Observe("p", ActivityClassifier.Idle, null, T0.AddSeconds(21));
        Assert.Equal(woken.Start, ledger.Get("p")!.Start);

        ledger.Restore("p", ActivityClassifier.Idle, T0, null, T0.AddSeconds(22));
        Assert.True(ledger.Get("p")!.Start > woken.Start);
    }

    [Fact]
    public void TurnLedger_PromptFilesStop_AndANewPromptSupersedesAnOpenTurn()
    {
        var turns = new TurnLedger();
        turns.Prompt("p", "k", "claude", "fix it", T0);
        Assert.True(turns.Files("p", ["/a.ts", "/a.ts", "/b.ts"]));
        turns.Prompt("p", "k", "claude", "and the tests", T0.AddMinutes(1));
        Assert.True(turns.Stop("p", T0.AddMinutes(2)));
        Assert.False(turns.Stop("p", T0.AddMinutes(3))); // nothing open any more
        Assert.False(turns.Files("p", ["/c.ts"]));

        var list = turns.ForProject("k", 10);
        Assert.Equal(["and the tests", "fix it"], list.Select(t => t.Prompt));
        Assert.Equal(TurnLedger.Outcomes.Finished, list[0].Outcome);
        Assert.Equal(TurnLedger.Outcomes.Superseded, list[1].Outcome);
        Assert.Equal(T0.AddMinutes(1), list[1].EndedAt);
        Assert.Equal(["/a.ts", "/b.ts"], list[1].Files);
        Assert.Empty(turns.ForProject("other", 10));
    }

    [Fact]
    public void TurnLedger_OpenTurnOfAGoneTerminal_EndsGone_AndOldTurnsAge()
    {
        var turns = new TurnLedger();
        turns.Prompt("p", "k", null, "x", T0);
        turns.Retain(_ => false, T0.AddMinutes(5));
        Assert.Equal(TurnLedger.Outcomes.Gone, turns.ForProject("k", 1)[0].Outcome);

        turns.Retain(_ => false, T0 + TurnLedger.Retention + TimeSpan.FromMinutes(1));
        Assert.Equal(0, turns.Count);
    }

    [Fact]
    public void TurnLedger_IsBounded()
    {
        var turns = new TurnLedger();
        for (var i = 0; i < TurnLedger.MaxTurnsPerProcess + 5; i++) turns.Prompt("p", "k", null, $"#{i}", T0.AddSeconds(i));
        Assert.Equal(TurnLedger.MaxTurnsPerProcess, turns.Count);
        turns.Prompt("q", "k", null, new string('x', TurnLedger.MaxPromptChars * 2), T0.AddMinutes(5));
        Assert.Equal(TurnLedger.MaxPromptChars, turns.ForProject("k", 1)[0].Prompt!.Length);
        turns.Files("q", Enumerable.Range(0, TurnLedger.MaxFilesPerTurn + 10).Select(i => $"/f{i}"));
        var t = turns.ForProject("k", 1)[0];
        Assert.Equal(TurnLedger.MaxFilesPerTurn, t.Files.Count);
        Assert.Equal(TurnLedger.MaxFilesPerTurn + 10, t.FilesTotal);
    }

    [Fact]
    public void ProcessTreeProbe_ParsesStat_EvenWithParensInTheName()
    {
        // pid (comm) state ppid pgrp session tty tpgid flags minflt cminflt majflt cmajflt utime stime cutime cstime
        // priority nice threads itrealvalue starttime vsize rss ...
        var line = "4242 (node (dev) srv) S 100 4242 4242 0 -1 4194304 10 0 0 0 250 50 7 3 20 0 11 0 12345 1000000 300 18446744073709551615";
        var st = ProcessTreeProbe.StatOf(ProcStat.Parse(System.Text.Encoding.UTF8.GetBytes(line))!.Value, 4096);
        Assert.Equal(100, st.Ppid);
        Assert.Equal(300UL, st.Ticks);
        Assert.Equal(10UL, st.Reaped);
        Assert.Equal(300 * 4096, st.RssBytes);
        Assert.Null(ProcStat.Parse("garbage"u8));
    }

    [Fact]
    public void ProcessTreeProbe_TreeIsTheRootAndItsDescendants()
    {
        var stats = new Dictionary<int, ProcessTreeProbe.Stat>
        {
            [10] = new(1, 0, 0), [11] = new(10, 0, 0), [12] = new(11, 0, 0), [20] = new(1, 0, 0),
        };
        var host = new ProcessTreeProbe.HostSnapshot
        {
            Stats = stats, Listening = new Dictionary<ulong, int>(), SocketInodes = _ => [],
        };
        Assert.Equal([10, 11, 12], ProcessTreeProbe.Tree(10, host));
        Assert.Equal([20], ProcessTreeProbe.Tree(20, host));
    }

    [Fact]
    public void ProcessTreeProbe_ListeningSocketsByInode()
    {
        const string table = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 00000000:0BB8 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 55501 1
               1: 0100007F:1435 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 55502 1
               2: 0100007F:9C40 0100007F:0BB8 01 00000000:00000000 00:00000000 00000000  1000        0 55503 1
            """;
        var map = new Dictionary<ulong, int>();
        ProcessTreeProbe.ParseListening(table, map);
        Assert.Equal(2, map.Count);
        Assert.Equal(3000, map[55501]);
        Assert.Equal(5173, map[55502]);
    }

    [Fact]
    public void ProcessTreeProbe_SumsATreesFigures_FromASnapshot()
    {
        var host = new ProcessTreeProbe.HostSnapshot
        {
            Stats = new Dictionary<int, ProcessTreeProbe.Stat> { [10] = new(1, 100, 1000), [11] = new(10, 50, 500), [30] = new(1, 999, 999) },
            Listening = new Dictionary<ulong, int> { [7] = 3000, [8] = 8080 },
            SocketInodes = pid => pid == 11 ? [7UL, 9UL] : [],
        };
        var r = ProcessTreeProbe.Read(10, host)!;
        Assert.Equal(TimeSpan.FromSeconds(1.5), r.CpuTime);
        Assert.Equal(1500, r.RssBytes);
        Assert.Equal(2, r.Procs);
        Assert.Equal([3000], r.Ports);
        Assert.Null(ProcessTreeProbe.Read(99, host));
    }

    [Fact]
    public void ResourceSampler_GivesARateOnlyAgainstARecentReading()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(T0));
        var sampler = new ResourceSampler(time);
        Assert.True(sampler.NeedsBaseline(["p"]));
        Assert.Null(sampler.Rate("p", TimeSpan.FromSeconds(10)));
        Assert.False(sampler.NeedsBaseline(["p"]));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(50.0, sampler.Rate("p", TimeSpan.FromSeconds(11)));
        // A window nobody uses reads once a minute: that gap still gives a rate.
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(10.0, sampler.Rate("p", TimeSpan.FromSeconds(17)));
        time.Advance(ResourceSampler.MaxAge + TimeSpan.FromSeconds(1));
        Assert.True(sampler.NeedsBaseline(["p"]));
        Assert.Null(sampler.Rate("p", TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void GitLastCommit_ParsesShaSubjectAndTime()
    {
        var c = GitLastCommit.Parse("0123456789abcdef\u001ffix: login\u001f1765108800\n")!;
        Assert.Equal("0123456789abcdef", c.Sha);
        Assert.Equal("fix: login", c.Subject);
        Assert.Equal(1765108800000, c.AtMs);
        Assert.Null(GitLastCommit.Parse(""));
    }
}
