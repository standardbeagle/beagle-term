using System.Globalization;
using System.Text.Json;
using BeagleTerm.PowerShell.Git;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The user's unfinished history edits on this host, one draft per worktree and branch (<c>history-drafts.db</c> in
/// the daemon's data directory), so they outlive the window, a lost connection and a restart. A draft changes nothing
/// in a repository.
/// <para>
/// An edit names the version it was made on and is refused when the draft has moved since, so two windows cannot
/// overwrite each other. A write that fails is thrown to the caller, because the edit is then not saved. A database
/// that cannot be opened is left as it is, and drafts live in memory until the daemon ends.
/// </para>
/// </summary>
internal sealed class HistoryDraftStore : IDisposable
{
    internal const int MaxDrafts = 500;
    internal const int MaxVersions = 100;
    /// <summary>Characters, for all files the user wrote as answers in one draft; every preview reads them.</summary>
    internal const int MaxTexts = 4 * 1024 * 1024;
    /// <summary>Remembered answers, for all repositories together.</summary>
    internal const int MaxRemembered = 2000;
    /// <summary>Characters in the texts of all of them.</summary>
    internal const int MaxRememberedText = 16 * 1024 * 1024;
    internal const int MaxProposals = 100;
    private const int SchemaVersion = 1;

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _maxDrafts;
    /// <summary>Holds an in-memory database open; null when there is a file.</summary>
    private readonly SqliteConnection? _memory;

    /// <param name="path">The database; null keeps drafts in memory.</param>
    public HistoryDraftStore(string? path, TimeProvider? time = null, int maxDrafts = MaxDrafts)
    {
        _time = time ?? TimeProvider.System;
        _maxDrafts = maxDrafts;
        if (path is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var db = OpenFile(path);
                Exec(db, "PRAGMA journal_mode = WAL");
                Prepare(db);
                _path = path;
                return;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"history drafts: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                    "keeping drafts in memory for this daemon's life, the file is left as it is");
            }
        }
        _memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        _memory.Open();
        Prepare(_memory);
    }

    public bool IsPersistent => _path is not null;

    public HistoryDraft Get(string root, string? branch)
    {
        lock (_lock) return Use(db => Read(db, null, root, branch));
    }

    /// <summary>
    /// Adds <paramref name="edit"/> after the version on screen; versions that were undone go. Not accepted when the
    /// draft is no longer at <paramref name="version"/>; the answer is then the draft as it is.
    /// </summary>
    public (bool Accepted, HistoryDraft Draft) Edit(string root, string? branch, long version, HistoryVersion edit) =>
        Change(root, branch, version, draft =>
        {
            HistoryVersion[] versions = [.. draft.Versions.Take(draft.At), edit];
            if (versions.Length > MaxVersions) versions = versions[^MaxVersions..];
            while (versions.Length > 1 && Texts(versions).Values.Sum(t => (long)t.Length) > MaxTexts) versions = versions[1..];
            return draft with { At = versions.Length, Versions = versions };
        });

    /// <summary>Goes back or forward to a version; 0 is the branch as it is.</summary>
    public (bool Accepted, HistoryDraft Draft) GoTo(string root, string? branch, long version, int at) =>
        Change(root, branch, version, draft => at < 0 || at > draft.Versions.Count ? null : draft with { At = at });

    /// <summary>
    /// The draft is done with. One that was edited since <paramref name="version"/> stays. The version goes on: were it 0
    /// again, a view of the time before the draft could still save its edit.
    /// </summary>
    public void Forget(string root, string? branch, long version) =>
        Change(root, branch, version, _ => HistoryDraft.None);

    /// <summary>Keeps a proposal for its branch, in place of an earlier one.</summary>
    public void Propose(string root, HistoryProposal proposal)
    {
        lock (_lock) Use(db =>
        {
            using var tx = db.BeginTransaction();
            using (var write = Command(db, tx, "INSERT OR REPLACE INTO proposals(root, branch, id, at, proposal) VALUES ($r, $b, $i, $n, $j)", root, proposal.Branch))
            {
                write.Parameters.AddWithValue("$i", proposal.Summary.Id);
                write.Parameters.AddWithValue("$n", _time.GetUtcNow().ToUnixTimeMilliseconds());
                write.Parameters.AddWithValue("$j", JsonSerializer.Serialize(proposal));
                write.ExecuteNonQuery();
            }
            using var trim = db.CreateCommand();
            trim.Transaction = tx;
            trim.CommandText = "DELETE FROM proposals WHERE rowid IN (SELECT rowid FROM proposals ORDER BY at DESC, rowid DESC LIMIT -1 OFFSET $n)";
            trim.Parameters.AddWithValue("$n", MaxProposals);
            if (trim.ExecuteNonQuery() is > 0 and var gone) ServerLog.Log($"history drafts: too many proposals; forgot the {gone} oldest");
            tx.Commit();
            return true;
        });
    }

    /// <summary>What is proposed for this branch now, or null.</summary>
    public HistoryProposal? Proposal(string root, string? branch) => ReadProposal(root, branch, null);

    /// <summary>The proposal with this name, whatever its branch, while it is there.</summary>
    public HistoryProposal? ProposalById(string root, string id) => ReadProposal(root, null, id);

    /// <summary>
    /// The proposal is decided on and goes. With <paramref name="take"/> it is added to the draft of its branch, after
    /// the version on screen, so one step back is the user's own again. Not accepted when it is not there any more.
    /// </summary>
    public (bool Accepted, HistoryDraft Draft) Settle(string root, string id, bool take)
    {
        lock (_lock)
        {
            if (ProposalById(root, id) is not { } proposal) return (false, HistoryDraft.None);
            var result = (Accepted: true, Draft: Get(root, proposal.Branch));
            if (take) result = Edit(root, proposal.Branch, result.Draft.Version, new HistoryVersion("Proposal: " + proposal.Summary.Title, proposal.Plan));
            // After the draft has it: a crash between the two leaves the offer, never neither.
            if (result.Accepted)
                Use(db =>
                {
                    using var drop = Command(db, null, "DELETE FROM proposals WHERE root = $r AND id = $i", root, null);
                    drop.Parameters.AddWithValue("$i", id);
                    return drop.ExecuteNonQuery();
                });
            return result;
        }
    }

    private HistoryProposal? ReadProposal(string root, string? branch, string? id)
    {
        lock (_lock) return Use(db =>
        {
            using var read = Command(db, null, "SELECT proposal FROM proposals WHERE root = $r AND " + (id is null ? "branch = $b" : "id = $i"), root, branch);
            read.Parameters.AddWithValue("$i", id ?? "");
            return read.ExecuteScalar() is string json ? JsonSerializer.Deserialize<HistoryProposal>(json) : null;
        });
    }

    /// <summary>The remembered answer to exactly this question, or null.</summary>
    public HistoryAnswer? Remembered(string repository, HistoryAnswer question)
    {
        lock (_lock) return Use(db =>
        {
            using var read = Question(db, null, "SELECT take, text, at FROM remembered WHERE " + SameQuestion, repository, question);
            using var row = read.ExecuteReader();
            return !row.Read() ? null : question with
            {
                Take = row.GetString(0), Text = row.IsDBNull(1) ? null : row.GetString(1),
                RememberedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(2)),
            };
        });
    }

    /// <summary>Does what each answer says about remembering it; one that says nothing changes nothing.</summary>
    public void Remember(string repository, IEnumerable<HistoryAnswer> answers)
    {
        lock (_lock) Use(db =>
        {
            using var tx = db.BeginTransaction();
            foreach (var answer in answers.Where(a => a.Remember is not null && a.Take != HistoryAnswer.Ask))
            {
                using (var drop = Question(db, tx, "DELETE FROM remembered WHERE " + SameQuestion, repository, answer)) drop.ExecuteNonQuery();
                if (answer.Remember != true) continue;
                using var add = Question(db, tx,
                    "INSERT INTO remembered(repository, path, base, below, own, take, text, at) VALUES ($r, $p, $a, $b, $c, $t, $x, $n)", repository, answer);
                add.Parameters.AddWithValue("$t", answer.Take);
                add.Parameters.AddWithValue("$x", (object?)answer.Text ?? DBNull.Value);
                add.Parameters.AddWithValue("$n", _time.GetUtcNow().ToUnixTimeMilliseconds());
                add.ExecuteNonQuery();
            }
            using var trim = db.CreateCommand();
            trim.Transaction = tx;
            trim.CommandText = """
                DELETE FROM remembered WHERE rowid IN (SELECT id FROM (
                    SELECT rowid AS id, row_number() OVER newest AS place, sum(length(coalesce(text, ''))) OVER newest AS size
                    FROM remembered WINDOW newest AS (ORDER BY at DESC, rowid DESC))
                WHERE place > $n OR size > $s)
                """;
            trim.Parameters.AddWithValue("$n", MaxRemembered);
            trim.Parameters.AddWithValue("$s", MaxRememberedText);
            if (trim.ExecuteNonQuery() is > 0 and var gone) ServerLog.Log($"history drafts: too many remembered answers; forgot the {gone} oldest");
            tx.Commit();
            return true;
        });
    }

    private const string SameQuestion = "repository = $r AND path = $p AND base = $a AND below = $b AND own = $c";

    /// <summary>A side that does not have the file is kept as an empty name.</summary>
    private static SqliteCommand Question(SqliteConnection db, SqliteTransaction? tx, string sql, string repository, HistoryAnswer question)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$r", repository);
        command.Parameters.AddWithValue("$p", question.Path);
        command.Parameters.AddWithValue("$a", question.Base ?? "");
        command.Parameters.AddWithValue("$b", question.BelowHash ?? "");
        command.Parameters.AddWithValue("$c", question.CommitHash ?? "");
        return command;
    }

    private (bool, HistoryDraft) Change(string root, string? branch, long version, Func<HistoryDraft, HistoryDraft?> change)
    {
        lock (_lock)
        {
            return Use(db =>
            {
                using var tx = db.BeginTransaction();
                var draft = Read(db, tx, root, branch);
                if (draft.Version != version || change(draft) is not { } next) return (false, draft);
                // From the clock, so a draft that was forgotten and made again never repeats a version.
                next = next with { Version = Math.Max(draft.Version + 1, _time.GetUtcNow().ToUnixTimeMilliseconds()) };
                using (var write = Command(db, tx,
                    "INSERT INTO drafts(root, branch, version, at, versions) VALUES ($r, $b, $v, $a, $j) ON CONFLICT(root, branch) " +
                    "DO UPDATE SET version = excluded.version, at = excluded.at, versions = excluded.versions", root, branch))
                {
                    write.Parameters.AddWithValue("$v", next.Version);
                    write.Parameters.AddWithValue("$a", next.At);
                    write.Parameters.AddWithValue("$j", JsonSerializer.Serialize(WithTexts(next.Versions, a => a with { Text = a.Text is null ? null : IdOf(a.Text) })));
                    write.ExecuteNonQuery();
                }
                KeepTexts(db, tx, root, branch, Texts(next.Versions));
                Trim(db, tx);
                tx.Commit();
                return (true, next);
            });
        }
    }

    private void Trim(SqliteConnection db, SqliteTransaction tx)
    {
        // The version is the time of the last edit, so the lowest is the draft left alone the longest.
        using var trim = db.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = "DELETE FROM drafts WHERE rowid IN (SELECT rowid FROM drafts ORDER BY version DESC LIMIT -1 OFFSET $n) RETURNING root, branch";
        trim.Parameters.AddWithValue("$n", _maxDrafts);
        var any = false;
        using (var gone = trim.ExecuteReader())
            while (gone.Read())
            {
                any = true;
                ServerLog.Log($"history drafts: over {_maxDrafts}; forgot the oldest, {gone.GetString(1)} in {gone.GetString(0)}");
            }
        if (!any) return;
        using var texts = db.CreateCommand();
        texts.Transaction = tx;
        texts.CommandText = "DELETE FROM draft_texts WHERE NOT EXISTS (SELECT 1 FROM drafts d WHERE d.root = draft_texts.root AND d.branch = draft_texts.branch)";
        texts.ExecuteNonQuery();
    }

    /// <summary>Every version repeats all answers of the one before, so each text is kept once, by its hash.</summary>
    private static Dictionary<string, string> Texts(IEnumerable<HistoryVersion> versions) =>
        versions.SelectMany(v => v.Plan.Answers).Select(a => a.Text).OfType<string>().Distinct(StringComparer.Ordinal)
            .ToDictionary(IdOf, t => t, StringComparer.Ordinal);

    // Over the UTF-16 itself: half a surrogate pair would share a hash with another text in UTF-8.
    private static string IdOf(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan())));

    private static HistoryVersion[] WithTexts(IEnumerable<HistoryVersion> versions, Func<HistoryAnswer, HistoryAnswer?> change) =>
        [.. versions.Select(v => v with { Plan = v.Plan with { Answers = [.. v.Plan.Answers.Select(change).OfType<HistoryAnswer>()] } })];

    private static void KeepTexts(SqliteConnection db, SqliteTransaction tx, string root, string? branch, Dictionary<string, string> texts)
    {
        var there = ReadTexts(db, tx, root, branch);
        foreach (var id in there.Keys.Except(texts.Keys))
        {
            using var drop = Command(db, tx, "DELETE FROM draft_texts WHERE root = $r AND branch = $b AND id = $i", root, branch);
            drop.Parameters.AddWithValue("$i", id);
            drop.ExecuteNonQuery();
        }
        foreach (var id in texts.Keys.Except(there.Keys))
        {
            using var add = Command(db, tx, "INSERT INTO draft_texts(root, branch, id, text) VALUES ($r, $b, $i, $t)", root, branch);
            add.Parameters.AddWithValue("$i", id);
            add.Parameters.AddWithValue("$t", texts[id]);
            add.ExecuteNonQuery();
        }
    }

    private static Dictionary<string, string> ReadTexts(SqliteConnection db, SqliteTransaction? tx, string root, string? branch)
    {
        using var read = Command(db, tx, "SELECT id, text FROM draft_texts WHERE root = $r AND branch = $b", root, branch);
        using var row = read.ExecuteReader();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        while (row.Read()) texts[row.GetString(0)] = row.GetString(1);
        return texts;
    }

    private static HistoryDraft Read(SqliteConnection db, SqliteTransaction? tx, string root, string? branch)
    {
        using var read = Command(db, tx, "SELECT version, at, versions FROM drafts WHERE root = $r AND branch = $b", root, branch);
        using var row = read.ExecuteReader();
        if (!row.Read()) return HistoryDraft.None;
        var versions = JsonSerializer.Deserialize<HistoryVersion[]>(row.GetString(2))!;
        if (versions.Any(v => v.Plan.Answers.Any(a => a.Text is not null)))
        {
            // Without its text an answer goes, and the question is asked again.
            var texts = ReadTexts(db, tx, root, branch);
            versions = WithTexts(versions, a => a.Text is null ? a : texts.TryGetValue(a.Text, out var text) ? a with { Text = text } : null);
        }
        return new HistoryDraft(row.GetInt64(0), row.GetInt32(1), versions);
    }

    /// <summary>A detached HEAD has no name, and git allows no empty one, so it is kept under that.</summary>
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, string root, string? branch)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$r", root);
        command.Parameters.AddWithValue("$b", branch ?? "");
        return command;
    }

    private T Use<T>(Func<SqliteConnection, T> work)
    {
        if (_memory is not null) return work(_memory);
        using var db = OpenFile(_path!);
        return work(db);
    }

    private static SqliteConnection OpenFile(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            Exec(db, "PRAGMA busy_timeout = 5000");
            // The first statement that reads the file, so it is the one that fails when that is no database.
            Exec(db, "PRAGMA synchronous = NORMAL");
            return db;
        }
        catch
        {
            // Nobody else has it yet: left open, it would keep the file in use on Windows.
            db.Dispose();
            throw;
        }
    }

    private static void Prepare(SqliteConnection db)
    {
        using (var v = db.CreateCommand())
        {
            v.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(v.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > SchemaVersion)
                throw new InvalidOperationException($"history-drafts.db is schema {version}; this daemon reads {SchemaVersion}");
        }
        Exec(db, "CREATE TABLE IF NOT EXISTS drafts(root TEXT NOT NULL, branch TEXT NOT NULL, version INTEGER NOT NULL, " +
            "at INTEGER NOT NULL, versions TEXT NOT NULL, PRIMARY KEY(root, branch))");
        Exec(db, "CREATE TABLE IF NOT EXISTS draft_texts(root TEXT NOT NULL, branch TEXT NOT NULL, id TEXT NOT NULL, " +
            "text TEXT NOT NULL, PRIMARY KEY(root, branch, id))");
        Exec(db, "CREATE TABLE IF NOT EXISTS remembered(repository TEXT NOT NULL, path TEXT NOT NULL, base TEXT NOT NULL, " +
            "below TEXT NOT NULL, own TEXT NOT NULL, take TEXT NOT NULL, text TEXT, at INTEGER NOT NULL, " +
            "PRIMARY KEY(repository, path, base, below, own))");
        // Beside the others, so an older daemon reads the file as before.
        Exec(db, "CREATE TABLE IF NOT EXISTS proposals(root TEXT NOT NULL, branch TEXT NOT NULL, id TEXT NOT NULL, " +
            "at INTEGER NOT NULL, proposal TEXT NOT NULL, PRIMARY KEY(root, branch))");
        Exec(db, $"PRAGMA user_version = {SchemaVersion}");
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _memory?.Dispose();
}
