using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Proof;
using Xunit;

namespace BeagleTerm.Tests.Proof;

/// <summary>The one notice about a task's proof follows its record.</summary>
public sealed class ProofNoticesTests : IDisposable
{
    private const string Id = "bl_0a1b2c";
    private static readonly DateTime At = new(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly TestTempDir _temp = TestTempDir.Create("proof-notices");
    private readonly ProofStore _store;
    private readonly PostStore _posts = new(null);
    private readonly ProofNotices _notices;

    public ProofNoticesTests() => _notices = new ProofNotices(_store = new ProofStore(Path.Combine(_temp.Path, "proof")), _posts);
    public void Dispose() => _temp.Dispose();

    private ProofRecord Save(Func<ProofRecord, ProofRecord> step)
    {
        var next = step(_store.Get(Id) ?? new ProofRecord(Id, "Faster search", "folder:/app", "app", At) { Asked = [new(ProofKinds.Report, false)], ChangedAt = At });
        _store.Save(next);
        _notices.Sync(Id);
        return next;
    }

    private Post Only => Assert.Single(_posts.List());
    private static ProofPiece Report(string shows) => new(ProofKinds.Report, "report-00000000.html", 5, shows, null, At, 0);

    [Fact]
    public void Missing_proof_is_told_with_the_agents_reason_and_the_same_notice_then_says_what_came()
    {
        Save(r => r);
        Assert.Empty(_posts.List());
        Save(r => ProofRule.Explain(r, new ProofReason(ProofKinds.Report, "the figures are not in yet", At)));
        Save(r => ProofRule.Finish(r, At));
        Assert.Equal(("warning", "Finished, proof missing: Faster search", "- No executive report: the figures are not in yet"), (Only.Severity, Only.Title!, Only.Body!));
        Assert.Equal(Id, Only.Work!.ItemId);

        var first = Only.Id;
        Save(r => ProofRule.Bring(r, Report("twice as fast")));
        Assert.Equal((first, "info", "Finished, with its proof: Faster search"), (Only.Id, Only.Severity, Only.Title!));
        Assert.EndsWith("twice as fast", Only.Body!);
    }

    [Fact]
    public void It_goes_once_the_user_decided_and_comes_back_with_the_next_proof()
    {
        Save(r => ProofRule.Finish(ProofRule.Bring(r, Report("a")), At));
        Save(r => ProofRule.SendBack(r, "say for whom", At)!);
        Assert.NotNull(Only.Resolved);
        Save(r => ProofRule.Finish(ProofRule.Bring(r, Report("b")), At));
        Assert.Null(Only.Resolved);
        Save(r => ProofRule.Accept(r, At)!);
        Assert.NotNull(Only.Resolved);
    }

    [Fact]
    public void A_notice_the_user_has_read_stays_read_while_nothing_new_is_said()
    {
        Save(r => ProofRule.Finish(ProofRule.Bring(r, Report("a")), At));
        _posts.MarkRead([Only.Id], null);
        _notices.Sync(Id);
        _notices.CatchUp(At);
        Assert.NotNull(Only.ReadAt);
    }

    [Fact]
    public void A_notice_that_a_stop_swallowed_is_given_later_but_not_for_old_work()
    {
        _store.Save(ProofRule.Finish(new ProofRecord(Id, "Faster search", "folder:/app", "app", At) { Asked = [new(ProofKinds.Report, false)] }, At));
        _notices.CatchUp(At + ProofNotices.CatchUpFor);
        Assert.Empty(_posts.List());
        _notices.CatchUp(At.AddHours(1));
        Assert.Equal(Id, Only.Work!.ItemId);
    }
}
