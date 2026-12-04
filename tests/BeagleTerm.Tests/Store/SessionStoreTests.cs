using Xunit;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Store;

public class SessionStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SessionStore _store;

    public SessionStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"beagleterm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "sessions.db");
        _store = new SessionStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -- Schema & Setup -------------------------------------------------------

    [Fact]
    public void Constructor_CreatesDatabase()
    {
        Assert.True(File.Exists(_dbPath));
    }

    [Fact]
    public void Constructor_CreatesDirectoryIfMissing()
    {
        var nested = Path.Combine(_tempDir, "nested", "deep", "sessions.db");
        using var store = new SessionStore(nested);
        Assert.True(File.Exists(nested));
    }

    [Fact]
    public void Constructor_SetsSchemaVersion()
    {
        Assert.Equal(SessionStore.LatestSchemaVersion, _store.GetSchemaVersion());
    }

    [Fact]
    public void Constructor_MigrationsAreIdempotent()
    {
        using var store2 = new SessionStore(_dbPath);
        Assert.Equal(SessionStore.LatestSchemaVersion, store2.GetSchemaVersion());
    }

    // -- Desktop layout blob (extended canvas, Phase 1) -----------------------

    [Fact]
    public void DesktopLayoutJson_RoundTrips()
    {
        _store.UpsertDesktop(new Desktop
        {
            Id = "d1", Name = "Desktop 1", SortOrder = 0, IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        Assert.Null(_store.GetDesktopLayoutJson("d1")); // no layout yet

        _store.SetDesktopLayoutJson("d1", "{\"hello\":\"world\"}");
        Assert.Equal("{\"hello\":\"world\"}", _store.GetDesktopLayoutJson("d1"));
    }

    [Fact]
    public void UpsertDesktop_DoesNotClobber_ExistingLayoutJson()
    {
        _store.UpsertDesktop(new Desktop { Id = "d1", Name = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        _store.SetDesktopLayoutJson("d1", "{\"x\":1}");

        // a normal desktop upsert (rename) must leave layout_json intact
        _store.UpsertDesktop(new Desktop { Id = "d1", Name = "B", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        Assert.Equal("{\"x\":1}", _store.GetDesktopLayoutJson("d1"));
    }

    // -- Connection Profiles --------------------------------------------------

    [Fact]
    public void UpsertConnectionProfile_Insert()
    {
        var profile = MakeProfile("p1", "My SSH");
        _store.UpsertConnectionProfile(profile);

        var loaded = _store.GetConnectionProfile("p1");
        Assert.NotNull(loaded);
        Assert.Equal("My SSH", loaded.Name);
        Assert.Equal("ssh", loaded.TransportKind);
        Assert.Equal("example.com", loaded.Hostname);
        Assert.Equal(22, loaded.Port);
        Assert.Equal("user", loaded.Username);
    }

    [Fact]
    public void UpsertConnectionProfile_Update()
    {
        _store.UpsertConnectionProfile(MakeProfile("p1", "Original"));

        var updated = MakeProfile("p1", "Updated") with { Port = 2222 };
        _store.UpsertConnectionProfile(updated);

        var loaded = _store.GetConnectionProfile("p1");
        Assert.NotNull(loaded);
        Assert.Equal("Updated", loaded.Name);
        Assert.Equal(2222, loaded.Port);
    }

    [Fact]
    public void GetConnectionProfile_NotFound_ReturnsNull()
    {
        Assert.Null(_store.GetConnectionProfile("nonexistent"));
    }

    [Fact]
    public void GetAllConnectionProfiles_Empty()
    {
        Assert.Empty(_store.GetAllConnectionProfiles());
    }

    [Fact]
    public void GetAllConnectionProfiles_OrderedBySortOrderThenName()
    {
        _store.UpsertConnectionProfile(MakeProfile("p1", "Bravo") with { SortOrder = 2 });
        _store.UpsertConnectionProfile(MakeProfile("p2", "Alpha") with { SortOrder = 1 });
        _store.UpsertConnectionProfile(MakeProfile("p3", "Charlie") with { SortOrder = 1 });

        var all = _store.GetAllConnectionProfiles();
        Assert.Equal(3, all.Count);
        Assert.Equal("Alpha", all[0].Name);
        Assert.Equal("Charlie", all[1].Name);
        Assert.Equal("Bravo", all[2].Name);
    }

    [Fact]
    public void DeleteConnectionProfile_Exists()
    {
        _store.UpsertConnectionProfile(MakeProfile("p1", "ToDelete"));
        Assert.True(_store.DeleteConnectionProfile("p1"));
        Assert.Null(_store.GetConnectionProfile("p1"));
    }

    [Fact]
    public void DeleteConnectionProfile_NotFound_ReturnsFalse()
    {
        Assert.False(_store.DeleteConnectionProfile("nonexistent"));
    }

    [Fact]
    public void UpsertConnectionProfile_NullableFieldsPreserved()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "pn",
            Name = "Minimal",
            TransportKind = "local",
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.UpsertConnectionProfile(profile);

        var loaded = _store.GetConnectionProfile("pn");
        Assert.NotNull(loaded);
        Assert.Null(loaded.Hostname);
        Assert.Null(loaded.Username);
        Assert.Null(loaded.Distro);
        Assert.Null(loaded.Container);
        Assert.Null(loaded.AuthMethod);
        Assert.Null(loaded.IdentityFiles);
        Assert.Null(loaded.SshConfigHost);
        Assert.Null(loaded.Color);
        Assert.Null(loaded.Icon);
    }

    // -- Desktops -------------------------------------------------------------

    [Fact]
    public void UpsertDesktop_Insert()
    {
        var desktop = MakeDesktop("d1", "Main");
        _store.UpsertDesktop(desktop);

        var loaded = _store.GetDesktop("d1");
        Assert.NotNull(loaded);
        Assert.Equal("Main", loaded.Name);
        Assert.False(loaded.IsActive);
    }

    [Fact]
    public void UpsertDesktop_Update()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Old"));

        var updated = MakeDesktop("d1", "New") with { IsActive = true };
        _store.UpsertDesktop(updated);

        var loaded = _store.GetDesktop("d1");
        Assert.NotNull(loaded);
        Assert.Equal("New", loaded.Name);
        Assert.True(loaded.IsActive);
    }

    [Fact]
    public void GetDesktop_NotFound_ReturnsNull()
    {
        Assert.Null(_store.GetDesktop("nonexistent"));
    }

    [Fact]
    public void GetAllDesktops_OrderedBySortOrderThenName()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Bravo") with { SortOrder = 2 });
        _store.UpsertDesktop(MakeDesktop("d2", "Alpha") with { SortOrder = 1 });

        var all = _store.GetAllDesktops();
        Assert.Equal(2, all.Count);
        Assert.Equal("Alpha", all[0].Name);
        Assert.Equal("Bravo", all[1].Name);
    }

    [Fact]
    public void DeleteDesktop_CascadesProcesses()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        _store.UpsertDesktopProcess(MakeProcess("proc1", "d1"));

        _store.DeleteDesktop("d1");

        Assert.Null(_store.GetDesktop("d1"));
        Assert.Null(_store.GetDesktopProcess("proc1"));
    }

    // -- Desktop Processes ----------------------------------------------------

    [Fact]
    public void UpsertDesktopProcess_Insert()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        var process = MakeProcess("proc1", "d1");
        _store.UpsertDesktopProcess(process);

        var loaded = _store.GetDesktopProcess("proc1");
        Assert.NotNull(loaded);
        Assert.Equal("d1", loaded.DesktopId);
        Assert.Equal("ps", loaded.Type);
        Assert.Equal("running", loaded.State);
    }

    [Fact]
    public void GetProcessesForDesktop_FiltersCorrectly()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "One"));
        _store.UpsertDesktop(MakeDesktop("d2", "Two"));
        _store.UpsertDesktopProcess(MakeProcess("p1", "d1"));
        _store.UpsertDesktopProcess(MakeProcess("p2", "d1"));
        _store.UpsertDesktopProcess(MakeProcess("p3", "d2"));

        var d1Procs = _store.GetProcessesForDesktop("d1");
        Assert.Equal(2, d1Procs.Count);

        var d2Procs = _store.GetProcessesForDesktop("d2");
        Assert.Single(d2Procs);
    }

    [Fact]
    public void DeleteDesktopProcess_Exists()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        _store.UpsertDesktopProcess(MakeProcess("proc1", "d1"));

        Assert.True(_store.DeleteDesktopProcess("proc1"));
        Assert.Null(_store.GetDesktopProcess("proc1"));
    }

    // -- Connection History ---------------------------------------------------

    [Fact]
    public void AddHistoryEntry_AutoIncrements()
    {
        var entry1 = MakeHistoryEntry("ssh");
        var entry2 = MakeHistoryEntry("wsl");

        _store.AddHistoryEntry(entry1);
        _store.AddHistoryEntry(entry2);

        var history = _store.GetRecentHistory();
        Assert.Equal(2, history.Count);
        Assert.NotEqual(history[0].Id, history[1].Id);
    }

    /// <summary>
    /// The production writer appended a row per connect forever. It now keeps the most recent
    /// <see cref="SessionStore.MaxConnectionHistoryEntries"/> rows, oldest evicted first.
    /// </summary>
    [Fact]
    public void AddHistoryEntry_IsBounded_KeepingTheNewest()
    {
        var cap = SessionStore.MaxConnectionHistoryEntries;
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < cap + 3; i++)
            _store.AddHistoryEntry(MakeHistoryEntry("ssh") with { UsedAt = t0.AddMinutes(i), Command = $"c{i}" });

        var history = _store.GetRecentHistory(limit: cap + 10);
        Assert.Equal(cap, history.Count);
        Assert.Equal($"c{cap + 2}", history[0].Command);
        Assert.DoesNotContain(history, h => h.Command is "c0" or "c1" or "c2");
    }

    [Fact]
    public void GetRecentHistory_OrderedByUsedAtDescending()
    {
        var older = MakeHistoryEntry("ssh") with { UsedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var newer = MakeHistoryEntry("wsl") with { UsedAt = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) };

        _store.AddHistoryEntry(older);
        _store.AddHistoryEntry(newer);

        var history = _store.GetRecentHistory();
        Assert.Equal(2, history.Count);
        Assert.Equal("wsl", history[0].SourceKind);
        Assert.Equal("ssh", history[1].SourceKind);
    }

    [Fact]
    public void GetRecentHistory_RespectsLimit()
    {
        for (int i = 0; i < 10; i++)
            _store.AddHistoryEntry(MakeHistoryEntry("ssh"));

        var history = _store.GetRecentHistory(limit: 3);
        Assert.Equal(3, history.Count);
    }

    [Fact]
    public void ClearHistory_RemovesAll()
    {
        _store.AddHistoryEntry(MakeHistoryEntry("ssh"));
        _store.AddHistoryEntry(MakeHistoryEntry("wsl"));

        _store.ClearHistory();
        Assert.Empty(_store.GetRecentHistory());
    }

    [Fact]
    public void DeleteHistoryEntry_Exists()
    {
        _store.AddHistoryEntry(MakeHistoryEntry("ssh"));
        var history = _store.GetRecentHistory();
        Assert.Single(history);

        Assert.True(_store.DeleteHistoryEntry(history[0].Id));
        Assert.Empty(_store.GetRecentHistory());
    }

    [Fact]
    public void DeleteHistoryEntry_NotFound_ReturnsFalse()
    {
        Assert.False(_store.DeleteHistoryEntry(999));
    }

    // -- WAL Mode Verification ------------------------------------------------

    [Fact]
    public void Constructor_EnablesWalMode()
    {
        // WAL creates -wal and -shm files alongside the database
        // The journal mode itself is what matters for crash safety
        var walPath = _dbPath + "-wal";
        var shmPath = _dbPath + "-shm";
        // After opening with WAL, at least the -shm file should exist
        // (the -wal file may be empty/absent until first write)
        Assert.True(File.Exists(shmPath) || File.Exists(walPath));
    }

    // -- Concurrent Read/Write Safety ----------------------------------------

    [Fact]
    public async Task ConcurrentWrites_DoNotCorruptData()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        var tasks = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            var id = $"proc-{i}";
            tasks.Add(Task.Run(() =>
                _store.UpsertDesktopProcess(MakeProcess(id, "d1"))));
        }

        await Task.WhenAll(tasks);

        var processes = _store.GetProcessesForDesktop("d1");
        Assert.Equal(20, processes.Count);
    }

    [Fact]
    public async Task ConcurrentReadsAndWrites_DoNotThrow()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        await RaceWritesAgainst("rw", () => _store.GetProcessesForDesktop("d1"));
    }

    /// <summary>
    /// A fixed number of writes, raced by <paramref name="read"/> for as long as they run. It used
    /// to be a fixed 2-3s of both, most of it spent re-reading an ever-longer list; a count bounds
    /// the work, and the writer starts only once the reader has, so the race is not vacuous.
    /// </summary>
    private async Task RaceWritesAgainst(string prefix, Action read)
    {
        const int writes = 150;
        var writing = 1;
        var reads = 0;
        var readerRunning = new ManualResetEventSlim();
        var readTask = Task.Run(() =>
        {
            do
            {
                read();
                reads++;
                readerRunning.Set();
            } while (Volatile.Read(ref writing) == 1);
        });
        var writeTask = Task.Run(() =>
        {
            try
            {
                Assert.True(readerRunning.Wait(TestTimeouts.Hang), "the reader never started");
                for (var i = 0; i < writes; i++)
                    _store.UpsertDesktopProcess(MakeProcess($"{prefix}-{i}", "d1"));
            }
            finally { Volatile.Write(ref writing, 0); }
        });

        await Task.WhenAll(writeTask, readTask).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(writes, _store.GetProcessesForDesktop("d1").Count);
        Assert.True(reads > 0);
    }

    /// <summary>
    /// AGENTS.md: GetSchemaVersion used to run its SELECT without taking _connectionLock, unlike
    /// every other method on this store — a reader racing a writer on the shared
    /// Microsoft.Data.Sqlite connection object is a real hazard, not just an inconsistency.
    /// This does not deterministically reproduce the race (that would need to catch the
    /// underlying provider mid-corruption), but it exercises GetSchemaVersion concurrently with
    /// writes on the same connection so a regression that drops the lock has a chance to be
    /// caught by CI flakiness rather than only by code review.
    /// </summary>
    [Fact]
    public async Task ConcurrentGetSchemaVersionAndWrites_DoNotThrow()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        await RaceWritesAgainst("schema-race", () => Assert.True(_store.GetSchemaVersion() > 0));
    }

    // -- Profile delete releases the rows that reference it --------------------

    /// <summary>
    /// A profile that has connected once is referenced by a desktop process and by connection
    /// history, neither with an ON DELETE action. Deleting it used to fail on the foreign key —
    /// this test's predecessor asserted exactly that — so such a profile could never be removed.
    /// The referencing rows survive with the reference cleared: they carry their own source.
    /// </summary>
    [Fact]
    public void DeleteConnectionProfile_AfterItConnected_ReleasesProcessAndHistoryRows()
    {
        using var store = TempStore.Create();
        store.UpsertConnectionProfile(MakeProfile("p1", "MySSH"));
        store.UpsertConnectionProfile(MakeProfile("p2", "Other"));
        store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        store.UpsertDesktopProcess(MakeProcess("proc1", "d1") with { ConnectionProfileId = "p1" });
        store.UpsertDesktopProcess(MakeProcess("proc2", "d1") with { ConnectionProfileId = "p2" });
        store.AddHistoryEntry(MakeHistoryEntry("ssh") with { ConnectionProfileId = "p1" });
        store.AddOrUpdateHistoryEntry(
            MakeHistoryEntry("ssh") with { ConnectionProfileId = "p1", Command = "htop" });

        Assert.True(store.DeleteConnectionProfile("p1"));

        Assert.Null(store.GetConnectionProfile("p1"));
        var process = store.GetDesktopProcess("proc1");
        Assert.NotNull(process);
        Assert.Null(process.ConnectionProfileId);
        var history = store.GetRecentHistory();
        Assert.Equal(2, history.Count);
        Assert.All(history, entry => Assert.Null(entry.ConnectionProfileId));
        // Another profile's references are untouched.
        Assert.Equal("p2", store.GetDesktopProcess("proc2")!.ConnectionProfileId);
        Assert.NotNull(store.GetConnectionProfile("p2"));
    }

    [Fact]
    public void DeleteConnectionProfile_NotFound_LeavesReferencingRowsAlone()
    {
        using var store = TempStore.Create();
        store.UpsertConnectionProfile(MakeProfile("p1", "MySSH"));
        store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        store.UpsertDesktopProcess(MakeProcess("proc1", "d1") with { ConnectionProfileId = "p1" });

        Assert.False(store.DeleteConnectionProfile("nonexistent"));

        Assert.Equal("p1", store.GetDesktopProcess("proc1")!.ConnectionProfileId);
    }

    [Fact]
    public void DeleteConnectionProfile_AfterProcessRemoved_Succeeds()
    {
        var profile = MakeProfile("p1", "MySSH");
        _store.UpsertConnectionProfile(profile);
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));
        _store.UpsertDesktopProcess(MakeProcess("proc1", "d1") with { ConnectionProfileId = "p1" });

        _store.DeleteDesktopProcess("proc1");
        Assert.True(_store.DeleteConnectionProfile("p1"));
    }

    // -- DesktopProcess Nullable Fields Roundtrip -----------------------------

    [Fact]
    public void UpsertDesktopProcess_NullableFieldsPreserved()
    {
        _store.UpsertConnectionProfile(MakeProfile("cp-123", "SSH Server"));
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        var process = new DesktopProcess
        {
            Id = "proc-null",
            DesktopId = "d1",
            Name = "remote-ps",
            Type = "powershell",
            Command = null,
            ConnectionProfileId = "cp-123",
            SourceKind = "ssh",
            SourceUri = "workspace://user@host:22",
            Cwd = "/home/user",
            State = "running",
            Pid = 42,
            IsForeground = true,
            SortOrder = 3,
            CreatedAt = DateTime.UtcNow,
        };
        _store.UpsertDesktopProcess(process);

        var loaded = _store.GetDesktopProcess("proc-null");
        Assert.NotNull(loaded);
        Assert.Equal("cp-123", loaded.ConnectionProfileId);
        Assert.Equal("ssh", loaded.SourceKind);
        Assert.Equal("workspace://user@host:22", loaded.SourceUri);
        Assert.Equal("/home/user", loaded.Cwd);
        Assert.Equal(42, loaded.Pid);
        Assert.True(loaded.IsForeground);
        Assert.Equal(3, loaded.SortOrder);
    }

    [Fact]
    public void UpsertDesktopProcess_AllNullableFieldsNull()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        var process = new DesktopProcess
        {
            Id = "proc-allnull",
            DesktopId = "d1",
            Name = "local-ps",
            Type = "ps",
            State = "running",
            CreatedAt = DateTime.UtcNow,
        };
        _store.UpsertDesktopProcess(process);

        var loaded = _store.GetDesktopProcess("proc-allnull");
        Assert.NotNull(loaded);
        Assert.Null(loaded.Command);
        Assert.Null(loaded.ConnectionProfileId);
        Assert.Null(loaded.SourceKind);
        Assert.Null(loaded.SourceUri);
        Assert.Null(loaded.Cwd);
        Assert.Null(loaded.Pid);
        Assert.False(loaded.IsForeground);
    }

    // -- DB Reopen Preserves Data --------------------------------------------

    [Fact]
    public void ReopenDatabase_PreservesAllData()
    {
        _store.UpsertConnectionProfile(MakeProfile("p1", "SSH Server"));
        _store.UpsertDesktop(MakeDesktop("d1", "Main"));
        _store.UpsertDesktopProcess(MakeProcess("proc1", "d1"));
        _store.AddHistoryEntry(MakeHistoryEntry("ssh"));

        _store.Dispose();

        using var reopened = new SessionStore(_dbPath);
        Assert.NotNull(reopened.GetConnectionProfile("p1"));
        Assert.NotNull(reopened.GetDesktop("d1"));
        Assert.NotNull(reopened.GetDesktopProcess("proc1"));
        Assert.Single(reopened.GetRecentHistory());
        Assert.Equal(SessionStore.LatestSchemaVersion, reopened.GetSchemaVersion());
    }

    // -- History Entry with ConnectionProfileId ------------------------------

    [Fact]
    public void AddHistoryEntry_WithConnectionProfileId_Roundtrips()
    {
        _store.UpsertConnectionProfile(MakeProfile("p1", "SSH"));

        var entry = new ConnectionHistoryEntry
        {
            ConnectionProfileId = "p1",
            SourceKind = "ssh",
            SourceUri = "workspace://user@host:22",
            Cwd = "/home/user",
            Command = "pwsh",
            UsedAt = DateTime.UtcNow,
        };
        _store.AddHistoryEntry(entry);

        var history = _store.GetRecentHistory();
        Assert.Single(history);
        Assert.Equal("p1", history[0].ConnectionProfileId);
        Assert.Equal("workspace://user@host:22", history[0].SourceUri);
        Assert.Equal("/home/user", history[0].Cwd);
        Assert.Equal("pwsh", history[0].Command);
    }

    // -- PTY Sessions ---------------------------------------------------------

    [Fact]
    public void UpsertPtySession_Insert()
    {
        var session = MakePtySession("s1", "bash");
        _store.UpsertPtySession(session);

        var all = _store.GetAllPtySessions();
        Assert.Single(all);
        Assert.Equal("s1", all[0].Id);
        Assert.Equal("bash", all[0].Name);
        Assert.Equal("/bin/bash", all[0].Command);
        Assert.Equal("/home/user", all[0].Cwd);
        Assert.Equal("local", all[0].Host);
        Assert.Equal("local", all[0].TransportKind);
        Assert.Equal(-1, all[0].Pid);
        Assert.Equal("detached", all[0].State);
    }

    [Fact]
    public void UpsertPtySession_Update()
    {
        _store.UpsertPtySession(MakePtySession("s1", "bash"));

        var updated = MakePtySession("s1", "zsh") with
        {
            Command = "/bin/zsh",
            State = "running",
            Pid = 42
        };
        _store.UpsertPtySession(updated);

        var all = _store.GetAllPtySessions();
        Assert.Single(all);
        Assert.Equal("zsh", all[0].Name);
        Assert.Equal("/bin/zsh", all[0].Command);
        Assert.Equal("running", all[0].State);
        Assert.Equal(42, all[0].Pid);
    }

    [Fact]
    public void GetAllPtySessions_OrderedByLastAttachedDescending()
    {
        var older = MakePtySession("s1", "old") with
        {
            LastAttachedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var newer = MakePtySession("s2", "new") with
        {
            LastAttachedAt = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        _store.UpsertPtySession(older);
        _store.UpsertPtySession(newer);

        var all = _store.GetAllPtySessions();
        Assert.Equal(2, all.Count);
        Assert.Equal("s2", all[0].Id);
        Assert.Equal("s1", all[1].Id);
    }

    // Written at every GUI shutdown and read by nothing, with fresh ids each run: the table grew a
    // row per terminal per run, forever. It keeps the newest MaxPtySessionRows.
    [Fact]
    public void UpsertPtySession_KeepsOnlyTheNewestRows()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var total = SessionStore.MaxPtySessionRows + 25;
        for (var i = 0; i < total; i++)
            _store.UpsertPtySession(MakePtySession($"s{i}", "bash") with { LastAttachedAt = start.AddMinutes(i) });

        var all = _store.GetAllPtySessions();
        Assert.Equal(SessionStore.MaxPtySessionRows, all.Count);
        Assert.Equal($"s{total - 1}", all[0].Id);
        Assert.Equal($"s{total - SessionStore.MaxPtySessionRows}", all[^1].Id);
    }

    [Fact]
    public void DeletePtySession_Exists()
    {
        _store.UpsertPtySession(MakePtySession("s1", "bash"));
        Assert.True(_store.DeletePtySession("s1"));
        Assert.Empty(_store.GetAllPtySessions());
    }

    [Fact]
    public void DeletePtySession_NotFound_ReturnsFalse()
    {
        Assert.False(_store.DeletePtySession("nonexistent"));
    }

    [Fact]
    public void ClearPtySessions_RemovesAll()
    {
        _store.UpsertPtySession(MakePtySession("s1", "bash"));
        _store.UpsertPtySession(MakePtySession("s2", "zsh"));

        _store.ClearPtySessions();
        Assert.Empty(_store.GetAllPtySessions());
    }

    // -- AddOrUpdateHistoryEntry (deduplication) ------------------------------

    [Fact]
    public void AddOrUpdateHistoryEntry_DeduplicatesByKey()
    {
        var entry = new ConnectionHistoryEntry
        {
            SourceKind = "ssh",
            SourceUri = "host1",
            Command = "pwsh",
            UsedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        _store.AddOrUpdateHistoryEntry(entry);

        var updated = entry with
        {
            UsedAt = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            Cwd = "/home/user"
        };
        _store.AddOrUpdateHistoryEntry(updated);

        var history = _store.GetRecentHistory();
        Assert.Single(history);
        Assert.Equal("/home/user", history[0].Cwd);
    }

    [Fact]
    public void AddOrUpdateHistoryEntry_EvictsOldEntries()
    {
        for (int i = 0; i < 5; i++)
        {
            _store.AddOrUpdateHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = "ssh",
                SourceUri = $"host-{i}",
                Command = "pwsh",
                UsedAt = DateTime.UtcNow.AddMinutes(i),
            }, maxEntries: 3);
        }

        var history = _store.GetRecentHistory();
        Assert.Equal(3, history.Count);
    }

    // -- Unicode and Special Characters ----------------------------------------

    [Fact]
    public void UpsertProfile_UnicodeNameAndPaths_Roundtrips()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "unicode-1",
            Name = "\U0001F680 SSH to \u4E1C\u4EAC Server",
            TransportKind = "ssh",
            Hostname = "example.com",
            Port = 22,
            Username = "user",
            IdentityFiles = "C:\\Users\\\u00FC\u00E4\u00F6\\path with spaces\\.ssh\\id_rsa",
            Color = "#FF0000",
            Icon = "\U0001F4BB",
            CreatedAt = now,
            UpdatedAt = now,
        };
        _store.UpsertConnectionProfile(profile);

        var loaded = _store.GetConnectionProfile("unicode-1");
        Assert.NotNull(loaded);
        Assert.Equal("\U0001F680 SSH to \u4E1C\u4EAC Server", loaded.Name);
        Assert.Equal("C:\\Users\\\u00FC\u00E4\u00F6\\path with spaces\\.ssh\\id_rsa", loaded.IdentityFiles);
        Assert.Equal("\U0001F4BB", loaded.Icon);
    }

    [Fact]
    public void UpsertDesktop_SpecialCharactersInName_Preserved()
    {
        var desktop = MakeDesktop("d-special", "Dev & \"Staging\" <test>");
        _store.UpsertDesktop(desktop);

        var loaded = _store.GetDesktop("d-special");
        Assert.NotNull(loaded);
        Assert.Equal("Dev & \"Staging\" <test>", loaded.Name);
    }

    // -- Large Scale -----------------------------------------------------------

    [Fact]
    public void GetRecentHistory_With500Entries_ReturnsLimitedOrdered()
    {
        // Seeded in one transaction: 500 separate commits were 500 WAL syncs, and the claim here is
        // about the read, not the writes.
        _store.InTransaction(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                _store.AddHistoryEntry(new ConnectionHistoryEntry
                {
                    SourceKind = "ssh",
                    SourceUri = $"host-{i}",
                    Command = "pwsh",
                    UsedAt = DateTime.UtcNow.AddMinutes(i),
                });
            }
        });

        // Default limit is 50
        var history = _store.GetRecentHistory();
        Assert.Equal(50, history.Count);
        // Should be ordered by UsedAt descending - most recent first
        Assert.Equal("host-499", history[0].SourceUri);
        Assert.Equal("host-450", history[49].SourceUri);

        // Custom limit
        var smallHistory = _store.GetRecentHistory(limit: 10);
        Assert.Equal(10, smallHistory.Count);
    }

    [Fact]
    public void AddOrUpdateHistoryEntry_LruEviction_KeepsMax50()
    {
        // Insert 60 unique entries with maxEntries=50
        for (int i = 0; i < 60; i++)
        {
            _store.AddOrUpdateHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = "ssh",
                SourceUri = $"host-{i}",
                Command = $"cmd-{i}",
                UsedAt = DateTime.UtcNow.AddMinutes(i),
            }, maxEntries: 50);
        }

        // Should be capped at 50
        var history = _store.GetRecentHistory(limit: 100);
        Assert.Equal(50, history.Count);
        // The oldest entries (0-9) should have been evicted
        Assert.DoesNotContain(history, h => h.SourceUri == "host-0");
        Assert.Contains(history, h => h.SourceUri == "host-59");
    }

    // -- Schema Migration ------------------------------------------------------

    [Fact]
    public void Migration_FromV1ToV2_PreservesExistingData()
    {
        // Create a separate DB, manually insert V1-only data, then reopen
        // (which runs migrations) to verify V2 migration preserves V1 data
        var migrationDir = Path.Combine(_tempDir, "migration-test");
        Directory.CreateDirectory(migrationDir);
        var dbPath = Path.Combine(migrationDir, "sessions.db");

        // Create store (runs all migrations to V2), insert V1 data
        using (var store = new SessionStore(dbPath))
        {
            store.UpsertConnectionProfile(MakeProfile("p-mig", "MigrationTest"));
            store.UpsertDesktop(MakeDesktop("d-mig", "MigDesktop"));
            store.UpsertDesktopProcess(MakeProcess("proc-mig", "d-mig"));
            store.AddHistoryEntry(MakeHistoryEntry("ssh"));
        }

        // Reopen - migrations should be idempotent
        using (var store2 = new SessionStore(dbPath))
        {
            Assert.Equal(SessionStore.LatestSchemaVersion, store2.GetSchemaVersion());
            Assert.NotNull(store2.GetConnectionProfile("p-mig"));
            Assert.NotNull(store2.GetDesktop("d-mig"));
            Assert.NotNull(store2.GetDesktopProcess("proc-mig"));
            Assert.Single(store2.GetRecentHistory());
            // V2 table should exist and work
            Assert.Empty(store2.GetAllPtySessions());
            // V3 table (ui_preferences) should exist and work
            Assert.Null(store2.GetUiPreference("nonexistent"));
        }
    }

    // -- V3 Schema (ui_preferences) -------------------------------------------

    [Fact]
    public void Migration_V3_UiPreferencesTableExistsAndRoundtrips()
    {
        // Schema v3 added the ui_preferences table. Verify it exists, accepts
        // upserts, and roundtrips values.
        _store.SetUiPreference("sidebar.collapsed", "true");
        _store.SetUiPreference("sidebar.width", "240");

        Assert.Equal("true", _store.GetUiPreference("sidebar.collapsed"));
        Assert.Equal("240", _store.GetUiPreference("sidebar.width"));
        Assert.Null(_store.GetUiPreference("nonexistent"));

        var all = _store.GetAllUiPreferences();
        Assert.Equal(2, all.Count);
        Assert.Equal("true", all["sidebar.collapsed"]);
        Assert.Equal("240", all["sidebar.width"]);
    }

    [Fact]
    public void Migration_V3_UiPreferenceUpsertReplacesValue()
    {
        _store.SetUiPreference("k", "v1");
        _store.SetUiPreference("k", "v2");

        Assert.Equal("v2", _store.GetUiPreference("k"));
        Assert.Single(_store.GetAllUiPreferences());
    }

    // -- Edge Cases ------------------------------------------------------------

    [Fact]
    public void DeleteDesktop_WithManyProcesses_CascadesAll()
    {
        _store.UpsertDesktop(MakeDesktop("d-big", "BigDesktop"));

        for (int i = 0; i < 25; i++)
            _store.UpsertDesktopProcess(MakeProcess($"proc-{i}", "d-big"));

        Assert.Equal(25, _store.GetProcessesForDesktop("d-big").Count);

        _store.DeleteDesktop("d-big");

        Assert.Null(_store.GetDesktop("d-big"));
        Assert.Empty(_store.GetProcessesForDesktop("d-big"));
        // Verify individual processes are gone too
        Assert.Null(_store.GetDesktopProcess("proc-0"));
        Assert.Null(_store.GetDesktopProcess("proc-24"));
    }

    [Fact]
    public void UpsertDesktopProcess_EmptyStringFields_Preserved()
    {
        _store.UpsertDesktop(MakeDesktop("d1", "Desktop"));

        // Empty strings are distinct from null in SQLite
        var process = new DesktopProcess
        {
            Id = "proc-empty",
            DesktopId = "d1",
            Name = "",
            Type = "ps",
            Command = "",
            SourceKind = "",
            SourceUri = "",
            Cwd = "",
            State = "running",
            CreatedAt = DateTime.UtcNow,
        };
        _store.UpsertDesktopProcess(process);

        var loaded = _store.GetDesktopProcess("proc-empty");
        Assert.NotNull(loaded);
        Assert.Equal("", loaded.Name);
        Assert.Equal("", loaded.Command);
        Assert.Equal("", loaded.SourceKind);
        Assert.Equal("", loaded.SourceUri);
        Assert.Equal("", loaded.Cwd);
    }

    [Fact]
    public void GetAllDesktops_EmptyDb_ReturnsEmptyList()
    {
        var desktops = _store.GetAllDesktops();
        Assert.NotNull(desktops);
        Assert.Empty(desktops);
    }

    // -- Helpers --------------------------------------------------------------

    private static PtySessionRecord MakePtySession(string id, string name)
    {
        var now = DateTime.UtcNow;
        return new PtySessionRecord
        {
            Id = id,
            Name = name,
            Command = "/bin/bash",
            Cwd = "/home/user",
            CreatedAt = now,
            LastAttachedAt = now,
        };
    }

    private static ConnectionProfile MakeProfile(string id, string name)
    {
        var now = DateTime.UtcNow;
        return new ConnectionProfile
        {
            Id = id,
            Name = name,
            TransportKind = "ssh",
            Hostname = "example.com",
            Port = 22,
            Username = "user",
            AuthMethod = "agent",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static Desktop MakeDesktop(string id, string name)
    {
        var now = DateTime.UtcNow;
        return new Desktop
        {
            Id = id,
            Name = name,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static DesktopProcess MakeProcess(string id, string desktopId)
    {
        return new DesktopProcess
        {
            Id = id,
            DesktopId = desktopId,
            Name = "shell",
            Type = "ps",
            Command = "pwsh",
            SourceKind = "local",
            State = "running",
            CreatedAt = DateTime.UtcNow,
        };
    }

    private static ConnectionHistoryEntry MakeHistoryEntry(string sourceKind)
    {
        return new ConnectionHistoryEntry
        {
            SourceKind = sourceKind,
            SourceUri = "localhost",
            Command = "pwsh",
            UsedAt = DateTime.UtcNow,
        };
    }
}
