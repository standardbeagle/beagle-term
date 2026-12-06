using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The stores a <see cref="PostStore"/> replaced, read once to carry what they hold into <c>posts.db</c>: each
/// project's notices (<c>notices.db</c>) and the archive of closed review panels (<c>reviews.db</c>).
/// <see cref="ProjectOf"/> files a review under the project its terminal was in (a cwd and its repository).
/// </summary>
internal sealed record PostLegacySources(string? NoticesDb, string? ReviewsDb, Func<string?, RepoIdentity?, (string Key, string Name)> ProjectOf);

/// <summary>One closed review as <c>reviews.db</c> stored it (the archive's own record, kept to read it back).</summary>
internal sealed record LegacyReview(
    string ArchiveId, string SurfaceId, string OwnerProcessId, string EmitterName, string? PaneId, string Kind,
    string? Title, string Outcome, string? ActionId, string? ActionLabel, JsonElement? Values, JsonElement Data,
    string? Cwd, RepoIdentity? Repo, DateTime AskedAt, DateTime ClosedAt);

/// <summary>
/// Reads the legacy stores, never writing to them: opened read-only, so the files are left exactly as they were —
/// a copy is made, nothing is moved — and a daemon of an older build still finds its data where it left it.
/// </summary>
internal static class PostImport
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal const int LegacySchemaVersion = 1;

    private static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout = 5000";
        cmd.ExecuteNonQuery();
        return db;
    }

    private static int SchemaOf(SqliteConnection db)
    {
        using var v = db.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(v.ExecuteScalar());
    }

    private static bool HasTable(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", table);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Every notice <c>notices.db</c> holds, as posts (a notice row is a post's JSON with fewer parts). Throws when
    /// the file exists and cannot be read — an import must not proceed on a partial read. No file: none.
    /// </summary>
    internal static List<Post> ReadNotices(string? path)
    {
        if (path is null || !File.Exists(path)) return [];
        using var db = OpenReadOnly(path);
        if (SchemaOf(db) > LegacySchemaVersion) throw new InvalidOperationException($"notices.db is schema {SchemaOf(db)}");
        if (!HasTable(db, "notices")) return [];
        using var read = db.CreateCommand();
        read.CommandText = "SELECT notice_json FROM notices ORDER BY seq";
        using var r = read.ExecuteReader();
        var list = new List<Post>();
        while (r.Read())
        {
            Post? p;
            try { p = JsonSerializer.Deserialize<Post>(r.GetString(0), Json); }
            catch (JsonException ex)
            {
                ServerLog.Log($"post import: skipped an unreadable notice row ({ex.Message})");
                continue;
            }
            if (p is null || string.IsNullOrEmpty(p.Id)) continue;
            list.Add(PostStore.Normalize(p));
        }
        return list;
    }

    /// <summary>Every closed review <c>reviews.db</c> holds, with the distinct pages they refer to by hash.</summary>
    internal static (List<LegacyReview> Reviews, Dictionary<string, string> PageOf, Dictionary<string, string> Pages) ReadReviews(string? path)
    {
        var reviews = new List<LegacyReview>();
        var pageOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var pages = new Dictionary<string, string>(StringComparer.Ordinal);
        if (path is null || !File.Exists(path)) return (reviews, pageOf, pages);
        using var db = OpenReadOnly(path);
        if (SchemaOf(db) > LegacySchemaVersion) throw new InvalidOperationException($"reviews.db is schema {SchemaOf(db)}");
        if (!HasTable(db, "reviews")) return (reviews, pageOf, pages);
        using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT entry_json, page_hash FROM reviews ORDER BY seq";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                LegacyReview? e;
                try { e = JsonSerializer.Deserialize<LegacyReview>(r.GetString(0), Json); }
                catch (JsonException ex)
                {
                    ServerLog.Log($"post import: skipped an unreadable review row ({ex.Message})");
                    continue;
                }
                if (e is null || string.IsNullOrEmpty(e.ArchiveId)) continue;
                reviews.Add(e);
                if (!r.IsDBNull(1)) pageOf[e.ArchiveId] = r.GetString(1);
            }
        }
        if (HasTable(db, "pages"))
        {
            using var p = db.CreateCommand();
            p.CommandText = "SELECT hash, body FROM pages";
            using var pr = p.ExecuteReader();
            while (pr.Read())
            {
                var hash = pr.GetString(0);
                if (pageOf.ContainsValue(hash)) pages[hash] = pr.GetString(1);
            }
        }
        return (reviews, pageOf, pages);
    }

    /// <summary>
    /// A closed review as the post it is now: a surface post in its thread (the surface id), closed the way the
    /// review ended — <c>submitted</c> is <c>answered</c> (with the action and values the user sent), <c>dismissed</c>
    /// and <c>withdrawn</c> stay — read, and resolved with that reason.
    /// </summary>
    internal static Post FromReview(LegacyReview e, string? pageHash, Func<string?, RepoIdentity?, (string Key, string Name)> projectOf)
    {
        var (key, name) = projectOf(e.Cwd, e.Repo);
        var state = e.Outcome switch { "submitted" => Post.Answered, "dismissed" => Post.Dismissed, _ => Post.Withdrawn };
        var answer = state == Post.Answered
            ? new PostAnswer(e.ActionId, [], null, e.Values, "event", e.ClosedAt, e.ActionLabel)
            : null;
        using var noActions = JsonDocument.Parse("[]");
        return new Post(e.ArchiveId, key, name, "action", "info", null, null, e.Title, null, null, [],
            new PostFrom(e.OwnerProcessId, e.EmitterName, null, e.PaneId), e.AskedAt, e.ClosedAt, e.ClosedAt, null,
            Resolved: new PostResolved(state == Post.Answered ? InboxRule.Answered : state, e.ClosedAt),
            Answer: answer,
            Surface: new PostSurface(e.SurfaceId, e.Kind, "panel", e.Data.Clone(), noActions.RootElement.Clone(), pageHash),
            Thread: e.SurfaceId, State: state, Cwd: e.Cwd, Repo: e.Repo, DismissedAt: e.ClosedAt);
    }
}
