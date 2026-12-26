using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// An answer outlives the connection it was given over: it is on disk before the waiter is woken, and a waiter is given
/// it again until it has it (<see cref="UnheardAnswers"/>). Each "restart" is a second rig over the same file.
/// </summary>
public partial class SurfaceRpcTests
{
    private sealed class PostsFile : IDisposable
    {
        private readonly TestTempDir _dirTemp = TestTempDir.Create("unheard");
        private string _dir => _dirTemp.Path;
        public string Db => Path.Combine(_dir, "posts.db");
        public PostStore Open() => new(Db);
        public Rig Rig() => NewRig(posts: Open());

        public SqliteConnection Raw()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        public long Rows()
        {
            using var db = Raw();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM unheard_answers";
            return (long)cmd.ExecuteScalar()!;
        }

        public void Dispose()
        {
            _dirTemp.Dispose();
        }
    }

    /// <summary>A connection whose peer is gone by the time a reply is written.</summary>
    private sealed class BrokenPipe : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("broken pipe");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("broken pipe");
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("broken pipe");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("broken pipe");
    }

    private static async Task WaitOnADyingConnectionAsync(Rig rig, object args)
    {
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new BrokenPipe(), new UTF8Encoding(false)) { AutoFlush = true });
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        node[ProcessTokens.Param] = ProcessTokens.Issue(rig.Agent.Model.Id);
        await rig.Handler.HandleAsync("surface.waitEvent", client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "surface.waitEvent", node))!, CancellationToken.None);
        Assert.True(client.IsFaulted);
    }

    private static Task<JsonElement> PressAsync(Rig rig, string actionId, object? values = null, string id = "plan", bool change = false) =>
        CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id, actionId, values, change });

    /// <summary>A wait as today's bctl sends it: it acknowledges <paramref name="ack"/> and says it will acknowledge what it gets.</summary>
    private static async Task<JsonElement[]> WaitAsync(Rig rig, string[]? ack = null, int waitMs = 0)
    {
        var reply = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs, ack = ack ?? [] }));
        Assert.True(reply.GetProperty("needsAck").GetBoolean());
        return reply.GetProperty("events").EnumerateArray().ToArray();
    }

    /// <summary>A wait as a bctl from before acknowledgement sends it.</summary>
    private static async Task<JsonElement[]> OldWaitAsync(Rig rig)
    {
        var reply = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan" }));
        Assert.False(reply.TryGetProperty("needsAck", out _));
        return reply.GetProperty("events").EnumerateArray().ToArray();
    }

    private static string IdOf(JsonElement e) => e.GetProperty("eventId").GetString()!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Answer_WhoseReplyWasLost_IsGivenToTheNextWait_ThenNeverAgain(bool acknowledges)
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var lost = acknowledges
            ? WaitOnADyingConnectionAsync(rig, new { surfaceId = "plan", waitMs = 60_000, ack = Array.Empty<string>() })
            : WaitOnADyingConnectionAsync(rig, new { surfaceId = "plan", waitMs = 60_000 });
        Result(await PressAsync(rig, "reject", new { comment = "split it" }));
        await lost.WaitAsync(Bound);

        if (acknowledges)
        {
            var e = Assert.Single(await WaitAsync(rig));
            Assert.Equal("split it", e.GetProperty("values").GetProperty("comment").GetString());
            Assert.Equal(IdOf(e), IdOf(Assert.Single(await WaitAsync(rig)))); // not acknowledged: the same one again
            Result(await CallAsync(rig, rig.Cli, "surface.ack", new { ids = new[] { IdOf(e) } }));
            Assert.Empty(await WaitAsync(rig));
        }
        else
        {
            var e = Assert.Single(await OldWaitAsync(rig));
            Assert.Equal("split it", e.GetProperty("values").GetProperty("comment").GetString());
            Assert.Empty(await OldWaitAsync(rig)); // a reply that was written is an old client's acknowledgement
        }
        Assert.Equal(0, file.Rows());
        // And it stays gone after a restart.
        Assert.Empty(await WaitAsync(file.Rig()));
    }

    [Fact]
    public async Task Answers_KeepTheirOrder_AndAcknowledgingOneLeavesTheOther()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await PressAsync(rig, "reject"));
        Result(await PressAsync(rig, "approve", change: true));
        var both = await WaitAsync(rig);
        Assert.Equal(["reject", "approve"], both.Select(e => e.GetProperty("actionId").GetString()!));

        var after = file.Rig();
        Assert.Equal(both.Select(IdOf), (await WaitAsync(after)).Select(IdOf));
        Assert.Equal(IdOf(both[1]), IdOf(Assert.Single(await WaitAsync(after, ack: [IdOf(both[0])]))));
        Assert.Empty(await WaitAsync(after, ack: [IdOf(both[1])]));
    }

    [Fact]
    public async Task AWaitThatComesBackAfterTheAnswer_DoesNotAskTheQuestionAgain()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var lost = WaitOnADyingConnectionAsync(rig, new { surfaceId = "plan", waitMs = 60_000, ack = Array.Empty<string>() });
        Result(await PressAsync(rig, "approve"));
        await lost.WaitAsync(Bound);

        Assert.Single(await WaitAsync(rig, waitMs: 60_000));
        Assert.Equal(SurfaceReview.Submitted, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
        Assert.Equal(Post.Answered, Assert.Single(rig.Handler.Delivery.Posts.List()).State);
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(DateTime.UtcNow)?.State);
    }

    [Fact]
    public async Task AnAnswerRecordedButNotYetAnnounced_WhenTheDaemonDies_ReachesTheNextWait()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var posts = rig.Handler.Delivery.Posts;
        var open = posts.OpenIn("p-agent", "plan")!;
        // The record step alone: the daemon dies before it queues the act or wakes anyone.
        var act = new SurfaceEvent("e-recorded", "plan", "action", "approve", null, DateTime.UtcNow);
        Assert.Equal(UnheardAnswers.AddResult.Added,
            posts.SaveAnswer("p-agent", act, open.Id, new PostAnswer("approve", [], null, null, "event", default), _ => true, out _));
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));

        var next = file.Rig();
        Assert.Equal(Post.Answered, next.Handler.Delivery.Posts.Get(open.Id)!.State);
        Assert.Equal("e-recorded", IdOf(Assert.Single(await WaitAsync(next, waitMs: 60_000))));
        Assert.Empty(await WaitAsync(next, ack: ["e-recorded"]));
    }

    [Fact]
    public async Task AnAnswerToAQuestionThatWasRedrawnSince_IsRefused_AndNothingHearsIt()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var delivery = rig.Handler.Delivery;
        var asked = delivery.Posts.OpenIn("p-agent", "plan")!;
        delivery.Posts.Update(asked.Id, p => p with { Title = "Another plan" });

        var (result, _) = delivery.Deliver("p-agent", "plan", "approve", null, postId: asked.Id, asked: asked);

        Assert.Equal(AnswerDelivery.Result.Changed, result);
        Assert.Null(delivery.Posts.Get(asked.Id)!.Answer);
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));
        Assert.Empty(delivery.Posts.Answers.Read("p-agent")!);
    }

    [Fact]
    public async Task APressOnASurfaceThatWasRedrawnSince_IsRefused_WhetherOrNotItHadAPost()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        var delivery = rig.Handler.Delivery;
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var shown = rig.Handler.Store.Get("p-agent", "plan")!;
        rig.Handler.Store.Put(shown with { Title = "Another plan" });
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });

        var (result, _) = delivery.Deliver("p-agent", "plan", "approve", null, shown: shown);

        Assert.Equal(AnswerDelivery.Result.Changed, result);
        Assert.Null(delivery.Posts.OpenIn("p-agent", "plan")!.Answer);
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));
    }

    [Fact]
    public async Task ASurfaceDrawnInPlaceOfTheOneAnswered_StillWaits()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        var delivery = rig.Handler.Delivery;
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var asked = delivery.Posts.OpenIn("p-agent", "plan")!;
        var changed = rig.Handler.Store.Changed;
        rig.Handler.Store.Changed = null; // stored, and its post not refreshed yet
        rig.Handler.Store.Put(rig.Handler.Store.Get("p-agent", "plan")! with { Title = "Another plan" });
        rig.Handler.Store.Changed = changed;

        var (result, recorded) = delivery.Deliver("p-agent", "plan", "approve", null, postId: asked.Id, asked: asked);

        Assert.Equal((AnswerDelivery.Result.Delivered, asked.Title), (result, recorded!.Title));
        Assert.Equal(SurfaceReview.Pending, rig.Handler.Store.Get("p-agent", "plan")!.Review!.State);
    }

    [Fact]
    public async Task ASurfaceMovedElsewhereMeanwhile_TakesItsAnswer()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        var delivery = rig.Handler.Delivery;
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var asked = delivery.Posts.OpenIn("p-agent", "plan")!;
        var up = rig.Handler.Store.Get("p-agent", "plan")!;
        rig.Handler.Store.Put(up with { Placement = up.Placement == "panel" ? "inline" : "panel" });
        Assert.NotEqual(asked.Surface!.Placement, delivery.Posts.OpenIn("p-agent", "plan")!.Surface!.Placement);

        var (result, _) = delivery.Deliver("p-agent", "plan", "approve", null, postId: asked.Id, asked: asked);

        Assert.Equal(AnswerDelivery.Result.Delivered, result);
    }

    [Fact]
    public async Task OfTwoQuestionsInOneThread_TheOneAnsweredIsRecorded()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var delivery = rig.Handler.Delivery;
        var older = delivery.Posts.OpenIn("p-agent", "plan")!;
        var (newer, _) = delivery.Posts.Add(older with { Id = "", Key = null, Title = "Another plan" });

        var (result, _) = delivery.Deliver("p-agent", "plan", "approve", null, postId: older.Id, asked: older);

        Assert.Equal(AnswerDelivery.Result.Delivered, result);
        Assert.NotNull(delivery.Posts.Get(older.Id)!.Answer);
        Assert.Null(delivery.Posts.Get(newer.Id)!.Answer);
    }

    [Fact]
    public async Task AnAnswerThatCannotBeSaved_IsRefused_AndNothingHearsIt()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var posts = rig.Handler.Delivery.Posts;
        posts.Answers.Fault = _ => throw new IOException("disk full");
        Assert.Equal("not-saved", Reason(await PressAsync(rig, "approve")));
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));
        Assert.NotNull(posts.OpenIn("p-agent", "plan"));

        posts.Answers.Fault = null;
        Result(await PressAsync(rig, "approve"));
        Assert.Single(await WaitAsync(rig));
    }

    [Fact]
    public async Task AnAcknowledgementThatCannotBeSaved_StillStopsTheAnswer_AndIsFinishedLater()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await PressAsync(rig, "approve"));
        var id = IdOf(Assert.Single(await WaitAsync(rig)));
        var answers = rig.Handler.Delivery.Posts.Answers;
        answers.Fault = _ => throw new IOException("disk full");
        Assert.Empty(await WaitAsync(rig, ack: [id]));
        Assert.Equal(1, file.Rows());
        answers.Fault = null;
        Assert.Empty(await WaitAsync(rig));
        Assert.Equal(0, file.Rows());
    }

    [Fact]
    public void TheStore_RefusesWhatDoesNotFit_AndMakesRoomOnlyFromTerminalsThatEnded()
    {
        using var file = new PostsFile();
        _ = file.Open();
        var answers = new UnheardAnswers(file.Raw, maxRows: 2);
        static SurfaceEvent Act(string id) => new(id, "q", "action", "yes", null, DateTime.UnixEpoch);
        bool Live(string pid) => pid != "ended";
        Assert.Equal(UnheardAnswers.AddResult.Added, answers.Add("live", Act("e-1"), Live));
        Assert.Equal(UnheardAnswers.AddResult.Added, answers.Add("ended", Act("e-2"), Live));
        Assert.Equal(UnheardAnswers.AddResult.Added, answers.Add("other", Act("e-3"), Live));
        Assert.Empty(answers.Read("ended")!);
        Assert.Equal(UnheardAnswers.AddResult.Full, answers.Add("other", Act("e-4"), Live));
        Assert.Equal("e-1", Assert.Single(answers.Read("live")!).EventId);
        Assert.Equal("e-3", Assert.Single(answers.Read("other")!).EventId);
    }

    [Fact]
    public async Task AMaskedField_ReachesTheWaiter_AndNeverTheFile()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", new
        {
            id = "plan", kind = "form", title = "Sign in",
            data = new { fields = new object[] { new { name = "user" }, new { name = "pin", type = "password" } } },
            actions = new[] { new { id = "ok", label = "OK" } },
        });
        await CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        Result(await PressAsync(rig, "ok", new { user = "sam", pin = "zq-9931-zq" }));
        Assert.Equal("zq-9931-zq", Assert.Single(await WaitAsync(rig)).GetProperty("values").GetProperty("pin").GetString());

        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(file.Db)!, "posts.db*"))
        {
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(s, Encoding.Latin1);
            Assert.DoesNotContain("zq-9931-zq", await r.ReadToEndAsync());
        }
        var e = Assert.Single(await WaitAsync(file.Rig()));
        Assert.Equal("sam", e.GetProperty("values").GetProperty("user").GetString());
        Assert.Equal(JsonValueKind.Null, e.GetProperty("values").GetProperty("pin").ValueKind);
        Assert.Equal("pin", Assert.Single(e.GetProperty("withheld").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task ALiveUpgrade_WhileWaiting_CarriesTheAnswer_AndNotOneAcknowledgedMeanwhile()
    {
        using var file = new PostsFile();
        var donor = file.Rig();
        await CallAsync(donor, donor.Cli, "surface.post", Approval());
        await CallAsync(donor, donor.Cli, "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 });
        var successor = file.Rig(); // it has read the file before the answers are given
        Result(await PressAsync(donor, "reject"));
        await CallAsync(donor, donor.Cli, "surface.post", Approval()); // shown again, so it takes another answer
        Result(await PressAsync(donor, "approve"));
        var handed = donor.Handler.Store.ExportOwner("p-agent")!;
        var given = await WaitAsync(donor);
        Assert.Single(await WaitAsync(donor, ack: [IdOf(given[0])]));

        Assert.NotNull(successor.Handler.Delivery.Posts.OpenIn("p-agent", "plan"));
        successor.Handler.Delivery.Posts.Reload();
        successor.Handler.Store.ImportOwner(handed);
        Assert.Null(successor.Handler.Delivery.Posts.OpenIn("p-agent", "plan"));
        Assert.Equal(IdOf(given[1]), IdOf(Assert.Single(await WaitAsync(successor))));
        Assert.Empty(await WaitAsync(successor, ack: [IdOf(given[1])]));
    }

    [Fact]
    public async Task AHandoverFromADaemonWithoutTheTable_IsAllThereIs()
    {
        using var file = new PostsFile();
        var first = file.Rig();
        await CallAsync(first, first.Cli, "surface.post", Approval());
        Result(await PressAsync(first, "reject")); // left on disk by a rollback; the older daemon delivered its copy
        var old = NewRig();
        await CallAsync(old, old.Cli, "surface.post", Approval());
        Result(await PressAsync(old, "approve"));

        var successor = file.Rig();
        successor.Handler.Store.ForgetSaved(["p-agent"]);
        successor.Handler.Store.ImportOwner(old.Handler.Store.ExportOwner("p-agent")!);
        Assert.Equal("approve", Assert.Single(await OldWaitAsync(successor)).GetProperty("actionId").GetString());
        Assert.Empty(await OldWaitAsync(successor));
    }

    [Fact]
    public async Task APartOfAnUpload_IsNeverWritten_ButIsGivenAgainUntilAcknowledged()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", new { id = "plan", kind = "frame", data = new { html = "<p>draw</p>" } });
        Result(await CallAsync(rig, rig.Gui, "surface.action",
            new { ownerProcessId = "p-agent", id = "plan", actionId = "upload", values = new { part = 0 }, partial = true }));
        Assert.Equal(0, file.Rows());
        var id = IdOf(Assert.Single(await WaitAsync(rig)));
        Assert.Equal(id, IdOf(Assert.Single(await WaitAsync(rig))));
        Assert.Empty(await WaitAsync(rig, ack: [id]));
    }

    [Fact]
    public async Task ADismissal_IsKeptUntilItIsHeard()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "plan", by = "user" }));
        Assert.Equal("dismissed", Assert.Single(await WaitAsync(file.Rig())).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Ack_IsTheOwnersOwn_AndBounded()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await PressAsync(rig, "approve"));
        var id = IdOf(Assert.Single(await WaitAsync(rig)));
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.ack", new { @as = "p-agent", ids = new[] { id } })));
        Assert.Equal("bad-ack", Reason(await CallAsync(rig, rig.Cli, "surface.ack", new { ids = Enumerable.Repeat("e", 65).ToArray() })));
        Assert.Equal("bad-ack", Reason(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { ack = "e" })));
        Assert.Single(await WaitAsync(rig));
        Assert.True(DispatchOrdering.HasPolicy("surface.ack"));
    }

    [Fact]
    public void TheTable_IsAdditive_SoAnOlderDaemonOpensTheFile()
    {
        using var file = new PostsFile();
        _ = file.Open();
        using var db = file.Raw();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal(1L, cmd.ExecuteScalar()); // an older daemon refuses a higher one and runs in memory
    }

    // ---- a page nobody waits on: the press is kept with it ------------------------------------------------

    private static string? ChosenOn(Rig rig) => rig.Handler.Store.Get("p-agent", "plan")?.Chosen?.ActionId;

    [Fact]
    public async Task APress_IsKeptOnTheSurface_AndTellsTheAgentOnce()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());

        Result(await PressAsync(rig, "approve"));
        Assert.Equal("answer-given", Reason(await PressAsync(rig, "approve")));
        Assert.Equal("answer-given", Reason(await PressAsync(rig, "reject")));

        Assert.Equal("approve", ChosenOn(rig));
        Assert.Equal("approve", Assert.Single(await WaitAsync(rig)).GetProperty("actionId").GetString());
    }

    [Fact]
    public async Task AChangeOfMind_TellsTheAgentOnce_AndNeedsAnAnswerToChange()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Task<JsonElement> Change(string actionId) =>
            CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId, change = true });

        Assert.Equal("superseded", Reason(await Change("reject")));
        Result(await PressAsync(rig, "approve"));
        Assert.Equal("answer-given", Reason(await Change("approve")));
        Result(await Change("reject"));

        Assert.Equal("reject", ChosenOn(rig));
        Assert.Equal(["approve", "reject"], (await WaitAsync(rig)).Select(e => e.GetProperty("actionId").GetString()));
    }

    [Fact]
    public async Task ThePress_StaysOverARedraw_AndGoesWithANewQuestion_OrOnceItWasHeard()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await PressAsync(rig, "approve"));

        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Equal("approve", ChosenOn(rig));

        // Heard, then posted again: the agent's reply to it, so it can be pressed again.
        await WaitAsync(rig, ack: [IdOf(Assert.Single(await WaitAsync(rig)))]);
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Null(ChosenOn(rig));

        Result(await PressAsync(rig, "approve"));
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "plan", title = "Another plan" }));
        Assert.Null(ChosenOn(rig));
        Result(await PressAsync(rig, "reject"));
    }

    [Fact]
    public async Task OnceHeard_ThePressStaysOverAnUpdateThatAsksTheSame_AndCanBeSentAgainOnPurpose()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await PressAsync(rig, "approve"));
        await WaitAsync(rig, ack: [IdOf(Assert.Single(await WaitAsync(rig)))]);

        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "plan", state = "stale" }));
        Assert.Equal("approve", ChosenOn(rig));
        Assert.Equal("answer-given", Reason(await PressAsync(rig, "approve")));
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve", change = true }));
        Assert.Equal("approve", Assert.Single(await WaitAsync(rig)).GetProperty("actionId").GetString());
    }

    [Fact]
    public async Task OnceHeard_ThePressStaysOverTheSamePageSentAgain_AndGoesWithAnotherPage()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", carrier = "mcp", id = "plan", kind = "frame", data = new { html = "<p>The plan</p>", step = 1 },
            actions = new[] { new { id = "approve", label = "Approve" } },
        }));
        Result(await PressAsync(rig, "approve"));
        await WaitAsync(rig, ack: [IdOf(Assert.Single(await WaitAsync(rig)))]);
        Task<JsonElement> Page(string html) =>
            CallAsync(rig, rig.Cli, "surface.update", new { id = "plan", keepData = true, data = new { html } });

        // Kept values are written anew, in another order: what the page says is the same.
        Result(await Page("<p>The plan</p>"));
        Assert.Equal("approve", ChosenOn(rig));
        Result(await Page("<p>Another plan</p>"));
        Assert.Null(ChosenOn(rig));
    }

    [Fact]
    public async Task APressThatIsJustBeingSaved_StaysOverARedraw_AndOverAWaitThatBegins()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var store = rig.Handler.Store;
        var shown = store.Get("p-agent", "plan")!;

        store.Raise("p-agent", "plan", "action", "approve", null, liveOwner: true, save: e =>
        {
            store.Change("p-agent", "plan", r => r with { Chosen = new SurfaceChoice("approve", e.At, e.EventId) });
            store.Put(shown with { Chosen = null });
            store.Asks("p-agent", "plan", () => new SurfaceReview(SurfaceReview.Pending, e.At, null, null));
            return BeagleTerm.SessionServer.Posts.UnheardAnswers.AddResult.Added;
        });

        Assert.Equal("approve", ChosenOn(rig));
        Assert.Null(store.Get("p-agent", "plan")!.Review);
    }

    [Fact]
    public async Task APressOnAPageThatTookTheIdOfAnAnsweredQuestion_IsMailedAsThePages()
    {
        using var file = new PostsFile();
        var rig = file.Rig();
        var mailed = new List<BeagleTerm.SessionServer.Posts.Post?>();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await WaitAsync(rig, waitMs: 1);
        Result(await PressAsync(rig, "approve"));
        await WaitAsync(rig, ack: [IdOf(Assert.Single(await WaitAsync(rig)))]);
        rig.Handler.Delivery.Mail = (_, _, post) => mailed.Add(post);

        await CallAsync(rig, rig.Cli, "surface.post", new { id = "plan", kind = "markdown", title = "Pictures", data = new { markdown = "Two" },
            actions = new[] { new { id = "ship", label = "Looks good" } } });
        Result(await PressAsync(rig, "ship"));
        Assert.Null(Assert.Single(mailed));
    }
}
