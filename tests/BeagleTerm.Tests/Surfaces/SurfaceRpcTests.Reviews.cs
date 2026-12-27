using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// Review panels: a surface its emitter waits on is pending (the daemon's mark, on the wire); the
/// user's answer files it in the archive and takes it off the strip, without changing what the
/// emitter receives; a dismissal or a withdrawal is filed too; a part of an answer is not an answer.
/// </summary>
public partial class SurfaceRpcTests
{
    private static async Task<Rig> RigWithAPendingReviewAsync()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 20 }));
        return rig;
    }

    /// <summary>What the review archive listed: the surface posts that are closed, newest first.</summary>
    private static List<Post> Archived(Rig rig) => rig.Handler.Delivery.Posts.List(filter: SurfaceRpcHandler.IsArchived).ToList();

    private static JsonElement Listed(JsonElement listReply) =>
        Assert.Single(Result(listReply).GetProperty("surfaces").EnumerateArray());

    [Fact]
    public async Task APostedSurface_IsNotAReview_UntilItsEmitterWaitsOnIt()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Null(rig.Handler.Store.Get("p-agent", "plan")!.Review);
        // A wait on nothing in particular is not waiting on THIS surface.
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", waitMs = 20 }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "plan")!.Review);

        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 20 }));
        var review = rig.Handler.Store.Get("p-agent", "plan")!.Review!;
        Assert.Equal(SurfaceReview.Pending, review.State);

        var wire = Listed(await CallAsync(rig, rig.Gui, "surface.list", new { })).GetProperty("review");
        Assert.Equal("pending", wire.GetProperty("state").GetString());
        Assert.True(DateTime.TryParse(wire.GetProperty("since").GetString(), out _));
    }

    [Fact]
    public async Task AWaitRetried_KeepsTheFirstMoment()
    {
        var rig = await RigWithAPendingReviewAsync();
        var since = rig.Handler.Store.Get("p-agent", "plan")!.Review!.Since;
        await Task.Delay(15);
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 20 }));
        Assert.Equal(since, rig.Handler.Store.Get("p-agent", "plan")!.Review!.Since);
    }

    [Fact]
    public async Task Submit_FilesTheQuestionAndTheAnswer_AndTheEmitterStillGetsIt()
    {
        var rig = await RigWithAPendingReviewAsync();
        // A watching client (not the one pressing, whose own reply would share its sink with the broadcast).
        Result(await CallAsync(rig, rig.Stranger, "surface.list", new { subscribe = true }));

        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 });
        var reply = Result(await CallAsync(rig, rig.Gui, "surface.action", new
        {
            ownerProcessId = "p-agent", id = "plan", actionId = "reject", values = new { comment = "split commit 2" },
        }));
        var archiveId = reply.GetProperty("archiveId").GetString();
        Assert.NotNull(archiveId);

        // The emitter's answer is exactly what it always was.
        var e = Assert.Single(Result(await waiting.WaitAsync(Bound)).GetProperty("events").EnumerateArray());
        Assert.Equal("reject", e.GetProperty("actionId").GetString());
        Assert.Equal("split commit 2", e.GetProperty("values").GetProperty("comment").GetString());

        // Archived: question, answer, asker.
        var entry = rig.Handler.Delivery.Posts.Get(archiveId!)!;
        Assert.Equal(Post.Answered, entry.State);
        Assert.Equal("submitted", SurfaceRpcHandler.ArchiveOutcome(entry));
        Assert.Equal("reject", entry.Answer!.ActionId);
        Assert.Equal("Request changes", entry.Answer.Label);
        Assert.Equal("split commit 2", entry.Answer.Values!.Value.GetProperty("comment").GetString());
        Assert.Equal("Plan: ship surfaces", entry.Title);
        Assert.Contains("Daemon store", entry.Surface!.Data.GetProperty("markdown").GetString());
        Assert.Equal("Claude Code", entry.From.Name);

        // Not deleted: still in the store, marked answered (off the strip), and announced.
        Assert.Equal(SurfaceReview.Submitted, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
        var archived = await NotificationAsync(rig.Stranger, "surface.archived");
        Assert.Equal(archiveId, archived.GetProperty("entry").GetProperty("archiveId").GetString());
    }

    /// <summary>First answer wins. Two at once are in the model (answer-twice-race.kdl), which drives both ways in.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondPress_IsRefused_AndTheProgramHearsTheFirstOnly(bool partial)
    {
        var rig = await RigWithAPendingReviewAsync();
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" }));
        var second = await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "reject", partial });
        Assert.Equal("answered", Reason(second));
        Assert.StartsWith("Already answered", second.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("approve", Assert.Single(Archived(rig)).Answer!.ActionId);
        var heard = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 0 }));
        Assert.Equal("approve", Assert.Single(heard.GetProperty("events").EnumerateArray()).GetProperty("actionId").GetString());
    }

    /// <summary>A window that reads slowly holds up no answer: what the answer announces, it announces with the gate open.</summary>
    [Fact]
    public async Task AnAnswer_IsAnnounced_OnlyOnceOthersMayAnswerAgain()
    {
        var rig = await RigWithAPendingReviewAsync();
        var store = rig.Handler.Store;
        bool? open = null;
        store.Changed += r =>
        {
            if (r.Review?.State != SurfaceReview.Submitted) return;
            // Another thread's act passes the gate while this is being said.
            open = Task.Run(() => store.Raise("p-agent", "other", "action", "x", null, liveOwner: true)).Wait(Bound);
        };
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" }));
        Assert.True(open);
    }

    [Fact]
    public async Task AWaitOnAPageThatClosedItself_IsRefused_NotLeftWaiting()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" }));
        Assert.True(rig.Handler.Store.CloseAnswered(rig.Handler.Store.Get("p-agent", "plan")!, () => { }));
        // Its answer is still handed over first.
        var heard = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 60_000 }));
        Assert.Equal("approve", Assert.Single(heard.GetProperty("events").EnumerateArray()).GetProperty("actionId").GetString());
        Assert.Equal("answered-closed", Reason(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 60_000 })));
    }

    [Fact]
    public async Task ASurfaceNobodyWaitsOn_TakesOnePress_AndAChangeOfMind()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "reject" }));
        var again = await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });
        Assert.Equal("answer-given", again.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(1, rig.Handler.Store.EventCount("p-agent"));
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve", change = true }));
        Assert.Equal(2, rig.Handler.Store.EventCount("p-agent"));
    }

    [Fact]
    public async Task APartOfAnAnswer_IsDelivered_ButFilesNothing()
    {
        var rig = await RigWithAPendingReviewAsync();
        var part = Result(await CallAsync(rig, rig.Gui, "surface.action",
            new { ownerProcessId = "p-agent", id = "plan", actionId = "approve", partial = true }));
        Assert.True(part.GetProperty("delivered").GetBoolean());
        Assert.Empty(Archived(rig));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
    }

    [Fact]
    public async Task AnAnsweredReview_PublishedAgain_IsLiveAgain_AndItsNextWaitMakesItPending()
    {
        var rig = await RigWithAPendingReviewAsync();
        await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });

        // An interview's "thinking…" or next round: something new to show, so it is back on the strip.
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { @as = "p-agent", id = "plan", data = new { markdown = "round 2" } }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "plan")!.Review);

        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 20 }));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
        await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });
        Assert.Equal(2, Archived(rig).Count);   // one entry per round answered
    }

    [Fact]
    public async Task APendingReview_RedrawnByItsEmitter_StaysPending()
    {
        var rig = await RigWithAPendingReviewAsync();
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { @as = "p-agent", id = "plan", data = new { markdown = "# Plan v2" } }));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
    }

    private static object Interview(string status) => new
    {
        @as = "p-agent", carrier = "mcp", id = "iv", kind = "frame", title = "Billing service: open decisions", placement = "panel",
        data = new { html = "<p>interview</p>", app = "beagle-interview/1", status, round = 1 },
    };

    [Fact]
    public async Task AnInterviewFinishedWithARoundUnanswered_IsNotPending_AndItsPostClosesWithdrawn()
    {
        // interview_done redraws the surface as finished. A pending mark survives an ordinary redraw (a wait retried
        // after a timeout), but kept here it listed the finished interview under To review, "waiting for your answer".
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("asking")));
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "iv", waitMs = 20 }));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "iv")!.Review!.State);
        Assert.NotNull(rig.Handler.Delivery.Posts.OpenIn("p-agent", "iv"));

        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("done")));

        Assert.Null(rig.Handler.Store.Get("p-agent", "iv")!.Review);
        Assert.Null(rig.Handler.Delivery.Posts.OpenIn("p-agent", "iv"));
        Assert.Equal("withdrawn", SurfaceRpcHandler.ArchiveOutcome(Assert.Single(Archived(rig))));
    }

    [Fact]
    public async Task AnInterviewRedrawnMidRound_StaysPending()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("asking")));
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "iv", waitMs = 20 }));
        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("asking")));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "iv")!.Review!.State);
        Assert.NotNull(rig.Handler.Delivery.Posts.OpenIn("p-agent", "iv"));
    }

    [Fact]
    public async Task AnAnsweredInterview_IsNotPutUpAgainByAWait_AndAWaiterThatAsksIsTold()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("asking")));
        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "iv", waitMs = 10_000 });
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "iv", actionId = "answer", values = new { round = 1 } }));
        var heard = Assert.Single(Result(await waiting.WaitAsync(Bound)).GetProperty("events").EnumerateArray()).GetProperty("eventId").GetString();

        // The same waiter goes on, having acknowledged the answer: what put the answered page back on screen.
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "iv", ack = new[] { heard }, waitMs = 20 }));
        Assert.Equal(SurfaceReview.Submitted, rig.Handler.Store.Get("p-agent", "iv")!.Review!.State);
        Assert.Null(rig.Handler.Delivery.Posts.OpenIn("p-agent", "iv"));

        var told = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent",
            new { @as = "p-agent", surfaceId = "iv", tellAnswered = true, waitMs = 60_000 }).WaitAsync(Bound));
        Assert.True(told.GetProperty("answered").GetBoolean());
        Assert.Empty(told.GetProperty("events").EnumerateArray());
        Assert.Null(rig.Handler.Delivery.Posts.OpenIn("p-agent", "iv"));
    }

    [Fact]
    public async Task DismissingAnInterview_SaysWhichRound()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", Interview("asking")));
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "iv", by = "user" }));

        var events = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent" })).GetProperty("events");
        Assert.Equal(1, Assert.Single(events.EnumerateArray()).GetProperty("values").GetProperty("round").GetInt32());
    }

    [Fact]
    public async Task Dismiss_FilesItAsDismissed()
    {
        var rig = await RigWithAPendingReviewAsync();
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "plan", by = "user" }));
        var entry = Assert.Single(Archived(rig));
        Assert.Equal("dismissed", SurfaceRpcHandler.ArchiveOutcome(entry));
        Assert.Null(entry.Answer);
    }

    [Fact]
    public async Task ClosingASurfaceNobodyWaitedOn_FilesNothing()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "plan", by = "user" }));
        Assert.Empty(Archived(rig));
    }

    [Fact]
    public async Task TheEmitterClosingIt_OrExiting_FilesItAsWithdrawn()
    {
        var rig = await RigWithAPendingReviewAsync();
        Result(await CallAsync(rig, rig.Cli, "surface.close", new { @as = "p-agent", id = "plan" }));
        Assert.Equal("withdrawn", SurfaceRpcHandler.ArchiveOutcome(Assert.Single(Archived(rig))));

        var exited = await RigWithAPendingReviewAsync();
        exited.Processes.ProcessGone!("p-agent");
        Assert.Equal("withdrawn", SurfaceRpcHandler.ArchiveOutcome(Assert.Single(Archived(exited))));
        Assert.Null(exited.Handler.Store.Get("p-agent", "plan")?.Review);
        // Resolved because nobody is left to hear an answer, and kept as the record of the question.
        Assert.Equal(InboxRule.PosterGoneReason, Assert.Single(Archived(exited)).Resolved!.Reason);
    }

    [Fact]
    public async Task ArchiveList_AndGet_AnswerAnyClient_NewestFirst()
    {
        var rig = await RigWithAPendingReviewAsync();
        await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });

        var list = Result(await CallAsync(rig, rig.Cli, "surface.archiveList", new { }));
        var row = Assert.Single(list.GetProperty("entries").EnumerateArray());
        Assert.Equal("submitted", row.GetProperty("outcome").GetString());
        Assert.False(row.TryGetProperty("data", out var d) && d.ValueKind != JsonValueKind.Null);   // the list carries no content

        var id = row.GetProperty("archiveId").GetString();
        var full = Result(await CallAsync(rig, rig.Stranger, "surface.archiveGet", new { archiveId = id })).GetProperty("entry");
        Assert.Contains("Daemon store", full.GetProperty("data").GetProperty("markdown").GetString());
        Assert.Equal("no-review", Reason(await CallAsync(rig, rig.Cli, "surface.archiveGet", new { archiveId = "n-nope" })));
    }

    [Fact]
    public void TheArchiveRpcs_HaveADispatchPolicy()
    {
        Assert.True(BeagleTerm.SessionServer.DispatchOrdering.HasPolicy("surface.archiveList"));
        Assert.True(BeagleTerm.SessionServer.DispatchOrdering.HasPolicy("surface.archiveGet"));
    }
}
