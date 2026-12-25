using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>An answered page closes itself, and nothing else does (models/checked/answered-page-closes.kdl).</summary>
public class AnsweredPageTests
{
    private const string Owner = "p-agent";
    private static readonly TimeSpan Soon = SurfaceRecord.AnsweredFor + TimeSpan.FromSeconds(1);

    private sealed class Rig
    {
        public DateTime Now = DateTime.UtcNow;
        public readonly List<string> Removed = [];
        public SurfaceStore Store { get; }
        public AnswerDelivery Delivery { get; }

        public Rig()
        {
            Store = new SurfaceStore(() => Now) { Removed = (_, id, reason) => Removed.Add($"{id}:{reason}") };
            Delivery = new AnswerDelivery(Store, new PostStore(null)) { IsLive = _ => true };
        }

        public SurfaceRecord Post(string text = "Ship it?", string? keep = null, bool published = false, string placement = "panel")
        {
            var data = JsonSerializer.SerializeToElement(new { markdown = text });
            return Put(new SurfaceRecord("page", Owner, new SurfaceEmitter(Owner, "claude", null), "rpc", "markdown", "Plan", placement, data,
                [new SurfaceAction("yes", "Yes", null, new SurfaceEffect("event", null, null), null)], "fresh", Store.NextSeq(), Now, 10,
                Published: published, Keep: keep));
        }

        public SurfaceRecord Interview(string status) => Put(new SurfaceRecord("page", Owner, new SurfaceEmitter(Owner, "claude", null), "rpc", "frame",
            "Questions", "panel", JsonSerializer.SerializeToElement(new { html = "<p></p>", app = SurfaceRecord.InterviewApp, status }), [], "fresh",
            Store.NextSeq(), Now, 10));

        private SurfaceRecord Put(SurfaceRecord r)
        {
            var (result, stored) = Store.PutAndGet(r);
            Assert.Equal(SurfaceStore.PutResult.Ok, result);
            return stored;
        }

        public void Ask()
        {
            Store.Asks(Owner, "page", () => new SurfaceReview(SurfaceReview.Pending, Now, null, null));
            Assert.NotNull(Delivery.Opened(Store.Get(Owner, "page")!, null, null, null));
        }

        public void Press(bool change = false) => Assert.Equal(AnswerDelivery.Result.Delivered,
            Delivery.Deliver(Owner, "page", "yes", JsonSerializer.SerializeToElement(new { comment = "go" }), shown: Store.Get(Owner, "page"), change: change).Result);

        public bool Up => Store.Get(Owner, "page") is not null;

        public int CloseAfter(TimeSpan time)
        {
            Now += time;
            return Delivery.CloseAnswered();
        }
    }

    [Fact]
    public void AnAnsweredQuestion_ClosesItself_AndItsAnswerStaysReadable()
    {
        var rig = new Rig();
        rig.Post();
        rig.Ask();
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromDays(3))); // nobody answered: it stays
        rig.Press();
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromMinutes(1)));
        Assert.Equal(1, rig.CloseAfter(Soon));
        Assert.Equal(["page:answered"], rig.Removed);
        var post = Assert.Single(rig.Delivery.Posts.List());
        Assert.Equal((Post.Answered, "yes"), (post.State, post.Answer!.ActionId));
        Assert.Equal(1, rig.Store.EventCount(Owner)); // and its terminal can still hear it
    }

    [Fact]
    public void APressNobodyWaitedFor_IsFiledWhenThePageCloses()
    {
        var rig = new Rig();
        rig.Post();
        rig.Press();
        Assert.Empty(rig.Delivery.Posts.List());
        Assert.Equal(1, rig.CloseAfter(Soon));
        var post = Assert.Single(rig.Delivery.Posts.List());
        Assert.Equal((Post.Answered, "Yes", "go"), (post.State, post.Answer!.Label, post.Answer.Values!.Value.GetProperty("comment").GetString()));
        Assert.NotNull(post.Resolved);
    }

    [Fact]
    public void AQuestionPostedJustBeforeItCloses_Stays()
    {
        var rig = new Rig();
        rig.Post();
        rig.Press();
        rig.Now += Soon;
        var due = Assert.Single(rig.Store.AnsweredDue());
        rig.Post("And the second part?");
        Assert.False(rig.Store.CloseAnswered(due, () => { }));
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromDays(1)));
        Assert.True(rig.Up);
    }

    [Fact]
    public void AWaitOnItAgain_AsksAnew_AndItStays()
    {
        var rig = new Rig();
        rig.Post();
        rig.Ask();
        rig.Press();
        rig.Store.Drain(Owner, "page");
        rig.Ask();
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromDays(1)));
        Assert.True(rig.Up);
    }

    [Theory]
    [InlineData("You asked to compare it tomorrow", false)]
    [InlineData(null, true)]
    public void OnlyAKeptPageOrAWidget_StaysAfterItsAnswer(string? keep, bool published)
    {
        var rig = new Rig();
        rig.Post(keep: keep, published: published);
        rig.Press();
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromDays(3)));
        Assert.True(rig.Up);
    }

    [Fact]
    public void AReasonGivenAfterTheAnswer_KeepsThePageAndItsAnswer()
    {
        var rig = new Rig();
        rig.Post();
        rig.Ask();
        rig.Press();
        var up = rig.Store.Get(Owner, "page")!;
        var kept = rig.Store.PutAndGet(up with { Review = null, Chosen = null, AnsweredAt = null, Keep = "For tomorrow", Seq = rig.Store.NextSeq() }, update: true).Stored;
        Assert.Equal((SurfaceReview.Submitted, "yes"), (kept.Review!.State, kept.Chosen!.ActionId));
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromDays(3)));
        Assert.True(rig.Up);
    }

    [Fact]
    public void AClosedPage_IsKnownUntilItIsPostedAgain()
    {
        var rig = new Rig();
        rig.Post();
        rig.Press();
        Assert.False(rig.Store.ClosedAnswered(Owner, "page"));
        rig.CloseAfter(Soon);
        Assert.True(rig.Store.ClosedAnswered(Owner, "page"));
        rig.Post("And now?");
        Assert.False(rig.Store.ClosedAnswered(Owner, "page"));
    }

    [Fact]
    public void APress_IsFiledOnce_WhenItsTerminalEndsFirst()
    {
        var rig = new Rig();
        rig.Post(placement: "pinned"); // it stays up, and closes later
        rig.Press();
        rig.Now += Soon;
        var due = Assert.Single(rig.Store.AnsweredDue());
        rig.Delivery.FileAnswers(Owner);
        Assert.False(rig.Store.CloseAnswered(due, () => Assert.Fail("filed twice")));
        rig.Store.OwnerGone(Owner);
        Assert.Equal(1, rig.Delivery.CloseAnswered());
        Assert.Equal("yes", Assert.Single(rig.Delivery.Posts.List()).Answer!.ActionId);
    }

    [Fact]
    public void APinnedPage_WhoseTerminalHasEnded_StillCloses()
    {
        var rig = new Rig();
        rig.Post(placement: "pinned");
        rig.Press();
        rig.Store.OwnerGone(Owner);
        Assert.True(rig.Up);
        Assert.Equal(1, rig.CloseAfter(Soon));
        Assert.False(rig.Up);
    }

    [Theory]
    [InlineData("thinking", true)]
    [InlineData("done", true)]
    [InlineData("asking", false)]
    [InlineData("summary", false)]
    public void AnInterview_ClosesAnHourAfterItAskedLast(string status, bool closes)
    {
        var rig = new Rig();
        rig.Interview(status);
        Assert.Equal(0, rig.CloseAfter(TimeSpan.FromMinutes(50)));
        Assert.Equal(closes ? 1 : 0, rig.CloseAfter(TimeSpan.FromMinutes(11)));
        Assert.Equal(!closes, rig.Up);
    }

    [Fact]
    public void AnAnsweredPageOfAnOlderServer_ClosesAfterTheUpgrade()
    {
        var old = new Rig();
        old.Post();
        old.Press();
        var handed = old.Store.ExportOwner(Owner)!;
        var rig = new Rig();
        rig.Store.ImportOwner(handed with { Records = [.. handed.Records.Select(r => r with { AnsweredAt = null })] });
        Assert.True(rig.Up);
        Assert.Equal(1, rig.CloseAfter(Soon));
    }
}
