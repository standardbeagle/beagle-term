using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.SessionServer.ProcessMailboxes;

namespace BeagleTerm.Tests.Messaging;

/// <summary>Mailboxes kept in <c>posts.db</c>: what a daemon accepted is there, once and in order, for the next one.</summary>
public sealed class MailboxStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-mailbox-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private string DbPath => Path.Combine(_dir, "posts.db");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly Sender Lead = new("%1", "p1", "%1", "lead", "client-1", Verified: true);

    /// <summary>A daemon's mailboxes over this test's file; a second call is the next daemon.</summary>
    private ProcessMailboxes Open(DiskSpaceGuard? disk = null) => new(new MailboxStore(DbPath, disk), _time);

    private Message Msg(ProcessMailboxes box, string process, string address, string text, string? id = null) =>
        new(id ?? box.NextId(), "t", null, Lead, address, process, text, "mailbox", _time.GetUtcNow().UtcDateTime);

    private static Task<IReadOnlyList<Message>> Read(ProcessMailboxes box, string address, bool peek = false) =>
        box.ReceiveAsync(address, 100, peek, TimeSpan.Zero, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private static Reader Live(string id) => new(id, () => true);

    private static Task<IReadOnlyList<Message>> Offer(ProcessMailboxes box, string address, Reader reader, bool willAck) =>
        box.OfferAsync(address, 100, reader, willAck, TimeSpan.Zero, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    /// <summary>A daemon that has this one process, which answers to its id and to its address.</summary>
    private static Func<string, string?> Has(string process, string address) => a => a == process || a == address ? address : null;

    private long Scalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>Everything the file and its WAL hold, as text.</summary>
    private string Bytes() => string.Concat(Directory.GetFiles(_dir, "posts.db*").Select(f =>
    {
        using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return System.Text.Encoding.Latin1.GetString(m.ToArray());
    }));

    [Fact]
    public async Task AcceptedMail_IsThereForTheNextDaemon_InOrder_Once_UnderTheProcessesNewAddress()
    {
        var first = Open();
        foreach (var text in new[] { "a", "b", "c" }) Assert.Equal(EnqueueResult.Ok, first.Enqueue(Msg(first, "p2", "%2", text)));

        var second = Open();
        Assert.Equal((0, 0), second.Prune(Has("p2", "%7"))); // this daemon gave it another pane number
        Assert.Equal(0, second.Count("%2"));
        var got = await Read(second, "%7");
        Assert.Equal(["a", "b", "c"], got.Select(m => m.Text));
        Assert.All(got, m => Assert.Equal("%7", m.To));
        Assert.All(got, m => Assert.Equal("p1", m.From.Address)); // the sender is gone: its process id, never a reused pane number

        var third = Open();
        third.Prune(Has("p2", "%7"));
        Assert.Empty(await Read(third, "%7"));
        Assert.Equal(Read_, third.Receipts(got[0].Id)!.Single().State);
    }

    private const string Read_ = ProcessMailboxes.Read;

    [Fact]
    public void MailWhoseProcessIsNotHere_IsHeld_NotPruned_AndNotCountedAgainstLiveMail()
    {
        var first = Open();
        first.Enqueue(Msg(first, "p2", "%2", "waiting"));

        var second = Open();
        for (var i = 0; i < 3; i++) Assert.Equal((0, 0), second.Prune((string _) => (string?)null));
        Assert.Equal(1, second.HeldCount);
        Assert.Equal(0, second.TotalChars);
        Assert.Equal(1, Open().HeldCount);
    }

    [Fact]
    public void MailOfAProcessThisDaemonSawEnd_IsDropped_AndStaysDropped()
    {
        var first = Open();
        var m = Msg(first, "p2", "%2", "too late");
        first.Enqueue(m);
        Assert.Equal((1, 0), first.Prune((string _) => (string?)null));

        var second = Open();
        Assert.Equal(0, second.HeldCount);
        Assert.Equal(Dropped, second.Receipts(m.Id)!.Single().State);
    }

    [Fact]
    public void ADaemonGoingDown_DropsNothingItsTeardownEnds()
    {
        var first = Open();
        first.Enqueue(Msg(first, "p2", "%2", "keep me"));
        first.KeepAll();
        Assert.Equal((0, 0), first.Prune((string _) => (string?)null));
        Assert.Equal(1, Open().HeldCount);
    }

    [Fact]
    public async Task AFrozenDaemon_TakesAndHandsOutNothing_ButRecordsAcks_AndAThawCarriesOn()
    {
        var donor = Open();
        var read = Msg(donor, "p2", "%2", "read during the hand-over");
        donor.Enqueue(read);
        donor.Enqueue(Msg(donor, "p2", "%2", "unread"));
        donor.Freeze();

        Assert.Equal(EnqueueResult.Upgrading, donor.Enqueue(Msg(donor, "p2", "%2", "late")));
        Assert.Empty(await Offer(donor, "%2", Live("c"), willAck: true));
        Assert.Equal(1, donor.Ack("%2", [read.Id], "recv"));

        var successor = Open();
        successor.Prune(Has("p2", "%2"));
        Assert.Equal(["unread"], (await Read(successor, "%2")).Select(m => m.Text));

        // The hand-over failed after all: what the successor handed out is not handed out again.
        donor.Thaw();
        Assert.Equal(0, donor.Count("%2"));
        Assert.Equal(0, donor.TotalChars);
        Assert.Equal(EnqueueResult.Ok, donor.Enqueue(Msg(donor, "p2", "%2", "after")));
    }

    [Fact]
    public void ASuccessorOpenedEarly_PicksUpWhatItsDonorTookSince()
    {
        var donor = Open();
        var successor = Open();
        donor.Enqueue(Msg(donor, "p2", "%2", "one"));
        successor.SyncFromStore();
        successor.SyncFromStore();
        Assert.Equal(1, successor.HeldCount);
    }

    [Fact]
    public async Task ALowDisk_RefusesTheMessage_AndLeavesNothingBehind()
    {
        long free = 0;
        var box = Open(new DiskSpaceGuard(DbPath, 1000, "mailbox writes", _ => free, TimeSpan.Zero));
        var m = Msg(box, "p2", "%2", "x");
        Assert.Equal(EnqueueResult.NotSaved, box.Enqueue(m));
        Assert.Equal((0, 0L), (box.Count("%2"), box.TotalChars));
        Assert.Null(box.Receipts(m.Id));

        free = 1_000_000;
        Assert.Equal(EnqueueResult.Ok, box.Enqueue(m));
        Assert.Equal(m.Id, Assert.Single(await Read(box, "%2")).Id);
    }

    [Fact]
    public void AFileThatCannotBeWritten_RefusesTheMessage_AndRecoversWhenItCan()
    {
        Directory.CreateDirectory(DbPath); // a directory where the file belongs
        var box = Open();
        var m = Msg(box, "p2", "%2", "x");
        Assert.Equal(EnqueueResult.NotSaved, box.Enqueue(m));
        Assert.Equal(0, box.Count("%2"));

        Directory.Delete(DbPath);
        Assert.Equal(EnqueueResult.Ok, box.Enqueue(m));
        Assert.Equal(1, Open().HeldCount);
    }

    [Fact]
    public void TheSameId_ToTheSameProcess_IsKeptOnce_AlsoByTheNextDaemon_AlsoOnceRead()
    {
        var first = Open();
        var m = Msg(first, "p2", "%2", "once");
        Assert.Equal(EnqueueResult.Ok, first.Enqueue(m));
        Assert.Equal(EnqueueResult.Duplicate, first.Enqueue(m));
        Assert.Equal(EnqueueResult.Ok, first.Enqueue(m with { To = "%3", ToProcessId = "p3" })); // a broadcast shares its id

        var second = Open();
        Assert.Equal(EnqueueResult.Duplicate, second.Enqueue(m with { To = "%8" }));
        second.Prune(Has("p2", "%8"));
        Assert.Equal(1, second.Ack("%8", [m.Id]));
        Assert.Equal(EnqueueResult.Duplicate, second.Enqueue(m with { To = "%8" }));
        Assert.Equal(0, second.Count("%8"));
    }

    [Fact]
    public async Task AReaderThatWillAck_TakesNothingUntilItDoes_AndALostReplyComesBack()
    {
        var box = Open();
        var m = Msg(box, "p2", "%2", "hello");
        box.Enqueue(m);

        Assert.Single(await Offer(box, "%2", Live("c1"), willAck: true));
        Assert.Equal((1, 0), (box.Count("%2"), box.Remaining("%2")));
        Assert.Empty(await Offer(box, "%2", Live("c2"), willAck: true)); // in c1's hands
        Assert.Single(await Offer(box, "%2", Live("c1"), willAck: true)); // c1 asks again

        box.Release("c1");
        Assert.Single(await Offer(box, "%2", Live("c2"), willAck: true));
        Assert.Equal(1, Open().HeldCount); // still on disk
        Assert.Equal(1, box.Ack("%2", [m.Id], "recv"));
        Assert.Equal(0, Open().HeldCount);
        Assert.Equal("recv", box.Receipts(m.Id)!.Single().Via);
    }

    [Fact]
    public async Task AWaiter_IsHandedWhatAnotherReaderLetGo()
    {
        var box = Open();
        box.Enqueue(Msg(box, "p2", "%2", "hello"));
        await Offer(box, "%2", Live("c1"), willAck: true);
        var waiting = box.OfferAsync("%2", 10, Live("c2"), willAck: true, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        box.Release("c1");
        Assert.Equal("hello", Assert.Single(await waiting.WaitAsync(TestTimeouts.Hang)).Text);
    }

    [Fact]
    public async Task AReaderWhoseConnectionEndedWhileItWaited_IsHandedNothing()
    {
        var box = Open();
        var alive = true;
        var waiting = box.OfferAsync("%2", 10, new Reader("c1", () => alive), willAck: false, TimeSpan.FromMinutes(5), CancellationToken.None);
        alive = false;
        box.Enqueue(Msg(box, "p2", "%2", "hello"));
        Assert.Empty(await waiting.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(1, box.Remaining("%2"));
    }

    [Fact]
    public void ASettleThatCouldNotBeWritten_IsWrittenWithTheNextWrite()
    {
        var store = new MailboxStore(DbPath);
        var box = new ProcessMailboxes(store, _time);
        var m = Msg(box, "p2", "%2", "read once");
        box.Enqueue(m);
        using (var db = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "ALTER TABLE inbox RENAME TO inbox_away";
            cmd.ExecuteNonQuery();
            Assert.Equal(1, box.Ack("%2", [m.Id]));
            cmd.CommandText = "ALTER TABLE inbox_away RENAME TO inbox";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM inbox WHERE state = 'queued'"));
        box.Enqueue(Msg(box, "p3", "%3", "next"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM inbox WHERE state = 'queued'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM inbox WHERE state = 'read' AND body IS NULL"));
    }

    [Fact]
    public void TheFile_HoldsNoTokenAndNoConnectionId_AndIsTheOwnersAlone()
    {
        var process = "p-" + Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(process);
        try
        {
            var box = Open();
            var m = Msg(box, "p2", "%2", $"my token is {token}") with { From = Lead with { Name = token, ClientId = "client-secretish" } };
            Assert.Equal(EnqueueResult.Ok, box.Enqueue(m));
            Assert.DoesNotContain(token, Bytes());
            Assert.DoesNotContain("client-secretish", Bytes());
        }
        finally { ProcessTokens.Revoke(process); }
        if (OperatingSystem.IsWindows()) return;
        Assert.All(Directory.GetFiles(_dir, "posts.db*"), f => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f)));
    }

    [Fact]
    public void TheTable_LeavesTheFileReadableToAnOlderDaemonsPosts()
    {
        var box = Open();
        box.Enqueue(Msg(box, "p2", "%2", "hello"));
        Assert.Equal(0, Scalar("PRAGMA user_version")); // the version is the post store's, and it sets it
        _ = new PostStore(DbPath);
        Assert.InRange(Scalar("PRAGMA user_version"), 0, PostStore.SchemaVersion);
        Assert.Equal(1, Open().HeldCount);
    }

    [Fact]
    public void AFileFromANewerSchema_IsNeverWritten()
    {
        using (var db = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }
        var box = Open();
        Assert.Equal(EnqueueResult.NotSaved, box.Enqueue(Msg(box, "p2", "%2", "x")));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'inbox'"));
    }

    [Fact]
    public void HeldMail_IsBoundedByAge()
    {
        var first = Open();
        first.Enqueue(Msg(first, "p-old", "%2", "old"));
        _time.Advance(MaxHeldAge + TimeSpan.FromDays(1));
        first.Enqueue(Msg(first, "p-new", "%3", "new"));

        Assert.Equal(1, Open().HeldCount);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM inbox WHERE state = 'dropped' AND to_process = 'p-old' AND body IS NULL"));
    }

    [Fact]
    public void APingAlreadyTyped_IsNotTypedAgainByTheNextDaemon()
    {
        var first = Open();
        first.Enqueue(Msg(first, "p2", "%2", "told"));
        first.Enqueue(Msg(first, "p3", "%3", "untold"));
        first.Pinged(first.TakePing("%2"));

        var second = Open();
        second.Prune(a => a switch { "p2" => "%2", "p3" => "%3", _ => a });
        Assert.False(second.PingDue("%2"));
        Assert.True(second.PingDue("%3"));
    }
}
