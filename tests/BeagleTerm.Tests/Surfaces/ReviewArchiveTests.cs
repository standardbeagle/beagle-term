using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Surfaces;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// <see cref="ReviewArchive"/>: closed review panels kept daemon-side. What is filed comes back after
/// the daemon is gone (a reopen of the same file), the bounds hold by evicting the oldest and SAY so,
/// a shared page is stored once, and a file that cannot be written loses nothing silently.
/// </summary>
public sealed class ReviewArchiveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-review-archive-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "reviews.db");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static ReviewEntry Entry(string title, object? data = null, string outcome = "submitted", object? values = null) => new(
        ReviewArchive.NewId(), "plan", "p-agent", "claude", "%1", "markdown", title, outcome,
        outcome == "submitted" ? "approve" : null, outcome == "submitted" ? "Approve" : null,
        values is null ? null : JsonSerializer.SerializeToElement(values),
        JsonSerializer.SerializeToElement(data ?? new { markdown = "# " + title }),
        "/src/app", new RepoIdentity(RepoIdentityStates.Repo, "/src/app", "/src/app", "main", OriginUrl: "github.com/acme/app"),
        DateTime.UtcNow.AddMinutes(-3), DateTime.UtcNow);

    [Fact]
    public void Add_IsReadBack_AfterTheArchiveIsReopened()
    {
        var first = new ReviewArchive(DbPath);
        Assert.True(first.IsPersistent);
        var filed = first.Add(Entry("Ship it?", values: new { comment = "yes, after the tests" }));
        Assert.True(filed.Saved);

        var reopened = new ReviewArchive(DbPath);   // what a restarted daemon does
        var back = Assert.Single(reopened.List());
        Assert.Equal(filed.ArchiveId, back.ArchiveId);
        Assert.Equal("Ship it?", back.Title);
        Assert.Equal("submitted", back.Outcome);
        Assert.Equal("Approve", back.ActionLabel);
        Assert.Equal("yes, after the tests", back.Values!.Value.GetProperty("comment").GetString());
        Assert.Equal("github.com/acme/app", back.Repo!.OriginUrl);
        Assert.Equal("/src/app", back.Cwd);
    }

    [Fact]
    public void List_IsNewestFirst()
    {
        var archive = new ReviewArchive(DbPath);
        archive.Add(Entry("one"));
        archive.Add(Entry("two"));
        archive.Add(Entry("three"));
        Assert.Equal(["three", "two", "one"], archive.List().Select(e => e.Title));
        Assert.Equal(["three", "two", "one"], new ReviewArchive(DbPath).List().Select(e => e.Title));
    }

    [Fact]
    public void OverTheCount_TheOldestGo_AndTheEvictionIsAnnounced()
    {
        var archive = new ReviewArchive(DbPath, maxEntries: 3);
        var announced = new List<string>();
        archive.Evicted = (ids, reason) => { Assert.Equal("over-cap", reason); announced.AddRange(ids); };
        var oldest = archive.Add(Entry("1"));
        archive.Add(Entry("2"));
        archive.Add(Entry("3"));
        archive.Add(Entry("4"));

        Assert.Equal(3, archive.Count);
        Assert.Equal([oldest.ArchiveId], announced);
        Assert.Null(archive.Get(oldest.ArchiveId));
        // And off the disk, not just out of memory.
        Assert.Equal(["4", "3", "2"], new ReviewArchive(DbPath, maxEntries: 3).List().Select(e => e.Title));
    }

    [Fact]
    public void OverTheBytes_TheOldestGo_NeverTheOneBeingAdded()
    {
        var archive = new ReviewArchive(DbPath, maxBytes: 64 * 1024);
        var big = new string('x', 30 * 1024);
        var first = archive.Add(Entry("a", new { markdown = big }));
        archive.Add(Entry("b", new { markdown = big }));
        var third = archive.Add(Entry("c", new { markdown = big }));

        Assert.True(archive.TotalBytes <= 64 * 1024);
        Assert.Null(archive.Get(first.ArchiveId));
        Assert.NotNull(archive.Get(third.ArchiveId));

        // One entry larger than the whole budget is still filed: dropping the answer just made is the
        // silent loss the archive exists to prevent; everything older goes instead.
        var huge = archive.Add(Entry("huge", new { markdown = new string('y', 80 * 1024) }));
        Assert.Equal(huge.ArchiveId, Assert.Single(archive.List()).ArchiveId);
    }

    [Fact]
    public void APage_SharedByManyRounds_IsStoredOnce_AndPutBackOnGet()
    {
        var archive = new ReviewArchive(DbPath, maxBytes: 256 * 1024);
        var page = "<html>" + new string('p', 100 * 1024) + "</html>";
        var round1 = archive.Add(Entry("round 1", new { html = page, app = "beagle-interview/1", round = 1 }));
        var round2 = archive.Add(Entry("round 2", new { html = page, app = "beagle-interview/1", round = 2 }));

        // Two 100 KB pages would not fit a 256 KB budget beside their entries twice over; once, they do.
        Assert.Equal(2, archive.Count);
        Assert.False(round1.Data.TryGetProperty("html", out _));   // stored without its page
        Assert.Equal(page, new ReviewArchive(DbPath).Get(round2.ArchiveId)!.Data.GetProperty("html").GetString());
        Assert.Equal(page, archive.Get(round1.ArchiveId)!.Data.GetProperty("html").GetString());
    }

    [Fact]
    public void AFileThatCannotBeOpened_KeepsReviewsInMemory_AndSaysSo()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(DbPath, "this is not a sqlite database, and it must be left as it is");
        var archive = new ReviewArchive(DbPath);

        Assert.False(archive.IsPersistent);
        var filed = archive.Add(Entry("kept anyway"));
        Assert.False(filed.Saved);
        Assert.Equal("kept anyway", Assert.Single(archive.List()).Title);
        Assert.Equal("this is not a sqlite database, and it must be left as it is", File.ReadAllText(DbPath));
    }

    [Fact]
    public void NoPath_IsMemoryOnly()
    {
        var archive = new ReviewArchive(null);
        Assert.False(archive.IsPersistent);
        Assert.False(archive.Add(Entry("x")).Saved);
        Assert.Equal(1, archive.Count);
    }
}
