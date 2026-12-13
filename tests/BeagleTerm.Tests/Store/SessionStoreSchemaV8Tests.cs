using BeagleTerm.Store;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 8 rebuilds <c>desktop_pty_sessions</c> as <c>desktop_attachments</c>: the table had
/// outgrown its name, and its third tenant (widget panels) is not a session at all — no session id
/// to key on, no command, no daemon that owns it.
///
/// A rebuild is the risky kind of migration, so these cover what a user actually loses if it is
/// wrong: the desktop linkages that make a reload restore rather than drop everything.
/// </summary>
public sealed class SessionStoreSchemaV8Tests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-v8-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    /// <summary>
    /// Builds a database at schema 7 — the shape shipped before this migration — with rows in the
    /// old table, then lets the store migrate it.
    /// </summary>
    private void SeedV7(params (string SessionId, string DesktopId, string Kind, string Command)[] rows)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        connection.Open();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE schema_version (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL);
                CREATE TABLE desktops (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, sort_order INTEGER NOT NULL,
                    is_active INTEGER NOT NULL, created_at TEXT NOT NULL, layout_json TEXT
                );
                CREATE TABLE desktop_pty_sessions (
                    session_id TEXT PRIMARY KEY,
                    desktop_id TEXT NOT NULL REFERENCES desktops(id) ON DELETE CASCADE,
                    owner_process_id TEXT,
                    command TEXT NOT NULL,
                    source_kind TEXT,
                    source_uri TEXT,
                    created_at TEXT NOT NULL,
                    kind TEXT NOT NULL DEFAULT 'pty',
                    daemon_instance_id TEXT
                );
                -- Every real v7 database has this (migration 1); migration 20 extends it.
                CREATE TABLE connection_profiles (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, transport_kind TEXT NOT NULL,
                    hostname TEXT, port INTEGER DEFAULT 22, username TEXT, distro TEXT, container TEXT,
                    auth_method TEXT, identity_files TEXT, ssh_config_host TEXT, color TEXT, icon TEXT,
                    sort_order INTEGER DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                -- Every real v7 database has this (migration 1); migration 10 extends it.
                CREATE TABLE desktop_processes (
                    id TEXT PRIMARY KEY,
                    desktop_id TEXT NOT NULL REFERENCES desktops(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    type TEXT NOT NULL,
                    command TEXT,
                    connection_profile_id TEXT,
                    source_kind TEXT,
                    source_uri TEXT,
                    cwd TEXT,
                    state TEXT DEFAULT 'running',
                    pid INTEGER,
                    is_foreground INTEGER DEFAULT 0,
                    sort_order INTEGER DEFAULT 0,
                    created_at TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }

        foreach (var version in Enumerable.Range(1, 7))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES (@v, @t)";
            cmd.Parameters.AddWithValue("@v", version);
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        foreach (var desktopId in rows.Select(r => r.DesktopId).Distinct())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at)
                VALUES (@id, 'Desktop', 0, 1, @t)
                """;
            cmd.Parameters.AddWithValue("@id", desktopId);
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        foreach (var row in rows)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktop_pty_sessions
                    (session_id, desktop_id, owner_process_id, command, source_kind, source_uri,
                     created_at, kind, daemon_instance_id)
                VALUES (@sid, @did, 'owner-1', @cmd, 'wsl', 'wsl://Ubuntu', @t, @kind, 'daemon-A')
                """;
            cmd.Parameters.AddWithValue("@sid", row.SessionId);
            cmd.Parameters.AddWithValue("@did", row.DesktopId);
            cmd.Parameters.AddWithValue("@cmd", row.Command);
            cmd.Parameters.AddWithValue("@kind", row.Kind);
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    [Fact]
    public void Upgrade_CarriesEveryRowAcross_SoNothingIsDroppedFromExistingDesktops()
    {
        SeedV7(
            ("proc-1", "d1", "pty", "top"),
            ("agent-1", "d1", "acp", "/acp"),
            ("proc-2", "d2", "pty", "htop"));

        using var store = new SessionStore(_dbPath);

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());

        var d1 = store.GetDesktopAttachments("d1");
        Assert.Equal(2, d1.Count);

        var pty = d1.Single(a => a.AttachmentId == "proc-1");
        Assert.Equal("pty", pty.Kind);
        Assert.Equal("top", pty.Command);
        Assert.Equal("owner-1", pty.OwnerProcessId);
        Assert.Equal("wsl", pty.SourceKind);
        Assert.Equal("wsl://Ubuntu", pty.SourceUri);
        Assert.Equal("daemon-A", pty.DaemonInstanceId);
        // Pre-existing rows had no kind-specific payload, and inventing one would be data.
        Assert.Null(pty.PayloadJson);

        // The kind must survive verbatim: restored down the wrong path an agent chat is looked up
        // in the process id-space, not found, and silently dropped.
        Assert.Equal("acp", d1.Single(a => a.AttachmentId == "agent-1").Kind);

        Assert.Equal("proc-2", Assert.Single(store.GetDesktopAttachments("d2")).AttachmentId);
    }

    [Fact]
    public void Upgrade_DropsTheOldTable_SoThereIsOneSourceOfTruth()
    {
        SeedV7(("proc-1", "d1", "pty", "top"));
        using var store = new SessionStore(_dbPath);
        store.GetDesktopAttachments("d1");

        using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@n";
        cmd.Parameters.AddWithValue("@n", "desktop_pty_sessions");
        Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
    }

    /// <summary>
    /// The columns a widget panel needs and a session does not: a nullable command, and a payload.
    /// Under the old NOT NULL command a panel had to invent one, which reads as data.
    /// </summary>
    [Fact]
    public void AfterUpgrade_AnAttachmentCanOmitCommandAndCarryAPayload()
    {
        SeedV7(("proc-1", "d1", "pty", "top"));
        using var store = new SessionStore(_dbPath);

        store.UpsertDesktopAttachment(new DesktopAttachment
        {
            AttachmentId = "panel-1",
            DesktopId = "d1",
            Kind = DesktopAttachmentKinds.Widget,
            OwnerProcessId = "owner-1",
            CreatedAt = DateTime.UtcNow,
            PayloadJson = """{"widgetKind":"gitStatus","repoPath":"/src/api"}""",
        });

        var panel = store.GetDesktopAttachments("d1").Single(a => a.AttachmentId == "panel-1");
        Assert.Null(panel.Command);
        Assert.Null(panel.DaemonInstanceId);
        Assert.Contains("/src/api", panel.PayloadJson);
    }

    [Fact]
    public void Upgrade_IsIdempotentAcrossReopens()
    {
        SeedV7(("proc-1", "d1", "pty", "top"));

        using (var first = new SessionStore(_dbPath))
            Assert.Single(first.GetDesktopAttachments("d1"));

        using var second = new SessionStore(_dbPath);
        Assert.Equal(SessionStore.LatestSchemaVersion, second.GetSchemaVersion());
        Assert.Single(second.GetDesktopAttachments("d1"));
    }

    [Fact]
    public void FreshInstall_HasTheNewTableAndNotTheOld()
    {
        using var store = new SessionStore(_dbPath);
        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());

        using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('desktop_attachments','desktop_pty_sessions')";
        var names = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) names.Add(reader.GetString(0));

        Assert.Equal(new[] { "desktop_attachments" }, names);
    }
}
