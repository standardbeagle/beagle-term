using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Messaging;

/// <summary>The bounded per-recipient queues behind <c>msg.recv</c>.</summary>
public class ProcessMailboxesTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly ProcessMailboxes.Sender Lead = new("%1", "p1", "%1", "lead", "c1");

    private static ProcessMailboxes.Message Msg(ProcessMailboxes box, string to, string text) =>
        new(box.NextId(), "t", null, Lead, to, null, text, "mailbox", DateTime.UtcNow);

    [Fact]
    public async Task Receive_IsFifo_AndConsumesUnlessPeeking()
    {
        var box = new ProcessMailboxes();
        box.Enqueue(Msg(box, "%2", "a"));
        box.Enqueue(Msg(box, "%2", "b"));
        box.Enqueue(Msg(box, "%2", "c"));

        var peeked = await box.ReceiveAsync("%2", 2, peek: true, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(["a", "b"], peeked.Select(m => m.Text));
        Assert.Equal(3, box.Count("%2"));

        var taken = await box.ReceiveAsync("%2", 2, peek: false, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(["a", "b"], taken.Select(m => m.Text));
        Assert.Equal(1, box.Count("%2"));
        Assert.Equal(1, box.TotalChars);
    }

    [Fact]
    public void Ack_RemovesTheNamedMessagesOrAll()
    {
        var box = new ProcessMailboxes();
        var a = Msg(box, "%2", "a");
        box.Enqueue(a);
        box.Enqueue(Msg(box, "%2", "b"));
        Assert.Equal(1, box.Ack("%2", [a.Id, "m-unknown"]));
        Assert.Equal(1, box.Count("%2"));
        Assert.Equal(1, box.Ack("%2", null));
        Assert.Equal(0, box.TotalChars);
        Assert.Equal(0, box.Ack("%9", null));
    }

    [Fact]
    public void AFullMailbox_RefusesTheNewMessage_AndKeepsTheOld()
    {
        var box = new ProcessMailboxes();
        for (var i = 0; i < ProcessMailboxes.MaxMessagesPerMailbox; i++)
            Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, box.Enqueue(Msg(box, "%2", "x")));
        Assert.Equal(ProcessMailboxes.EnqueueResult.MailboxFull, box.Enqueue(Msg(box, "%2", "y")));
        Assert.Equal(ProcessMailboxes.MaxMessagesPerMailbox, box.Count("%2"));
        // Another recipient is unaffected.
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, box.Enqueue(Msg(box, "%3", "y")));
    }

    [Fact]
    public void TheStore_RefusesOnceItsTotalTextBudgetIsUsed()
    {
        var box = new ProcessMailboxes();
        var big = new string('x', ProcessMailboxes.MaxTextChars);
        var perStore = (int)(ProcessMailboxes.MaxTotalChars / ProcessMailboxes.MaxTextChars);
        for (var i = 0; i < perStore; i++)
            Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, box.Enqueue(Msg(box, "%" + (i % 8), big)));
        Assert.Equal(ProcessMailboxes.EnqueueResult.StoreFull, box.Enqueue(Msg(box, "%99", "x")));
        Assert.Equal(ProcessMailboxes.MaxTotalChars, box.TotalChars);
    }

    [Fact]
    public async Task AWaitingReceive_WakesOnArrival()
    {
        var box = new ProcessMailboxes();
        var waiting = box.ReceiveAsync("%2", 10, peek: false, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        box.Enqueue(Msg(box, "%2", "hello"));
        var got = await waiting.WaitAsync(Bound);
        Assert.Equal("hello", Assert.Single(got).Text);
    }

    [Fact]
    public void Ids_FromTwoDaemonLifetimes_NeverCollide()
    {
        // One store per daemon process: a restart or a live upgrade is a new store.
        var first = new ProcessMailboxes();
        var second = new ProcessMailboxes();
        var a = Enumerable.Range(0, 50).Select(_ => first.NextId()).ToList();
        var b = Enumerable.Range(0, 50).Select(_ => second.NextId()).ToList();
        Assert.Equal(50, a.Distinct().Count());
        Assert.Empty(a.Intersect(b));
    }

    [Fact]
    public async Task AWaitingReceive_EndsEmptyAtItsDeadline()
    {
        var box = new ProcessMailboxes();
        var got = await box.ReceiveAsync("%2", 10, peek: false, TimeSpan.FromMilliseconds(30), CancellationToken.None).WaitAsync(Bound);
        Assert.Empty(got);
    }

    [Fact]
    public async Task Prune_DropsMailboxesOfProcessesThatAreGone_AndWakesTheirWaiters()
    {
        var box = new ProcessMailboxes();
        box.Enqueue(Msg(box, "%2", "kept"));
        box.Enqueue(Msg(box, "%3", "gone"));
        // A long wait, so only Prune can end it inside the bound.
        var waiting = box.ReceiveAsync("%4", 10, peek: false, TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Equal(2, box.Prune(address => address == "%2"));
        Assert.Empty(await waiting.WaitAsync(Bound));
        // The woken waiter did not bring its pruned mailbox back.
        Assert.Equal(1, box.MailboxCount);
        Assert.Equal(4, box.TotalChars);
    }

    /// <summary>
    /// A live process is never pruned for having moved: a message sent to its process id before it
    /// became a pane (whose pane id is now its address) MOVES to the address it goes by now, ahead of
    /// what arrived there since. Only a process that answers to nothing (exited) loses its mailbox.
    /// </summary>
    [Fact]
    public async Task Prune_MovesTheMailOfAProcessWhoseAddressChanged_AndDropsOnlyTheExited()
    {
        var box = new ProcessMailboxes();
        box.Enqueue(Msg(box, "p-abc", "first"));
        box.Enqueue(Msg(box, "%9", "second"));
        box.Enqueue(Msg(box, "p-dead", "lost"));
        box.Enqueue(Msg(box, "%2", "detached-but-alive"));

        var (dropped, moved) = box.Prune(address => address switch
        {
            "p-abc" => "%9",       // same process, now a pane
            "p-dead" => null,      // exited
            _ => address,          // live under the same address (attached or not)
        });

        Assert.Equal((1, 1), (dropped, moved));
        var got = await box.ReceiveAsync("%9", 10, peek: false, TimeSpan.Zero, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(["first", "second"], got.Select(m => m.Text).ToArray());
        Assert.Equal(1, box.Count("%2"));
        Assert.Equal(0, box.Count("p-dead"));
        Assert.Equal("detached-but-alive".Length, box.TotalChars);
    }

    [Fact]
    public void Recall_FindsRecentMessages_AndForgetsTheOldestPastItsBound()
    {
        var box = new ProcessMailboxes();
        box.Remember("m-first", "t1", Lead);
        Assert.Equal("t1", box.Recall("m-first")?.Thread);
        for (var i = 0; i < ProcessMailboxes.RecentIndexSize; i++) box.Remember("m" + i, "t", Lead);
        Assert.Null(box.Recall("m-first"));
        Assert.NotNull(box.Recall("m0"));
        Assert.Null(box.Recall(null));
    }

    /// <summary>
    /// The limit is said to the sender as it sends. Everything accepted under it is still there when every process ends unread, and
    /// BeagleTerm's own note, which is what makes room again, is always taken.
    /// </summary>
    [Fact]
    public void WhatIsAcceptedNeverGoesForWantOfRoom_TheSendOverTheLimitIsRefused()
    {
        var mail = new ProcessMailboxes { EndedUnread = _ => { } };
        ProcessMailboxes.Message From(string? sender, string client, int n, string to) =>
            new($"m{n}", $"m{n}", null, new(sender ?? "beagleterm", sender, null, null, client), to, to, "x", "mailbox", DateTime.UtcNow);
        for (var i = 0; i < ProcessMailboxes.MaxHeldMessages; i++)
            Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, mail.Enqueue(From("p-lead", "c1", i, $"p{i / ProcessMailboxes.MaxMessagesPerMailbox}")));

        Assert.Equal(ProcessMailboxes.EnqueueResult.StoreFull, mail.Enqueue(From("p-lead", "c1", 9001, "p-other")));
        mail.Prune(_ => false); // all of them end
        Assert.Equal(ProcessMailboxes.MaxHeldMessages, mail.HeldCount);
        Assert.Equal(ProcessMailboxes.EnqueueResult.StoreFull, mail.Enqueue(From("p-lead", "c1", 9002, "p-other")));
        // Not everything BeagleTerm says: the note that tells a sender, here or from a host that is full as well.
        Assert.Equal(ProcessMailboxes.EnqueueResult.StoreFull, mail.Enqueue(From(null, MessageRpcHandler.DaemonClientId, 9003, "p-lead")));
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, mail.Enqueue(From(null, "a-courier", 9005, "p-lead") with { MakesRoom = true }));

        mail.DropHeld("p0", mail.HeldFor("p0")); // told
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, mail.Enqueue(From("p-lead", "c1", 9004, "p-other")));
    }
}
