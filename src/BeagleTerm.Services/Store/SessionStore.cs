using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BeagleTerm.Store;

/// <summary>
/// SQLite-backed persistence for connection profiles, desktops, processes, and history.
/// Singleton; manages DB lifecycle with WAL mode and automatic schema migrations.
/// </summary>
public sealed partial class SessionStore : IDisposable
{
    private readonly SqliteConnection _connection;
    // Serializes ALL access to the single shared SqliteConnection. Microsoft.Data.Sqlite does not
    // permit concurrent commands on one connection, and handlers dispatch concurrently, so reads
    // must take this lock too — not just writes — or a query racing an UPSERT throws "SQLite busy"
    // or reads interleaved state.
    private readonly object _connectionLock = new();
    private bool _disposed;

    /// <summary>
    /// Creates a SessionStore at the specified database path.
    /// Opens the connection, enables WAL mode, and runs pending migrations.
    /// </summary>
    public SessionStore(string dbPath) : this(dbPath, verify: false, everyPage: false, mayBeNew: true)
    {
    }

    /// <summary>
    /// Opens the store after checking the file (<see cref="StoreCheck"/>) and that it takes writes. Throws what is wrong and
    /// leaves the file as it was. <see cref="SessionStoreOpener"/> decides what follows.
    /// </summary>
    /// <param name="everyPage">Read all of it, however large.</param>
    /// <param name="mayBeNew">See <see cref="StoreCheck.Run"/>.</param>
    /// <param name="log">Given, a database whose schema is about to change is copied first (<see cref="StoreCopies"/>), and what came of it said here.</param>
    internal static SessionStore OpenVerified(string dbPath, bool everyPage, bool mayBeNew, Action<string>? log = null) =>
        new(dbPath, verify: true, everyPage, mayBeNew, log);

    /// <summary>This process uses the file: nobody moves it aside meanwhile.</summary>
    private readonly IDisposable? _hold;

    private SessionStore(string dbPath, bool verify, bool everyPage, bool mayBeNew, Action<string>? log = null)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is not null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // The store holds ONE connection for its whole life, so a pool buys it nothing — and a
            // pooled handle is reachable by process-wide pool management. Microsoft.Data.Sqlite
            // activates a pooled connection in two steps (_active, then the owner reference); a
            // concurrent pool Clear() between them sees it as leaked and disposes its sqlite3
            // handle, so Open() succeeds and the first PRAGMA throws ObjectDisposedException.
            // Unpooled, Close() also releases the file (and its WAL/SHM) at once — no ClearPool.
            Pooling = false,
            // How long ONE statement may wait on a database another process holds locked before it
            // throws. The default is 30s, and the store is called from message handlers: the dev
            // backend and an installed app share this file by default, so a write the other side
            // held up stalled a layout command — on the transport read thread, before the layout
            // handler yielded — for up to half a minute. A short wait rides out a peer's write; a
            // longer one is a failure the caller reports instead of a frozen window.
            DefaultTimeout = BusyTimeoutSeconds,
        }.ToString();

        _hold = StoreHold.Share(dbPath);
        _connection = new SqliteConnection(connectionString);
        // Whatever fails below, the file is released: the caller gets the exception, not a handle it could dispose.
        try
        {
            _connection.Open();
            // SQLite opens a file it may not write read-only, without an error. Asked before the first read: that would make a
            // -wal and -shm as read-only as the file, and they would keep refusing once the user has put the file right.
            if (verify && StoreCheck.IsReadOnly(_connection)) throw new SqliteException($"{dbPath} was opened read-only", 8);
            // Before anything can write: a file that is not ours to judge, or broken, is left as it was found.
            if (verify) StoreCheck.Run(_connection, everyPage || new FileInfo(dbPath) is not { Exists: true, Length: > StoreCheck.MaxBytesAtStart }, mayBeNew);
            Configure();
            // Whether another program holds the write lock.
            if (verify) Execute("BEGIN IMMEDIATE; ROLLBACK");
            RunMigrations(log is null ? null : version => StoreCopies.TakeBeforeSchemaChange(dbPath, version, DateTimeOffset.UtcNow, log));
            if (verify) StoreCheck.KeepWalOnClose(_connection, false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Configure()
    {
        Execute("PRAGMA journal_mode = WAL");
        // NORMAL, not the default FULL: under WAL, FULL fsyncs the log on EVERY commit (measured
        // 7.7 ms per history insert, 1.2 ms with NORMAL), while NORMAL fsyncs only
        // at checkpoints. That is still corruption-safe under WAL — the database can never be
        // left inconsistent — and the one thing it gives up is durability of the most recent
        // commit(s) across an OS crash or power loss (an application crash loses nothing: the
        // OS already holds the write). For a layout and history store, losing the last tab
        // rename to a power cut is the right trade for not stalling every handler on fsync.
        Execute("PRAGMA synchronous = NORMAL");
        Execute("PRAGMA foreign_keys = ON");
        // SQLite's own wait on a locked database, so the wait is a blocked call rather than the
        // driver's retry loop. Matches DefaultTimeout above.
        Execute($"PRAGMA busy_timeout = {BusyTimeoutSeconds * 1000}");
    }

    /// <summary>How long a statement waits on a database locked by another process (see the constructor).</summary>
    internal const int BusyTimeoutSeconds = 5;

    /// <summary>The connection's effective <c>busy_timeout</c>, in milliseconds. For tests.</summary>
    internal long BusyTimeoutMilliseconds
    {
        get
        {
            lock (_connectionLock)
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
        }
    }

    /// <summary>The connection's effective <c>synchronous</c> level (0 OFF, 1 NORMAL, 2 FULL). For tests.</summary>
    internal long SynchronousLevel
    {
        get
        {
            lock (_connectionLock)
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "PRAGMA synchronous";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
        }
    }

    /// <summary>
    /// Shortens the locked-database wait (both SQLite's <c>busy_timeout</c> and the driver's
    /// command timeout) for a test that drives the give-up path, so it does not spend the
    /// production <see cref="BusyTimeoutSeconds"/> on a lock it holds on purpose.
    /// </summary>
    internal void OverrideBusyTimeoutForTests(int seconds)
    {
        lock (_connectionLock)
        {
            _connection.DefaultTimeout = seconds;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"PRAGMA busy_timeout = {seconds * 1000}";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The newest schema version this binary knows how to read and write.</summary>
    public static int LatestSchemaVersion => Migrations[^1].Version;

    // -- Connection Profiles --------------------------------------------------

    public void UpsertConnectionProfile(ConnectionProfile profile)
    {
        const string sql = """
            INSERT INTO connection_profiles
                (id, name, transport_kind, hostname, port, username, distro, container,
                 auth_method, identity_files, ssh_config_host, color, icon, sort_order,
                 always_show, created_at, updated_at)
            VALUES
                (@id, @name, @transportKind, @hostname, @port, @username, @distro, @container,
                 @authMethod, @identityFiles, @sshConfigHost, @color, @icon, @sortOrder,
                 @alwaysShow, @createdAt, @updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                transport_kind = excluded.transport_kind,
                hostname = excluded.hostname,
                port = excluded.port,
                username = excluded.username,
                distro = excluded.distro,
                container = excluded.container,
                auth_method = excluded.auth_method,
                identity_files = excluded.identity_files,
                ssh_config_host = excluded.ssh_config_host,
                color = excluded.color,
                icon = excluded.icon,
                sort_order = excluded.sort_order,
                always_show = excluded.always_show,
                updated_at = excluded.updated_at
            """;

        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id", profile.Id);
            cmd.Parameters.AddWithValue("@name", profile.Name);
            cmd.Parameters.AddWithValue("@transportKind", profile.TransportKind);
            cmd.Parameters.AddWithValue("@hostname", (object?)profile.Hostname ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@port", profile.Port);
            cmd.Parameters.AddWithValue("@username", (object?)profile.Username ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@distro", (object?)profile.Distro ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@container", (object?)profile.Container ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@authMethod", (object?)profile.AuthMethod ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@identityFiles", (object?)profile.IdentityFiles ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sshConfigHost", (object?)profile.SshConfigHost ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@color", (object?)profile.Color ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@icon", (object?)profile.Icon ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sortOrder", profile.SortOrder);
            cmd.Parameters.AddWithValue("@alwaysShow", profile.AlwaysShow ? 1 : 0);
            cmd.Parameters.AddWithValue("@createdAt", profile.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@updatedAt", profile.UpdatedAt.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    public ConnectionProfile? GetConnectionProfile(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM connection_profiles WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);

            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadConnectionProfile(reader) : null;
        }
    }

    public List<ConnectionProfile> GetAllConnectionProfiles()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM connection_profiles ORDER BY sort_order, name";

            var results = new List<ConnectionProfile>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadConnectionProfile(reader));
            return results;
        }
    }

    /// <summary>
    /// Deletes a profile, first releasing the rows that name it. <c>desktop_processes</c> and
    /// <c>connection_history</c> both reference <c>connection_profiles(id)</c> with no ON DELETE
    /// action, and foreign keys are enforced, so a profile that had ever been connected could not
    /// be deleted at all — and the SSH-config sync aborted on the first vanished host that had.
    /// The reference is cleared rather than the row removed: a process and a history entry both
    /// carry their own <c>source_kind</c> / <c>source_uri</c>, so they stay usable without the
    /// profile. Done here instead of by rebuilding the tables with ON DELETE SET NULL: the default
    /// database is shared with installed builds, and a table rebuild is what broke them before.
    /// </summary>
    public bool DeleteConnectionProfile(string id)
    {
        lock (_connectionLock)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                foreach (var table in new[] { "desktop_processes", "connection_history" })
                {
                    using var releaseCmd = _connection.CreateCommand();
                    releaseCmd.Transaction = transaction;
                    releaseCmd.CommandText =
                        $"UPDATE {table} SET connection_profile_id = NULL WHERE connection_profile_id = @id";
                    releaseCmd.Parameters.AddWithValue("@id", id);
                    releaseCmd.ExecuteNonQuery();
                }

                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM connection_profiles WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                var deleted = cmd.ExecuteNonQuery() > 0;

                transaction.Commit();
                return deleted;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    // -- Desktops -------------------------------------------------------------

    public void UpsertDesktop(Desktop desktop)
    {
        const string sql = """
            INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at, detached_at, close_summary_json, home_host_key)
            VALUES (@id, @name, @sortOrder, @isActive, @createdAt, @updatedAt, @detachedAt, @closeSummary, @homeHostKey)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                sort_order = excluded.sort_order,
                is_active = excluded.is_active,
                updated_at = excluded.updated_at,
                detached_at = excluded.detached_at,
                close_summary_json = excluded.close_summary_json,
                -- A home machine is never unset by a write that does not know it (a stale in-memory copy).
                home_host_key = COALESCE(excluded.home_host_key, desktops.home_host_key)
            """;

        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id", desktop.Id);
            cmd.Parameters.AddWithValue("@name", desktop.Name);
            cmd.Parameters.AddWithValue("@sortOrder", desktop.SortOrder);
            cmd.Parameters.AddWithValue("@isActive", desktop.IsActive ? 1 : 0);
            cmd.Parameters.AddWithValue("@createdAt", desktop.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@updatedAt", desktop.UpdatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@detachedAt",
                (object?)desktop.DetachedAt?.ToString("o") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@closeSummary", (object?)desktop.CloseSummaryJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@homeHostKey", (object?)desktop.HomeHostKey ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Sets one desktop's home machine and nothing else (<see cref="Desktop.HomeHostKey"/>): the
    /// backfill and the user's own choice write it without an upsert that would also write every
    /// other column from a copy that may be older than another process's.
    /// </summary>
    public void SetDesktopHomeHost(string desktopId, string homeHostKey)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE desktops SET home_host_key = @key WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", desktopId);
            cmd.Parameters.AddWithValue("@key", homeHostKey);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Reads the per-desktop layout blob (canvases/trees/dock/focus) or null if
    /// the desktop has no saved layout yet. Stored separately from the flat
    /// desktop/process rows so a normal <see cref="UpsertDesktop"/> never touches it.
    /// </summary>
    public string? GetDesktopLayoutJson(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT layout_json FROM desktops WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var ord = reader.GetOrdinal("layout_json");
            return reader.IsDBNull(ord) ? null : reader.GetString(ord);
        }
    }

    public void SetDesktopLayoutJson(string id, string? json)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE desktops SET layout_json = @json WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@json", (object?)json ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public Desktop? GetDesktop(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM desktops WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);

            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadDesktop(reader) : null;
        }
    }

    public List<Desktop> GetAllDesktops()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM desktops ORDER BY sort_order, name";

            var results = new List<Desktop>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadDesktop(reader));
            return results;
        }
    }

    /// <summary>
    /// The whole desktop layout — every desktop with its layout blob, processes and attachments —
    /// in three statements, one per table, inside one read transaction.
    ///
    /// <para>
    /// <c>LayoutService</c> reloads the layout before every mutation, because the store is shared
    /// with other processes. It used to do that desktop by desktop: <c>GetAllDesktops</c>, then a
    /// processes query, a layout-blob query and an attachments query per desktop — 3N+1 statements
    /// on every rename or foreground switch. The deferred transaction also makes the read one
    /// snapshot: a peer's commit can no longer land between the desktops and their processes.
    /// Per-desktop order is what the per-desktop queries gave: processes by sort order then name,
    /// attachments by creation time.
    /// </para>
    /// </summary>
    public LayoutRows ReadLayoutRows()
    {
        lock (_connectionLock)
        {
            using var transaction = _connection.BeginTransaction(deferred: true);

            var desktops = new List<(Desktop, string?)>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM desktops ORDER BY sort_order, name";
                using var reader = cmd.ExecuteReader();
                var layoutOrd = reader.GetOrdinal("layout_json");
                while (reader.Read())
                    desktops.Add((ReadDesktop(reader), reader.IsDBNull(layoutOrd) ? null : reader.GetString(layoutOrd)));
            }

            var processes = new List<DesktopProcess>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM desktop_processes ORDER BY sort_order, name";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    processes.Add(ReadDesktopProcess(reader));
            }

            var attachments = new List<DesktopAttachment>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM desktop_attachments ORDER BY created_at";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    attachments.Add(ReadDesktopAttachment(reader));
            }

            transaction.Commit();
            // ToLookup keeps source order within each key, so each desktop's rows come out in
            // the order its own query would have returned them.
            return new LayoutRows(desktops,
                processes.ToLookup(p => p.DesktopId, StringComparer.Ordinal),
                attachments.ToLookup(a => a.DesktopId, StringComparer.Ordinal));
        }
    }

    public bool DeleteDesktop(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            // A console's queue and move records go with its row: they are keyed by the console, not by a
            // foreign key the cascade could follow.
            cmd.CommandText = """
                DELETE FROM console_queue WHERE console_id IN (SELECT id FROM desktop_processes WHERE desktop_id = @id);
                DELETE FROM console_moved WHERE console_id IN (SELECT id FROM desktop_processes WHERE desktop_id = @id);
                DELETE FROM desktops WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Removes all persisted desktops and their processes. Used by closeAllSessions
    /// to prevent stale desktop layout from blocking E2E test fixture setup.
    /// </summary>
    public void ClearAllDesktops()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            // desktop_processes has ON DELETE CASCADE so deleting desktops clears both.
            cmd.CommandText = "DELETE FROM console_queue; DELETE FROM console_moved; DELETE FROM desktops";
            cmd.ExecuteNonQuery();
        }
    }

    // -- Desktop Processes ----------------------------------------------------

    public void UpsertDesktopProcess(DesktopProcess process)
    {
        const string sql = """
            INSERT INTO desktop_processes
                (id, desktop_id, name, type, command, connection_profile_id,
                 source_kind, source_uri, cwd, state, pid, is_foreground,
                 sort_order, created_at, daemon_process_id, daemon_instance_id, session_key,
                 args_json, placement_json, tags_json, name_source, place_json,
                 is_cli, console_of, console_json)
            VALUES
                (@id, @desktopId, @name, @type, @command, @connectionProfileId,
                 @sourceKind, @sourceUri, @cwd, @state, @pid, @isForeground,
                 @sortOrder, @createdAt, @daemonProcessId, @daemonInstanceId, @sessionKey,
                 @argsJson, @placementJson, @tagsJson, @nameSource, @placeJson,
                 @isCli, @consoleOf, @consoleJson)
            ON CONFLICT(id) DO UPDATE SET
                desktop_id = excluded.desktop_id,
                name = excluded.name,
                type = excluded.type,
                command = excluded.command,
                connection_profile_id = excluded.connection_profile_id,
                source_kind = excluded.source_kind,
                source_uri = excluded.source_uri,
                cwd = excluded.cwd,
                state = excluded.state,
                pid = excluded.pid,
                is_foreground = excluded.is_foreground,
                sort_order = excluded.sort_order,
                daemon_process_id = excluded.daemon_process_id,
                daemon_instance_id = excluded.daemon_instance_id,
                session_key = excluded.session_key,
                args_json = excluded.args_json,
                placement_json = excluded.placement_json,
                tags_json = excluded.tags_json,
                name_source = excluded.name_source,
                place_json = excluded.place_json,
                is_cli = excluded.is_cli,
                console_of = excluded.console_of,
                console_json = excluded.console_json
            """;

        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id", process.Id);
            cmd.Parameters.AddWithValue("@desktopId", process.DesktopId);
            cmd.Parameters.AddWithValue("@name", process.Name);
            cmd.Parameters.AddWithValue("@type", process.Type);
            cmd.Parameters.AddWithValue("@command", (object?)process.Command ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@connectionProfileId", (object?)process.ConnectionProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sourceKind", (object?)process.SourceKind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sourceUri", (object?)process.SourceUri ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@cwd", (object?)process.Cwd ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@state", process.State);
            cmd.Parameters.AddWithValue("@pid", (object?)process.Pid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@isForeground", process.IsForeground ? 1 : 0);
            cmd.Parameters.AddWithValue("@sortOrder", process.SortOrder);
            cmd.Parameters.AddWithValue("@createdAt", process.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@daemonProcessId", (object?)process.DaemonProcessId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@daemonInstanceId", (object?)process.DaemonInstanceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sessionKey", (object?)process.SessionKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@argsJson", (object?)SerializeArgs(process.Args) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@placementJson", (object?)SerializePlacement(process.Placement) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@tagsJson", process.Tags is { Count: > 0 } tags ? SerializeArgs(tags)! : DBNull.Value);
            cmd.Parameters.AddWithValue("@nameSource", (object?)ProcessNameSources.Normalize(process.NameSource) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@placeJson", (object?)ProcessPlaces.Normalize(process.Place) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@isCli", process.IsCli ? 1 : DBNull.Value);
            cmd.Parameters.AddWithValue("@consoleOf", (object?)process.ConsoleOf ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@consoleJson", (object?)process.Console?.ToJson() ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public DesktopProcess? GetDesktopProcess(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM desktop_processes WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);

            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadDesktopProcess(reader) : null;
        }
    }

    public List<DesktopProcess> GetProcessesForDesktop(string desktopId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM desktop_processes WHERE desktop_id = @desktopId ORDER BY sort_order, name";
            cmd.Parameters.AddWithValue("@desktopId", desktopId);

            var results = new List<DesktopProcess>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadDesktopProcess(reader));
            return results;
        }
    }

    public bool DeleteDesktopProcess(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM console_queue WHERE console_id = @id;
                DELETE FROM console_moved WHERE console_id = @id;
                DELETE FROM desktop_processes WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // -- Desktop attachments ---------------------------------------------------

    /// <summary>
    /// Records that an attachment is displayed on a desktop, so restore can bring it back instead
    /// of dropping it. Keyed by attachment id: re-recording the same one is an idempotent update.
    /// </summary>
    public void UpsertDesktopAttachment(DesktopAttachment attachment)
    {
        const string sql = """
            INSERT INTO desktop_attachments
                (attachment_id, desktop_id, kind, owner_process_id, command,
                 source_kind, source_uri, daemon_instance_id, payload_json, created_at)
            VALUES
                (@attachmentId, @desktopId, @kind, @ownerProcessId, @command,
                 @sourceKind, @sourceUri, @daemonInstanceId, @payloadJson, @createdAt)
            ON CONFLICT(attachment_id) DO UPDATE SET
                desktop_id = excluded.desktop_id,
                kind = excluded.kind,
                owner_process_id = excluded.owner_process_id,
                command = excluded.command,
                source_kind = excluded.source_kind,
                source_uri = excluded.source_uri,
                daemon_instance_id = excluded.daemon_instance_id,
                payload_json = excluded.payload_json
            """;

        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@attachmentId", attachment.AttachmentId);
            cmd.Parameters.AddWithValue("@desktopId", attachment.DesktopId);
            cmd.Parameters.AddWithValue("@kind",
                string.IsNullOrEmpty(attachment.Kind) ? DesktopAttachmentKinds.Pty : attachment.Kind);
            cmd.Parameters.AddWithValue("@ownerProcessId", (object?)attachment.OwnerProcessId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@command", (object?)attachment.Command ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sourceKind", (object?)attachment.SourceKind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sourceUri", (object?)attachment.SourceUri ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@daemonInstanceId", (object?)attachment.DaemonInstanceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@payloadJson", (object?)attachment.PayloadJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@createdAt", attachment.CreatedAt.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    public List<DesktopAttachment> GetDesktopAttachments(string desktopId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                "SELECT * FROM desktop_attachments WHERE desktop_id = @desktopId ORDER BY created_at";
            cmd.Parameters.AddWithValue("@desktopId", desktopId);

            var results = new List<DesktopAttachment>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadDesktopAttachment(reader));
            return results;
        }
    }

    public bool DeleteDesktopAttachment(string attachmentId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM desktop_attachments WHERE attachment_id = @attachmentId";
            cmd.Parameters.AddWithValue("@attachmentId", attachmentId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private static DesktopAttachment ReadDesktopAttachment(SqliteDataReader reader) => new()
    {
        AttachmentId = GetString(reader, "attachment_id"),
        DesktopId = GetString(reader, "desktop_id"),
        OwnerProcessId = GetNullableString(reader, "owner_process_id"),
        Command = GetNullableString(reader, "command"),
        SourceKind = GetNullableString(reader, "source_kind"),
        SourceUri = GetNullableString(reader, "source_uri"),
        CreatedAt = GetTimestamp(reader, "created_at"),
        Kind = GetNullableString(reader, "kind") ?? DesktopAttachmentKinds.Pty,
        DaemonInstanceId = GetNullableString(reader, "daemon_instance_id"),
        PayloadJson = GetNullableString(reader, "payload_json"),
    };

    // -- Connection History ---------------------------------------------------

    /// <summary>
    /// How many connection-history rows are kept. The history is incidental data (a "recent
    /// connections" list), so it is bounded: <see cref="AddHistoryEntry"/> — the one production
    /// writer — appended a row per connect forever, and the table grew for the life of the install.
    /// </summary>
    internal const int MaxConnectionHistoryEntries = 200;

    public void AddHistoryEntry(ConnectionHistoryEntry entry)
        => InWriteTransaction(transaction =>
        {
            InsertHistoryRow(entry, transaction);
            EvictHistoryBeyond(MaxConnectionHistoryEntries, transaction);
            return 0;
        });

    private void InsertHistoryRow(ConnectionHistoryEntry entry, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO connection_history
                (connection_profile_id, source_kind, source_uri, cwd, command, used_at)
            VALUES
                (@connectionProfileId, @sourceKind, @sourceUri, @cwd, @command, @usedAt)
            """;
        cmd.Parameters.AddWithValue("@connectionProfileId", (object?)entry.ConnectionProfileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sourceKind", entry.SourceKind);
        cmd.Parameters.AddWithValue("@sourceUri", (object?)entry.SourceUri ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cwd", (object?)entry.Cwd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@command", (object?)entry.Command ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@usedAt", entry.UsedAt.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>LRU eviction: keeps the <paramref name="maxEntries"/> most recent rows.</summary>
    private void EvictHistoryBeyond(int maxEntries, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM connection_history
            WHERE id NOT IN (
                SELECT id FROM connection_history
                ORDER BY used_at DESC, id DESC LIMIT @maxEntries
            )
            """;
        cmd.Parameters.AddWithValue("@maxEntries", maxEntries);
        cmd.ExecuteNonQuery();
    }

    public List<ConnectionHistoryEntry> GetRecentHistory(int limit = 50)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM connection_history ORDER BY used_at DESC LIMIT @limit";
            cmd.Parameters.AddWithValue("@limit", limit);

            var results = new List<ConnectionHistoryEntry>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadHistoryEntry(reader));
            return results;
        }
    }

    public bool DeleteHistoryEntry(long id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM connection_history WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void ClearHistory()
    {
        lock (_connectionLock)
        {
            Execute("DELETE FROM connection_history");
        }
    }

    // -- PTY Sessions ---------------------------------------------------------

    /// <summary>
    /// Most <c>pty_sessions</c> rows kept. The GUI upserts its live PTY sessions here at shutdown
    /// and nothing reads them back, and session ids are fresh per run, so without a bound the
    /// table gained a row per terminal per run for the life of the install. Each upsert keeps the
    /// newest rows (by <c>last_attached_at</c>) and deletes the rest.
    /// </summary>
    public const int MaxPtySessionRows = 200;

    public void UpsertPtySession(PtySessionRecord session)
    {
        const string sql = """
            INSERT INTO pty_sessions
                (id, name, command, cwd, host, transport_kind, pid, state, created_at, last_attached_at)
            VALUES
                (@id, @name, @command, @cwd, @host, @transportKind, @pid, @state, @createdAt, @lastAttachedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                command = excluded.command,
                cwd = excluded.cwd,
                host = excluded.host,
                transport_kind = excluded.transport_kind,
                pid = excluded.pid,
                state = excluded.state,
                last_attached_at = excluded.last_attached_at
            """;

        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@id", session.Id);
            cmd.Parameters.AddWithValue("@name", session.Name);
            cmd.Parameters.AddWithValue("@command", session.Command);
            cmd.Parameters.AddWithValue("@cwd", session.Cwd);
            cmd.Parameters.AddWithValue("@host", session.Host);
            cmd.Parameters.AddWithValue("@transportKind", session.TransportKind);
            cmd.Parameters.AddWithValue("@pid", session.Pid);
            cmd.Parameters.AddWithValue("@state", session.State);
            cmd.Parameters.AddWithValue("@createdAt", session.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@lastAttachedAt", session.LastAttachedAt.ToString("o"));
            cmd.ExecuteNonQuery();

            using var prune = _connection.CreateCommand();
            prune.CommandText = """
                DELETE FROM pty_sessions WHERE id NOT IN (
                    SELECT id FROM pty_sessions
                    ORDER BY last_attached_at DESC, id DESC
                    LIMIT @keep)
                """;
            prune.Parameters.AddWithValue("@keep", MaxPtySessionRows);
            prune.ExecuteNonQuery();
        }
    }

    public List<PtySessionRecord> GetAllPtySessions()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM pty_sessions ORDER BY last_attached_at DESC";

            var results = new List<PtySessionRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(ReadPtySession(reader));
            return results;
        }
    }

    public bool DeletePtySession(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM pty_sessions WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void ClearPtySessions()
    {
        lock (_connectionLock)
        {
            Execute("DELETE FROM pty_sessions");
        }
    }

    /// <summary>
    /// Adds a history entry with deduplication: removes existing entries matching
    /// the same (command, sourceKind, sourceUri) key before inserting.
    /// Keeps the most recent entries up to the specified limit.
    /// </summary>
    public void AddOrUpdateHistoryEntry(ConnectionHistoryEntry entry, int maxEntries = 50)
    {
        lock (_connectionLock)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                // Remove existing entry with same key
                using (var delCmd = _connection.CreateCommand())
                {
                    delCmd.Transaction = transaction;
                    delCmd.CommandText = """
                        DELETE FROM connection_history
                        WHERE command = @command AND source_kind = @sourceKind
                        AND COALESCE(source_uri, '') = @sourceUri
                        """;
                    delCmd.Parameters.AddWithValue("@command", (object?)entry.Command ?? DBNull.Value);
                    delCmd.Parameters.AddWithValue("@sourceKind", entry.SourceKind);
                    delCmd.Parameters.AddWithValue("@sourceUri", entry.SourceUri ?? "");
                    delCmd.ExecuteNonQuery();
                }

                InsertHistoryRow(entry, transaction);
                EvictHistoryBeyond(maxEntries, transaction);

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    // -- UI Preferences -------------------------------------------------------

    public string? GetUiPreference(string key)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            // A tombstone (deleted_at) is a stamped row's record of a delete, never a value.
            cmd.CommandText = "SELECT value FROM ui_preferences WHERE key = @key AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("@key", key);
            var result = cmd.ExecuteScalar();
            return result as string;
        }
    }

    public Dictionary<string, string> GetAllUiPreferences()
    {
        lock (_connectionLock)
        {
            var result = new Dictionary<string, string>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM ui_preferences WHERE deleted_at IS NULL";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
            return result;
        }
    }

    /// <summary>
    /// The plain, unconditional write today's preferences use. Not for a stamped key
    /// (<see cref="StampedKeyPrefix"/>): those are written only by <see cref="WriteUiPreferenceRow"/>,
    /// whose rule an unconditional write would step around. It takes a sequence number like every
    /// other write, so an incremental list sees it.
    /// </summary>
    public void SetUiPreference(string key, string value)
    {
        if (IsStampedUiPreferenceKey(key))
            throw new InvalidOperationException("A stamped preference key is written with WriteUiPreferenceRow.");
        InWriteTransaction(transaction =>
        {
            var seq = NextUiPreferenceSeq(transaction);
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO ui_preferences (key, value, updated_at, seq)
                VALUES (@key, @value, @updatedAt, @seq)
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    updated_at = excluded.updated_at,
                    seq = excluded.seq
                """;
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@seq", seq);
            cmd.ExecuteNonQuery();
            return 0;
        });
    }

    // -- Schema Version -------------------------------------------------------

    public int GetSchemaVersion()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT version FROM schema_version ORDER BY version DESC LIMIT 1";
            try
            {
                var result = cmd.ExecuteScalar();
                return result is long v ? (int)v : 0;
            }
            catch (SqliteException)
            {
                return 0;
            }
        }
    }

    // -- Internals ------------------------------------------------------------

    public void Dispose()
    {
        // Under the same lock every command holds: closing the connection under a transaction in
        // flight (a layout persist racing shutdown) made its commit throw on a dead connection.
        // The connection is unpooled, so Close() closes the native handle and releases the
        // database file and its WAL/SHM sidecars; there is no pool to clear.
        lock (_connectionLock)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Close();
            _connection.Dispose();
            _hold?.Dispose();
        }
    }

    /// <param name="copy">Taken before the first change to a database that has content. One that fails (no room) stops nothing: it says so in the log.</param>
    private void RunMigrations(Action<int>? copy)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS schema_version (
                version INTEGER PRIMARY KEY,
                applied_at TEXT NOT NULL
            )
            """);

        var currentVersion = GetSchemaVersion();

        // Forward-version guard. Migrations only ever go up, so a database ahead of this binary was
        // written by a newer build (the dev tree and an installed app share one sessions.db by
        // default). Proceeding would not "just work": the newer schema may have renamed or rebuilt
        // a table, and the failure then surfaces later as an opaque "no such table" from whichever
        // query happens to run first. Say what is actually wrong, with both numbers.
        if (currentVersion > LatestSchemaVersion)
            throw new SessionStoreSchemaTooNewException(currentVersion, LatestSchemaVersion);
        // No older build can read it afterwards, so the copy is the only way back.
        if (currentVersion > 0 && currentVersion < LatestSchemaVersion) copy?.Invoke(currentVersion);

        foreach (var (version, sql) in Migrations)
        {
            if (version <= currentVersion)
                continue;

            lock (_connectionLock)
            {
                // BeginTransaction is BEGIN IMMEDIATE: it takes the database's write lock, waiting
                // out another process that holds it.
                using var transaction = _connection.BeginTransaction();
                try
                {
                    // The version above was read before the write lock was held. Two processes
                    // starting together after an upgrade (the dev backend and an installed app
                    // share one sessions.db) both read the old version; the second then waited
                    // for the first's migration to commit and ran the same ALTER TABLE over it —
                    // "duplicate column name" — and that process failed to start. Read again now
                    // that nobody else can write: the loser sees the winner's version and skips.
                    currentVersion = ReadSchemaVersion(transaction);
                    if (currentVersion > LatestSchemaVersion)
                        throw new SessionStoreSchemaTooNewException(currentVersion, LatestSchemaVersion);
                    if (version <= currentVersion)
                    {
                        transaction.Rollback();
                        continue;
                    }

                    ExecuteInTransaction(sql, transaction);
                    ExecuteInTransaction(
                        $"INSERT INTO schema_version (version, applied_at) VALUES ({version}, '{DateTime.UtcNow:o}')",
                        transaction);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }
    }

    /// <summary>The newest applied migration, read inside <paramref name="transaction"/>.</summary>
    private int ReadSchemaVersion(SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT version FROM schema_version ORDER BY version DESC LIMIT 1";
        return cmd.ExecuteScalar() is long v ? (int)v : 0;
    }

    /// <summary>
    /// Runs <paramref name="body"/> — any number of this store's own calls — as one transaction:
    /// all of it lands or none does. For a caller whose single logical write is many statements
    /// (the layout persist rewrites sort order and active flags across every desktop row), where
    /// a throw partway would otherwise leave the rows it had reached committed and the rest stale.
    ///
    /// <para>
    /// The calls inside need no change: the connection lock is re-entrant, and
    /// <c>SqliteConnection.CreateCommand</c> enlists each command in the connection's pending
    /// transaction. The methods that open their OWN transaction
    /// (<see cref="DeleteConnectionProfile"/>, <see cref="AddOrUpdateHistoryEntry"/>) must not be
    /// called from <paramref name="body"/> — SQLite has no nested transactions.
    /// </para>
    /// </summary>
    public void InTransaction(Action body)
    {
        lock (_connectionLock)
        {
            using var transaction = _connection.BeginTransaction();
            var outer = _ambientTransaction;
            _ambientTransaction = transaction;
            try
            {
                body();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
            finally
            {
                _ambientTransaction = outer;
            }
        }
    }

    /// <summary>
    /// The transaction <see cref="InTransaction"/> has open on this connection, if any. A method that
    /// needs its reads and writes in one transaction joins it (<see cref="InWriteTransaction{T}"/>)
    /// rather than opening a second, which SQLite cannot nest.
    /// </summary>
    private SqliteTransaction? _ambientTransaction;

    private void Execute(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void ExecuteInTransaction(string sql, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = transaction;
        cmd.ExecuteNonQuery();
    }

    private static ConnectionProfile ReadConnectionProfile(SqliteDataReader reader)
    {
        return new ConnectionProfile
        {
            Id = GetString(reader, "id"),
            Name = GetString(reader, "name"),
            TransportKind = GetString(reader, "transport_kind"),
            Hostname = GetNullableString(reader, "hostname"),
            Port = GetInt(reader, "port"),
            Username = GetNullableString(reader, "username"),
            Distro = GetNullableString(reader, "distro"),
            Container = GetNullableString(reader, "container"),
            AuthMethod = GetNullableString(reader, "auth_method"),
            IdentityFiles = GetNullableString(reader, "identity_files"),
            SshConfigHost = GetNullableString(reader, "ssh_config_host"),
            Color = GetNullableString(reader, "color"),
            Icon = GetNullableString(reader, "icon"),
            SortOrder = GetInt(reader, "sort_order"),
            AlwaysShow = GetInt(reader, "always_show") != 0,
            CreatedAt = GetTimestamp(reader, "created_at"),
            UpdatedAt = GetTimestamp(reader, "updated_at"),
        };
    }

    private static Desktop ReadDesktop(SqliteDataReader reader)
    {
        return new Desktop
        {
            Id = GetString(reader, "id"),
            Name = GetString(reader, "name"),
            SortOrder = GetInt(reader, "sort_order"),
            IsActive = GetBool(reader, "is_active"),
            CreatedAt = GetTimestamp(reader, "created_at"),
            UpdatedAt = GetTimestamp(reader, "updated_at"),
            DetachedAt = GetNullableTimestamp(reader, "detached_at"),
            CloseSummaryJson = GetNullableString(reader, "close_summary_json"),
            HomeHostKey = GetNullableString(reader, "home_host_key"),
        };
    }

    private static DesktopProcess ReadDesktopProcess(SqliteDataReader reader)
    {
        var pidOrd = reader.GetOrdinal("pid");
        return new DesktopProcess
        {
            Id = GetString(reader, "id"),
            DesktopId = GetString(reader, "desktop_id"),
            Name = GetString(reader, "name"),
            Type = GetString(reader, "type"),
            Command = GetNullableString(reader, "command"),
            ConnectionProfileId = GetNullableString(reader, "connection_profile_id"),
            SourceKind = GetNullableString(reader, "source_kind"),
            SourceUri = GetNullableString(reader, "source_uri"),
            Cwd = GetNullableString(reader, "cwd"),
            State = GetString(reader, "state"),
            Pid = reader.IsDBNull(pidOrd) ? null : reader.GetInt32(pidOrd),
            IsForeground = GetBool(reader, "is_foreground"),
            SortOrder = GetInt(reader, "sort_order"),
            CreatedAt = GetTimestamp(reader, "created_at"),
            DaemonProcessId = GetNullableString(reader, "daemon_process_id"),
            DaemonInstanceId = GetNullableString(reader, "daemon_instance_id"),
            SessionKey = GetNullableString(reader, "session_key"),
            Args = DeserializeArgs(GetNullableString(reader, "args_json")),
            Placement = DeserializePlacement(GetNullableString(reader, "placement_json")),
            // A string array like args_json; unreadable reads as none (the layout still loads).
            Tags = DeserializeArgs(GetNullableString(reader, "tags_json")),
            NameSource = ProcessNameSources.Normalize(GetNullableString(reader, "name_source")),
            Place = ProcessPlaces.Normalize(GetNullableString(reader, "place_json")),
            IsCli = GetNullableLong(reader, "is_cli") is 1,
            ConsoleOf = GetNullableString(reader, "console_of"),
            Console = ConsoleSettings.FromJson(GetNullableString(reader, "console_json")),
            ConsoleNextSeq = GetNullableLong(reader, "console_next_seq") ?? 1,
        };
    }

    private static readonly JsonSerializerOptions PlacementJson = new(JsonSerializerDefaults.Web);

    private static string? SerializePlacement(ProcessPlacement? placement) =>
        placement is null ? null : JsonSerializer.Serialize(placement, PlacementJson);

    // A row this build cannot read reads as "never placed" (a pane) — never as a failed load: the
    // layout must come back even if one process's placement does not.
    private static ProcessPlacement? DeserializePlacement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var p = JsonSerializer.Deserialize<ProcessPlacement>(json, PlacementJson);
            return p is not null && ProcessPlacement.IsKnownKind(p.Kind) ? p : null;
        }
        catch (JsonException) { return null; }
    }

    // A JSON string array, never a joined string: splitting on whitespace is what loses a quoted
    // argument. Null in, null out, so "no args recorded" stays distinguishable from "no args".
    private static string? SerializeArgs(IReadOnlyList<string>? args)
        => args is null ? null : System.Text.Json.JsonSerializer.Serialize(args);

    private static IReadOnlyList<string>? DeserializeArgs(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string[]>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            // A malformed value (hand-edited, or written by something else) must not stop the
            // whole layout from loading; the tile restarts with its command alone.
            return null;
        }
    }

    private static ConnectionHistoryEntry ReadHistoryEntry(SqliteDataReader reader)
    {
        return new ConnectionHistoryEntry
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            ConnectionProfileId = GetNullableString(reader, "connection_profile_id"),
            SourceKind = GetString(reader, "source_kind"),
            SourceUri = GetNullableString(reader, "source_uri"),
            Cwd = GetNullableString(reader, "cwd"),
            Command = GetNullableString(reader, "command"),
            UsedAt = GetTimestamp(reader, "used_at"),
        };
    }

    private static PtySessionRecord ReadPtySession(SqliteDataReader reader)
    {
        return new PtySessionRecord
        {
            Id = GetString(reader, "id"),
            Name = GetString(reader, "name"),
            Command = GetString(reader, "command"),
            Cwd = GetString(reader, "cwd"),
            Host = GetString(reader, "host"),
            TransportKind = GetString(reader, "transport_kind"),
            Pid = GetInt(reader, "pid"),
            State = GetString(reader, "state"),
            CreatedAt = GetTimestamp(reader, "created_at"),
            LastAttachedAt = GetTimestamp(reader, "last_attached_at"),
        };
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static string GetString(SqliteDataReader reader, string column)
        => reader.GetString(reader.GetOrdinal(column));

    private static long? GetNullableLong(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static int GetInt(SqliteDataReader reader, string column)
        => reader.GetInt32(reader.GetOrdinal(column));

    private static bool GetBool(SqliteDataReader reader, string column) => GetInt(reader, column) != 0;

    // Timestamps are written with ToString("o"). Read them back the same way, independent of
    // culture and keeping their Kind: a plain DateTime.Parse turns a UTC value into local time.
    private static DateTime GetTimestamp(SqliteDataReader reader, string column)
        => ParseTimestamp(GetString(reader, column));

    private static DateTime? GetNullableTimestamp(SqliteDataReader reader, string column)
        => GetNullableString(reader, column) is { Length: > 0 } value ? ParseTimestamp(value) : null;

    private static DateTime ParseTimestamp(string value)
        => DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);

    // -- Migrations -----------------------------------------------------------

    private static readonly (int Version, string Sql)[] Migrations =
    [
        (1, """
            CREATE TABLE connection_profiles (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                transport_kind TEXT NOT NULL,
                hostname TEXT,
                port INTEGER DEFAULT 22,
                username TEXT,
                distro TEXT,
                container TEXT,
                auth_method TEXT,
                identity_files TEXT,
                ssh_config_host TEXT,
                color TEXT,
                icon TEXT,
                sort_order INTEGER DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE desktops (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                sort_order INTEGER DEFAULT 0,
                is_active INTEGER DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE desktop_processes (
                id TEXT PRIMARY KEY,
                desktop_id TEXT NOT NULL REFERENCES desktops(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                type TEXT NOT NULL,
                command TEXT,
                connection_profile_id TEXT REFERENCES connection_profiles(id),
                source_kind TEXT,
                source_uri TEXT,
                cwd TEXT,
                state TEXT DEFAULT 'running',
                pid INTEGER,
                is_foreground INTEGER DEFAULT 0,
                sort_order INTEGER DEFAULT 0,
                created_at TEXT NOT NULL
            );

            CREATE TABLE connection_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                connection_profile_id TEXT REFERENCES connection_profiles(id),
                source_kind TEXT NOT NULL,
                source_uri TEXT,
                cwd TEXT,
                command TEXT,
                used_at TEXT NOT NULL
            );

            CREATE INDEX idx_history_used_at ON connection_history(used_at DESC);
            """),

        (2, """
            CREATE TABLE pty_sessions (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                command TEXT NOT NULL,
                cwd TEXT NOT NULL,
                host TEXT NOT NULL DEFAULT 'local',
                transport_kind TEXT NOT NULL DEFAULT 'local',
                pid INTEGER NOT NULL DEFAULT -1,
                state TEXT NOT NULL DEFAULT 'detached',
                created_at TEXT NOT NULL,
                last_attached_at TEXT NOT NULL
            );

            CREATE INDEX idx_pty_sessions_state ON pty_sessions(state);
            """),

        (3, """
            CREATE TABLE ui_preferences (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """),

        (4, """
            ALTER TABLE desktops ADD COLUMN layout_json TEXT;
            """),

        // Inline PTY sessions are spawned inside an execution block, not as desktop
        // processes, so desktop_processes never recorded them and a reload dropped the
        // tile even though the session server still owned the session. This table is
        // the desktop → live-PTY-session linkage restore needs to reattach them.
        (5, """
            CREATE TABLE desktop_pty_sessions (
                session_id TEXT PRIMARY KEY,
                desktop_id TEXT NOT NULL REFERENCES desktops(id) ON DELETE CASCADE,
                owner_process_id TEXT,
                command TEXT NOT NULL,
                source_kind TEXT,
                source_uri TEXT,
                created_at TEXT NOT NULL
            );

            CREATE INDEX idx_desktop_pty_sessions_desktop ON desktop_pty_sessions(desktop_id);
            """),

        // Agent chats (/acp, /claude) survive a GUI restart the same way inline PTYs do, so the
        // desktop -> live-session linkage restore needs is the same one. `kind` is what tells the
        // restore path which id-space a row belongs to; existing rows default to 'pty', which is
        // what every row written before this migration was.
        (6, """
            ALTER TABLE desktop_pty_sessions ADD COLUMN kind TEXT NOT NULL DEFAULT 'pty';
            """),

        // Which daemon owned the session. Nullable on purpose: rows written before this migration
        // have no answer, and restore treats "unknown" as "cannot prove a restart", which keeps
        // the old forget-on-missing behaviour for them rather than resurrecting stale tiles.
        (7, """
            ALTER TABLE desktop_pty_sessions ADD COLUMN daemon_instance_id TEXT;
            """),

        // The table had outgrown its name. It never held only PTY sessions — agent chats moved in
        // at migration 6 — and the third tenant, widget panels, is not a session at all: it has no
        // session id to key on, no command, and no daemon that owns it. It is a *binding* (which
        // repository, on which host) that restore re-establishes.
        //
        // So the concept is renamed to what it always was: a desktop ATTACHMENT — something a
        // desktop displays that restore must bring back. `attachment_id` replaces `session_id`
        // because only some kinds have one, `command` becomes nullable for the same reason, and
        // `payload_json` carries whatever a kind needs beyond the shared five.
        //
        // SQLite cannot relax NOT NULL or rename a primary key in place, so this is a rebuild.
        // The copy is a straight column mapping — no JSON is constructed in SQL, which keeps the
        // migration free of both a JSON1 dependency and any quoting hazard in `command`.
        (8, """
            CREATE TABLE desktop_attachments (
                attachment_id TEXT PRIMARY KEY,
                desktop_id TEXT NOT NULL REFERENCES desktops(id) ON DELETE CASCADE,
                kind TEXT NOT NULL DEFAULT 'pty',
                owner_process_id TEXT,
                command TEXT,
                source_kind TEXT,
                source_uri TEXT,
                daemon_instance_id TEXT,
                payload_json TEXT,
                created_at TEXT NOT NULL
            );

            INSERT INTO desktop_attachments
                (attachment_id, desktop_id, kind, owner_process_id, command,
                 source_kind, source_uri, daemon_instance_id, payload_json, created_at)
            SELECT session_id, desktop_id, kind, owner_process_id, command,
                   source_kind, source_uri, daemon_instance_id, NULL, created_at
            FROM desktop_pty_sessions;

            DROP TABLE desktop_pty_sessions;

            CREATE INDEX idx_desktop_attachments_desktop ON desktop_attachments(desktop_id);
            """),

        // Detaching a desktop is not closing it. Closing a tab used to DELETE the desktop, which
        // left its sessions running in the daemon with nothing left pointing at them — work you
        // could neither see nor stop. A detached desktop keeps every row it had and simply stops
        // being a tab, so it can be reattached; shutting one down is the separate, deliberate act
        // that ends its work.
        //
        // A timestamp rather than a flag: the reconnect list wants to say how long ago, and
        // "detached" is exactly "has a detach time".
        (9, """
            ALTER TABLE desktops ADD COLUMN detached_at TEXT;
            """),

        // A desktop-level PTY process was recorded with no way to find it again: no daemon process
        // id, no daemon instance, no session key. Restore could neither reattach it nor prove it
        // gone, so it either deleted the row on every reload (a failed reattach deleting state) or
        // kept it as an inert tile forever. These are the same three facts an inline PTY attachment
        // carries (its id, `daemon_instance_id`, and its owner's session), so restore can run the
        // same verdict on both. All nullable: a pre-migration row has no answer, and restore keeps
        // treating it as it did.
        (10, """
            ALTER TABLE desktop_processes ADD COLUMN daemon_process_id TEXT;
            ALTER TABLE desktop_processes ADD COLUMN daemon_instance_id TEXT;
            ALTER TABLE desktop_processes ADD COLUMN session_key TEXT;
            """),

        // A desktop-level PTY's arguments. `command` alone could not restart a tile faithfully:
        // the args were dropped at creation and restore re-split the command on whitespace. A
        // JSON string array, so a quoted argument survives. Additive and nullable � an older row
        // reads as "no args recorded" � because a table-rebuilding migration is what once left the
        // installed build unable to read the database.
        (11, """
            ALTER TABLE desktop_processes ADD COLUMN args_json TEXT;
            """),

        // What was live and blocked in a desktop when it was closed, by kind, so the Closed-here
        // row can say "1 agent was working" about a desktop whose children are no longer in the
        // page's memory. A JSON object the layout keeps opaque to SQL. Additive and nullable: a
        // desktop detached before this reads as "no summary recorded".
        (12, """
            ALTER TABLE desktops ADD COLUMN close_summary_json TEXT;
            """),

        // Stamped preference rows (the rail's thread marks): a conditional write decided by the
        // stored row's incarnation, turn and revision, delete as a tombstone, re-key, and an
        // incremental list by sequence. See SessionStore.UiPreferenceRows.cs. Additive and
        // nullable: a row written by the plain set has none of these and reads as before.
        // The CREATE is a no-op on every real database (migration 3 made the table); it keeps a
        // database assembled by hand at an older version — as the schema tests do — upgradable.
        (13, """
            CREATE TABLE IF NOT EXISTS ui_preferences (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            ALTER TABLE ui_preferences ADD COLUMN inc TEXT;
            ALTER TABLE ui_preferences ADD COLUMN turn INTEGER;
            ALTER TABLE ui_preferences ADD COLUMN rev INTEGER;
            ALTER TABLE ui_preferences ADD COLUMN writer TEXT;
            ALTER TABLE ui_preferences ADD COLUMN seq INTEGER;
            ALTER TABLE ui_preferences ADD COLUMN deleted_at TEXT;
            ALTER TABLE ui_preferences ADD COLUMN moved_to TEXT;
            CREATE TABLE ui_preference_seq (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                value INTEGER NOT NULL
            );
            INSERT INTO ui_preference_seq (id, value) VALUES (1, 0);
            """),

        // Where a desktop process is shown: a pane or the drawer (the dock), and a pinned pane size.
        // It lived in the GUI's `dock.docked` preference, which no daemon — and so no CLI — could
        // read or set. A JSON object kept opaque to SQL, like args_json. Additive and nullable: an
        // older row reads as "never placed", which is a pane.
        (14, """
            ALTER TABLE desktop_processes ADD COLUMN placement_json TEXT;
            """),

        // A process's tags (docs/features/events.md), mirrored by the daemon so a restart keeps
        // them. A JSON string array, opaque to SQL like args_json. Additive and nullable: an older
        // row has no tags.
        (15, """
            ALTER TABLE desktop_processes ADD COLUMN tags_json TEXT;
            """),

        // Paired web devices (docs/design/web-client/DESIGN.md, W3): the phones and browsers the web
        // host (beagle-web) lets in. A new table, so an older build simply never reads it. The public
        // key is a JWK (P-256); nothing secret is stored. See SessionStore.WebDevices.cs.
        (16, """
            CREATE TABLE web_devices (
                id TEXT PRIMARY KEY,
                label TEXT NOT NULL,
                public_key_jwk TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                scopes TEXT NOT NULL,
                created_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                revoked_at TEXT,
                revoked_reason TEXT
            );
            """),

        // Web Push subscriptions (docs/design/web-client/DESIGN.md, W6): at most one per paired device (a
        // device is one browser, and a browser has one subscription per service worker). A new table, so an
        // older build never reads it. Deleted with its device (revoke, expiry) and on a 404/410 from its push
        // service. See SessionStore.WebPush.cs.
        (17, """
            CREATE TABLE web_push_subscriptions (
                device_id TEXT PRIMARY KEY,
                endpoint TEXT NOT NULL,
                p256dh TEXT NOT NULL,
                auth TEXT NOT NULL,
                vapid_key_id TEXT NOT NULL,
                include_name INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                last_ok_at TEXT,
                failures INTEGER NOT NULL DEFAULT 0,
                last_status INTEGER,
                last_failed_at TEXT
            );
            """),

        // WebAuthn credentials (docs/design/web-client/DESIGN.md, approvals): the platform authenticator a paired
        // device registered so its user can approve a consent card with Face ID or a fingerprint. One per device
        // (a re-registration replaces it), deleted with its device (revoke, expiry). Only public material: the
        // credential id, its COSE public key, the RP ID it is bound to and its signature counter. A new table, so an
        // older build never reads it. See SessionStore.WebAuthnCredentials.cs.
        (18, """
            CREATE TABLE web_device_credentials (
                device_id TEXT PRIMARY KEY,
                credential_id TEXT NOT NULL,
                public_key_cose TEXT NOT NULL,
                alg INTEGER NOT NULL,
                rp_id TEXT NOT NULL,
                sign_count INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                last_used_at TEXT
            );
            """),

        // Where a process's name came from: 'user' (chosen) or 'auto' (the line it was launched
        // under). The Desktops rail and the dock lead with a chosen name, and with the project for
        // an auto one; comparing the name with the command could not tell them apart once an alias
        // made the command differ from what was typed. Additive and nullable: an older row has none.
        (19, """
            ALTER TABLE desktop_processes ADD COLUMN name_source TEXT;
            """),

        // Where a process was last seen working: its directory and repository, as its host's daemon
        // last reported them. A terminal whose host is down keeps its project in the Projects lens
        // instead of falling to "Unknown repository". Additive and nullable: an older row has none.
        (20, """
            ALTER TABLE desktop_processes ADD COLUMN place_json TEXT;
            """),

        // A profile the user pinned: its host is listed in the rail whether or not anything is open
        // on it or connected to it. Opt-in, so an existing profile changes nothing.
        (21, """
            ALTER TABLE connection_profiles ADD COLUMN always_show INTEGER NOT NULL DEFAULT 0;
            """),

        // The CLI frame (docs/features/cli.md): each desktop has exactly one console, its CLI, which
        // owns one shell per machine. `is_cli` marks the CLI row (LayoutService.Load assigns it once
        // per desktop); `console_of` marks a machine shell with the CLI it belongs to; `console_json`
        // holds the CLI's machines (sticky numbers), target and shell; `console_next_seq` is the next
        // acceptance number, bumped only by SessionStore.AcceptConsoleCommand so the upsert never
        // writes it back stale. `console_queue` holds accepted commands (durable waiting rows), keyed
        // by (console, requestId) so a retry gets the same row; `console_moved` records where an item
        // a console started went. All additive and nullable: an older build reads none of it and its
        // upsert (which names its own columns only) leaves it alone.
        (22, """
            ALTER TABLE desktop_processes ADD COLUMN is_cli INTEGER;
            ALTER TABLE desktop_processes ADD COLUMN console_of TEXT;
            ALTER TABLE desktop_processes ADD COLUMN console_json TEXT;
            ALTER TABLE desktop_processes ADD COLUMN console_next_seq INTEGER;
            CREATE TABLE console_queue (
                console_id TEXT NOT NULL,
                request_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                host_key TEXT NOT NULL,
                command TEXT NOT NULL,
                place TEXT NOT NULL,
                state TEXT NOT NULL,
                execution_id TEXT,
                reason TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (console_id, request_id)
            );
            CREATE INDEX idx_console_queue_seq ON console_queue(console_id, seq);
            CREATE TABLE console_moved (
                daemon_process_id TEXT PRIMARY KEY,
                console_id TEXT NOT NULL,
                execution_id TEXT,
                host_key TEXT,
                seq INTEGER,
                name TEXT,
                place_json TEXT NOT NULL,
                pending_json TEXT,
                ended_at TEXT,
                ended_how TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX idx_console_moved_console ON console_moved(console_id);
            """),

        // A dispatch lease on an accepted command (docs/features/cli.md): a window claims a waiting row as
        // `dispatching` until `lease_until` BEFORE it runs it, then marks it started. A window that dies between the
        // two leaves a lease that expires into `unknown` — never a silent second run. Additive and nullable.
        (23, """
            ALTER TABLE console_queue ADD COLUMN lease_until TEXT;
            ALTER TABLE console_queue ADD COLUMN dispatcher_id TEXT;
            """),

        // A desktop's home machine (core-state UI, Decision 3): the host of its first terminal, fixed when that terminal
        // is added and changed only by the user. It used to be derived from whichever terminal was first NOW, so the
        // machine chips on every tile flipped when that terminal closed. Additive and nullable: the column starts empty
        // and LayoutService.Load backfills each desktop once from its oldest surviving terminal (the old derivation),
        // writing it with SetDesktopHomeHost. An older build's upsert names its own columns and leaves it alone.
        (24, """
            ALTER TABLE desktops ADD COLUMN home_host_key TEXT;
            """),
    ];
}
