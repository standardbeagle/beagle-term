using Xunit;
using BeagleTerm.Store;

namespace BeagleTerm.Tests.Store;

public class ConnectionProfileServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionStore _store;
    private readonly ConnectionProfileService _service;

    public ConnectionProfileServiceTests()
    {
        _tempDir = Path.Combine(TestTemp.Root, $"beagleterm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "sessions.db");
        _store = new SessionStore(TempStore.Migrated(dbPath));
        _service = new ConnectionProfileService(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -- Create ---------------------------------------------------------------

    [Fact]
    public void Create_ValidSshProfile_Succeeds()
    {
        var profile = MakeSshProfile("Test SSH");
        var created = _service.Create(profile);

        Assert.NotEmpty(created.Id);
        Assert.Equal("Test SSH", created.Name);
        Assert.Equal("ssh", created.TransportKind);

        var loaded = _service.Get(created.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Test SSH", loaded.Name);
    }

    [Fact]
    public void Create_GeneratesIdWhenEmpty()
    {
        var profile = MakeSshProfile("Test") with { Id = "" };
        var created = _service.Create(profile);
        Assert.NotEmpty(created.Id);
    }

    [Fact]
    public void Create_SetsTimestamps()
    {
        var before = DateTime.UtcNow;
        var created = _service.Create(MakeSshProfile("Test"));
        var after = DateTime.UtcNow;

        Assert.InRange(created.CreatedAt, before, after);
        Assert.InRange(created.UpdatedAt, before, after);
    }

    [Fact]
    public void Create_WithSshConfigHost_Throws()
    {
        var profile = MakeSshProfile("Test") with { SshConfigHost = "devbox" };
        var ex = Assert.Throws<ArgumentException>(() => _service.Create(profile));
        Assert.Contains("SshConfigHost", ex.Message);
    }

    [Fact]
    public void Create_FiresProfileChangedEvent()
    {
        ProfileChangedEventArgs? args = null;
        _service.ProfileChanged += (_, e) => args = e;

        var created = _service.Create(MakeSshProfile("Test"));

        Assert.NotNull(args);
        Assert.Equal(created.Id, args.ProfileId);
        Assert.Equal(ProfileChangeKind.Created, args.Kind);
    }

    // -- Validation -----------------------------------------------------------

    [Fact]
    public void Create_EmptyName_Throws()
    {
        var profile = MakeSshProfile("") with { Name = "" };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    [Fact]
    public void Create_InvalidTransportKind_Throws()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "p1", Name = "Bad", TransportKind = "ftp",
            CreatedAt = now, UpdatedAt = now,
        };
        var ex = Assert.Throws<ArgumentException>(() => _service.Create(profile));
        Assert.Contains("TransportKind", ex.Message);
    }

    [Fact]
    public void Create_InvalidAuthMethod_Throws()
    {
        var profile = MakeSshProfile("Test") with { AuthMethod = "oauth" };
        var ex = Assert.Throws<ArgumentException>(() => _service.Create(profile));
        Assert.Contains("AuthMethod", ex.Message);
    }

    [Fact]
    public void Create_AMoshProfile_FollowsTheRulesOfSsh()
    {
        var profile = MakeSshProfile("Test") with { TransportKind = "mosh" };
        Assert.Throws<ArgumentException>(() => _service.Create(profile with { Hostname = null }));
        Assert.Throws<ArgumentException>(() => _service.Create(profile with { Port = 0 }));
        Assert.Equal("mosh", _service.Create(profile).TransportKind);
    }

    [Fact]
    public void Create_SshWithoutHostname_Throws()
    {
        var profile = MakeSshProfile("Test") with { Hostname = null };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    [Fact]
    public void Create_SshWithInvalidPort_Throws()
    {
        var profile = MakeSshProfile("Test") with { Port = 0 };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    [Fact]
    public void Create_DockerWithoutContainer_Throws()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "p1", Name = "Docker", TransportKind = "docker",
            CreatedAt = now, UpdatedAt = now,
        };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    [Fact]
    public void Create_WslWithoutDistro_Succeeds()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "p1", Name = "Default WSL", TransportKind = "wsl",
            CreatedAt = now, UpdatedAt = now,
        };
        var created = _service.Create(profile);
        Assert.Equal("wsl", created.TransportKind);
    }

    [Fact]
    public void Create_LocalProfile_Succeeds()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "p1", Name = "Local", TransportKind = "local",
            CreatedAt = now, UpdatedAt = now,
        };
        var created = _service.Create(profile);
        Assert.Equal("local", created.TransportKind);
    }

    // -- Update ---------------------------------------------------------------

    [Fact]
    public void Update_ValidProfile_Succeeds()
    {
        var created = _service.Create(MakeSshProfile("Original"));
        var updated = _service.Update(created with { Name = "Updated" });

        Assert.Equal("Updated", updated.Name);
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        Assert.True(updated.UpdatedAt >= created.UpdatedAt);

        var loaded = _service.Get(created.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Updated", loaded.Name);
    }

    [Fact]
    public void Update_EmptyId_Throws()
    {
        var profile = MakeSshProfile("Test") with { Id = "" };
        Assert.Throws<ArgumentException>(() => _service.Update(profile));
    }

    [Fact]
    public void Update_NotFound_Throws()
    {
        var profile = MakeSshProfile("Test") with { Id = "nonexistent" };
        Assert.Throws<KeyNotFoundException>(() => _service.Update(profile));
    }

    [Fact]
    public void Update_SshConfigProfile_Throws()
    {
        // Manually insert an ssh-config profile via store
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "ssh-cfg", Name = "devbox", TransportKind = "ssh",
            Hostname = "dev.example.com", SshConfigHost = "devbox",
            CreatedAt = now, UpdatedAt = now,
        };
        _store.UpsertConnectionProfile(profile);

        var ex = Assert.Throws<ReadOnlyProfileException>(() =>
            _service.Update(profile with { Name = "changed" }));
        Assert.Contains("~/.ssh/config", ex.Message);
    }

    /// <summary>
    /// The editor offered an "SSH Config Host" field on a NEW profile and the request carried only
    /// the alias. Validate ran first and answered "Hostname is required" — true, and no help.
    /// </summary>
    [Fact]
    public void Create_WithOnlyAnAlias_IsRefusedForTheAlias_NotForTheMissingHostname()
    {
        var profile = MakeSshProfile("Test") with { Hostname = null, SshConfigHost = "devbox" };

        var ex = Assert.Throws<ArgumentException>(() => _service.Create(profile));

        Assert.Contains("enter the alias as the Hostname", ex.Message);
        Assert.Empty(_service.GetAll());
    }

    /// <summary>An alias in Hostname is how a manual profile names an SSH config host.</summary>
    [Fact]
    public void Create_WithAnAliasAsTheHostname_Succeeds()
    {
        var created = _service.Create(MakeSshProfile("Test") with { Hostname = "devbox" });

        Assert.Equal("devbox", _service.Get(created.Id)!.Hostname);
        Assert.Null(_service.Get(created.Id)!.SshConfigHost);
    }

    /// <summary>
    /// Provenance belongs to the store: an update that carried an alias would make a manual
    /// profile "imported" — read-only, and deleted by the next sync when no Host matches.
    /// </summary>
    [Fact]
    public void Update_CannotMakeAManualProfileImported()
    {
        var created = _service.Create(MakeSshProfile("Test"));

        _service.Update(created with { SshConfigHost = "devbox" });

        Assert.Null(_service.Get(created.Id)!.SshConfigHost);
    }

    [Fact]
    public void Update_ValidationError_LeavesTheStoredProfileUnchanged()
    {
        var created = _service.Create(MakeSshProfile("Test"));

        Assert.Throws<ArgumentException>(() => _service.Update(created with { Name = "Renamed", Port = 70000 }));

        Assert.Equal("Test", _service.Get(created.Id)!.Name);
    }

    [Fact]
    public void Update_FiresProfileChangedEvent()
    {
        var created = _service.Create(MakeSshProfile("Test"));

        ProfileChangedEventArgs? args = null;
        _service.ProfileChanged += (_, e) => args = e;

        _service.Update(created with { Name = "Updated" });

        Assert.NotNull(args);
        Assert.Equal(created.Id, args.ProfileId);
        Assert.Equal(ProfileChangeKind.Updated, args.Kind);
    }

    // -- Delete ---------------------------------------------------------------

    [Fact]
    public void Delete_ExistingProfile_ReturnsTrue()
    {
        var created = _service.Create(MakeSshProfile("Test"));
        Assert.True(_service.Delete(created.Id));
        Assert.Null(_service.Get(created.Id));
    }

    [Fact]
    public void Delete_NotFound_ReturnsFalse()
    {
        Assert.False(_service.Delete("nonexistent"));
    }

    [Fact]
    public void Delete_SshConfigProfile_Throws()
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "ssh-cfg", Name = "devbox", TransportKind = "ssh",
            Hostname = "dev.example.com", SshConfigHost = "devbox",
            CreatedAt = now, UpdatedAt = now,
        };
        _store.UpsertConnectionProfile(profile);

        Assert.Throws<ReadOnlyProfileException>(() => _service.Delete("ssh-cfg"));
        Assert.NotNull(_service.Get("ssh-cfg"));
    }

    [Fact]
    public void Delete_FiresProfileChangedEvent()
    {
        var created = _service.Create(MakeSshProfile("Test"));

        ProfileChangedEventArgs? args = null;
        _service.ProfileChanged += (_, e) => args = e;

        _service.Delete(created.Id);

        Assert.NotNull(args);
        Assert.Equal(created.Id, args.ProfileId);
        Assert.Equal(ProfileChangeKind.Deleted, args.Kind);
    }

    // -- GetAll ---------------------------------------------------------------

    [Fact]
    public void GetAll_ReturnsOrdered()
    {
        _service.Create(MakeSshProfile("Bravo") with { SortOrder = 2 });
        _service.Create(MakeSshProfile("Alpha") with { SortOrder = 1 });

        var all = _service.GetAll();
        Assert.Equal(2, all.Count);
        Assert.Equal("Alpha", all[0].Name);
        Assert.Equal("Bravo", all[1].Name);
    }

    // -- Always show (pinned hosts) --------------------------------------------

    [Fact]
    public void AlwaysShow_IsOffForAnExistingOrNewProfile_AndRoundTripsThroughTheStore()
    {
        var created = _service.Create(MakeSshProfile("Plain"));
        Assert.False(_service.Get(created.Id)!.AlwaysShow);

        var pinned = _service.Create(MakeSshProfile("Pinned") with { AlwaysShow = true });
        Assert.True(_service.Get(pinned.Id)!.AlwaysShow);
    }

    [Fact]
    public void SetAlwaysShow_PinsAnImportedProfile_WhichTheSyncKeeps_AndAnEditNeverUnpins()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
                User alice
            """);
        _service.SyncSshConfigProfiles(configPath);
        var imported = _service.GetAll().Single();

        var pinned = _service.SetAlwaysShow(imported.Id, true);
        Assert.True(pinned.AlwaysShow);

        File.WriteAllText(configPath, """
            Host devbox
                HostName new-dev.example.com
                User bob
            """);
        _service.SyncSshConfigProfiles(configPath);
        var synced = _service.GetAll().Single();
        Assert.Equal("new-dev.example.com", synced.Hostname);
        Assert.True(synced.AlwaysShow);

        var manual = _service.SetAlwaysShow(_service.Create(MakeSshProfile("Manual")).Id, true);
        var edited = _service.Update(manual with { Name = "Renamed", AlwaysShow = false });
        Assert.Equal("Renamed", edited.Name);
        Assert.True(_service.Get(manual.Id)!.AlwaysShow);

        Assert.False(_service.SetAlwaysShow(manual.Id, false).AlwaysShow);
        Assert.Throws<KeyNotFoundException>(() => _service.SetAlwaysShow("missing", true));
    }

    // -- SSH Config Sync ------------------------------------------------------

    [Fact]
    public void SyncSshConfigProfiles_ImportsNewHosts()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
                User alice
                Port 2222
                IdentityFile ~/.ssh/id_rsa

            Host staging
                HostName staging.example.com
                User deploy
            """);

        var changes = _service.SyncSshConfigProfiles(configPath);

        Assert.Equal(2, changes);

        var all = _service.GetAll();
        Assert.Equal(2, all.Count);

        var devbox = all.First(p => p.Name == "devbox");
        Assert.Equal("dev.example.com", devbox.Hostname);
        Assert.Equal("alice", devbox.Username);
        Assert.Equal(2222, devbox.Port);
        // The block's own policy (SshHostConfig.ImpliedAuthMethod), the one a parse of the alias
        // gets — never "keyfile" for naming an IdentityFile.
        Assert.Equal("agent", devbox.AuthMethod);
        Assert.Equal("devbox", devbox.SshConfigHost);

        var staging = all.First(p => p.Name == "staging");
        Assert.Equal("staging.example.com", staging.Hostname);
        Assert.Equal("deploy", staging.Username);
        Assert.Equal(22, staging.Port);
    }

    [Fact]
    public void SyncSshConfigProfiles_UpdatesExistingHosts()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
                User alice
            """);

        _service.SyncSshConfigProfiles(configPath);

        // Update the config file
        File.WriteAllText(configPath, """
            Host devbox
                HostName new-dev.example.com
                User bob
                Port 2222
            """);

        var changes = _service.SyncSshConfigProfiles(configPath);
        Assert.Equal(1, changes);

        var devbox = _service.GetAll().Single();
        Assert.Equal("new-dev.example.com", devbox.Hostname);
        Assert.Equal("bob", devbox.Username);
        Assert.Equal(2222, devbox.Port);
    }

    [Fact]
    public void SyncSshConfigProfiles_RemovesDeletedHosts()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com

            Host staging
                HostName staging.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);
        Assert.Equal(2, _service.GetAll().Count);

        // Remove staging from config
        File.WriteAllText(configPath, """
            Host devbox
                HostName dev.example.com
            """);

        var changes = _service.SyncSshConfigProfiles(configPath);
        Assert.Equal(1, changes);
        Assert.Single(_service.GetAll());
    }

    /// <summary>
    /// A host that was connected to and then removed from ~/.ssh/config. Its profile is referenced
    /// by a desktop process and by history, and the delete used to fail on the foreign key —
    /// aborting the sync part-way, with every later vanished host left behind.
    /// </summary>
    [Fact]
    public void SyncSshConfigProfiles_RemovesADeletedHostThatHadConnected()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com

            Host staging
                HostName staging.example.com
            """);
        _service.SyncSshConfigProfiles(configPath);
        var staging = _service.GetAll().Single(p => p.SshConfigHost == "staging");

        var now = DateTime.UtcNow;
        _store.UpsertDesktop(new Desktop { Id = "d1", Name = "Desktop", CreatedAt = now, UpdatedAt = now });
        _store.UpsertDesktopProcess(new DesktopProcess
        {
            Id = "proc1", DesktopId = "d1", Name = "shell", Type = "ps", Command = "pwsh",
            SourceKind = "ssh", State = "running", CreatedAt = now,
            ConnectionProfileId = staging.Id,
        });
        _store.AddHistoryEntry(new ConnectionHistoryEntry
        {
            SourceKind = "ssh", SourceUri = "staging", Command = "pwsh", UsedAt = now,
            ConnectionProfileId = staging.Id,
        });

        File.WriteAllText(configPath, """
            Host devbox
                HostName dev.example.com
            """);

        var changes = _service.SyncSshConfigProfiles(configPath);

        Assert.Equal(1, changes);
        Assert.Equal("devbox", Assert.Single(_service.GetAll()).SshConfigHost);
        // The work the profile was used for outlives it.
        Assert.Null(_store.GetDesktopProcess("proc1")!.ConnectionProfileId);
        Assert.Null(Assert.Single(_store.GetRecentHistory()).ConnectionProfileId);
    }

    [Fact]
    public void SyncSshConfigProfiles_SkipsWildcards()
    {
        var configPath = WriteSshConfig("""
            Host *
                ServerAliveInterval 60

            Host devbox
                HostName dev.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);

        var all = _service.GetAll();
        Assert.Single(all);
        Assert.Equal("devbox", all[0].Name);
    }

    /// <summary>
    /// An alias named by two Host lines (a common split: one block for the address, another for
    /// options) was imported once per line. The duplicate profiles then made every later sync
    /// throw on its by-alias dictionary, so the import never ran again.
    /// </summary>
    [Fact]
    public void SyncSshConfigProfiles_AnAliasOnTwoHostLines_IsOneProfile_AndSyncsAgain()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com

            Host devbox staging
                User alice
            """);

        _service.SyncSshConfigProfiles(configPath);
        var again = Record.Exception(() => _service.SyncSshConfigProfiles(configPath));

        Assert.Null(again);
        var devbox = Assert.Single(_service.GetAll(), p => p.SshConfigHost == "devbox");
        Assert.Equal("dev.example.com", devbox.Hostname);
        Assert.Equal("alice", devbox.Username);
    }

    /// <summary>A database that already holds such duplicates (from an earlier build) heals instead of throwing.</summary>
    [Fact]
    public void SyncSshConfigProfiles_DuplicateProfilesAlreadyStored_AreReducedToOne()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
            """);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 2; i++)
        {
            _store.UpsertConnectionProfile(new ConnectionProfile
            {
                Id = Guid.NewGuid().ToString("N"), Name = "devbox", TransportKind = "ssh",
                Hostname = "dev.example.com", Port = 22, AuthMethod = "agent",
                SshConfigHost = "devbox", CreatedAt = now, UpdatedAt = now,
            });
        }

        _service.SyncSshConfigProfiles(configPath);

        Assert.Single(_service.GetAll(), p => p.SshConfigHost == "devbox");
    }

    [Fact]
    public void SyncSshConfigProfiles_NoChangesReturnsZero()
    {
        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);
        var changes = _service.SyncSshConfigProfiles(configPath);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void SyncSshConfigProfiles_MissingFile_ReturnsZero()
    {
        var changes = _service.SyncSshConfigProfiles("/nonexistent/ssh/config");
        Assert.Equal(0, changes);
    }

    [Fact]
    public void SyncSshConfigProfiles_DoesNotAffectManualProfiles()
    {
        _service.Create(MakeSshProfile("My Server"));

        var configPath = WriteSshConfig("""
            Host devbox
                HostName dev.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);

        var all = _service.GetAll();
        Assert.Equal(2, all.Count);

        // Remove all ssh config hosts
        File.WriteAllText(configPath, "");
        _service.SyncSshConfigProfiles(configPath);

        all = _service.GetAll();
        Assert.Single(all);
        Assert.Equal("My Server", all[0].Name);
    }

    // -- Duplicate Names (allowed) -------------------------------------------

    [Fact]
    public void Create_DuplicateName_Succeeds()
    {
        _service.Create(MakeSshProfile("Same Name"));
        var second = _service.Create(MakeSshProfile("Same Name"));
        Assert.NotNull(second);

        var all = _service.GetAll();
        Assert.Equal(2, all.Count);
        Assert.All(all, p => Assert.Equal("Same Name", p.Name));
    }

    // -- Event Counting on Sync ----------------------------------------------

    [Fact]
    public void SyncSshConfigProfiles_FiresEventsForEachChange()
    {
        var events = new List<ProfileChangedEventArgs>();
        _service.ProfileChanged += (_, e) => events.Add(e);

        var configPath = WriteSshConfig("""
            Host alpha
                HostName alpha.example.com

            Host bravo
                HostName bravo.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(ProfileChangeKind.Created, e.Kind));
    }

    [Fact]
    public void SyncSshConfigProfiles_FiresDeleteEventWhenHostRemoved()
    {
        var configPath = WriteSshConfig("""
            Host alpha
                HostName alpha.example.com

            Host bravo
                HostName bravo.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);

        var events = new List<ProfileChangedEventArgs>();
        _service.ProfileChanged += (_, e) => events.Add(e);

        File.WriteAllText(configPath, """
            Host alpha
                HostName alpha.example.com
            """);
        _service.SyncSshConfigProfiles(configPath);

        Assert.Single(events);
        Assert.Equal(ProfileChangeKind.Deleted, events[0].Kind);
    }

    // -- Delete with FK Reference (via Store) --------------------------------

    [Fact]
    public void Delete_ProfileReferencedByProcess_DeletesTheProfile()
    {
        var created = _service.Create(MakeSshProfile("Referenced"));
        _store.UpsertDesktop(MakeDesktop("d1"));
        _store.UpsertDesktopProcess(MakeDesktopProcess("proc1", "d1", created.Id));

        _service.Delete(created.Id);

        Assert.DoesNotContain(_service.GetAll(), p => p.Id == created.Id);
    }

    // -- SSH Config Edge Cases -------------------------------------------------

    [Fact]
    public void SyncSshConfig_WithWildcardHost_SkipsWildcard()
    {
        var configPath = WriteSshConfig("""
            Host 192.168.*
                User admin

            Host devbox
                HostName dev.example.com
            """);

        _service.SyncSshConfigProfiles(configPath);

        var all = _service.GetAll();
        Assert.Single(all);
        Assert.Equal("devbox", all[0].Name);
    }

    [Fact]
    public void SyncSshConfig_MultipleIdentityFiles_JoinedWithSemicolon()
    {
        var configPath = WriteSshConfig("""
            Host multikey
                HostName multi.example.com
                IdentityFile ~/.ssh/id_rsa
                IdentityFile ~/.ssh/id_ed25519
            """);

        _service.SyncSshConfigProfiles(configPath);

        var profile = _service.GetAll().Single();
        Assert.Equal("agent", profile.AuthMethod);
        Assert.NotNull(profile.IdentityFiles);
        // Should be semicolon-separated with expanded tilde paths
        var parts = profile.IdentityFiles!.Split(';');
        Assert.Equal(2, parts.Length);
        Assert.Contains("id_rsa", parts[0]);
        Assert.Contains("id_ed25519", parts[1]);
    }

    [Fact]
    public void SyncSshConfig_HostnameWithPort_ParsesBoth()
    {
        var configPath = WriteSshConfig("""
            Host custom-port
                HostName custom.example.com
                Port 8022
            """);

        _service.SyncSshConfigProfiles(configPath);

        var profile = _service.GetAll().Single();
        Assert.Equal("custom.example.com", profile.Hostname);
        Assert.Equal(8022, profile.Port);
    }

    [Fact]
    public void SyncSshConfig_EmptyConfigFile_NoProfiles()
    {
        var configPath = WriteSshConfig("");
        var changes = _service.SyncSshConfigProfiles(configPath);

        Assert.Equal(0, changes);
        Assert.Empty(_service.GetAll());
    }

    // -- Validation Edge Cases ------------------------------------------------

    [Fact]
    public void Create_PortExactly1_Succeeds()
    {
        var profile = MakeSshProfile("Port1") with { Port = 1 };
        var created = _service.Create(profile);
        Assert.Equal(1, created.Port);
    }

    [Fact]
    public void Create_PortExactly65535_Succeeds()
    {
        var profile = MakeSshProfile("Port65535") with { Port = 65535 };
        var created = _service.Create(profile);
        Assert.Equal(65535, created.Port);
    }

    [Fact]
    public void Create_EmptyHostname_RejectsForSsh()
    {
        var profile = MakeSshProfile("Test") with { Hostname = "" };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    [Fact]
    public void Create_WhitespaceOnlyName_Rejects()
    {
        var profile = MakeSshProfile("Test") with { Name = "   " };
        Assert.Throws<ArgumentException>(() => _service.Create(profile));
    }

    // -- Update Edge Cases ----------------------------------------------------

    [Fact]
    public void Update_ChangeTransportKind_Succeeds()
    {
        var created = _service.Create(new ConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "LocalToWsl",
            TransportKind = "local",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });

        var updated = _service.Update(created with { TransportKind = "wsl" });
        Assert.Equal("wsl", updated.TransportKind);

        var loaded = _service.Get(created.Id);
        Assert.NotNull(loaded);
        Assert.Equal("wsl", loaded.TransportKind);
    }

    [Fact]
    public void Update_PreservesCreatedAt_ChangesUpdatedAt()
    {
        var created = _service.Create(MakeSshProfile("Original"));
        var originalCreatedAt = created.CreatedAt;

        // Small delay to ensure time difference
        var updated = _service.Update(created with { Name = "Changed" });

        Assert.Equal(originalCreatedAt, updated.CreatedAt);
        Assert.True(updated.UpdatedAt >= created.UpdatedAt);
    }

    // -- Helpers --------------------------------------------------------------

    private static Desktop MakeDesktop(string id)
    {
        var now = DateTime.UtcNow;
        return new Desktop
        {
            Id = id,
            Name = "Desktop",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static DesktopProcess MakeDesktopProcess(string id, string desktopId, string profileId)
    {
        return new DesktopProcess
        {
            Id = id,
            DesktopId = desktopId,
            Name = "shell",
            Type = "ps",
            ConnectionProfileId = profileId,
            State = "running",
            CreatedAt = DateTime.UtcNow,
        };
    }

    private static ConnectionProfile MakeSshProfile(string name)
    {
        var now = DateTime.UtcNow;
        return new ConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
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

    private string WriteSshConfig(string content)
    {
        var path = Path.Combine(_tempDir, "ssh_config");
        File.WriteAllText(path, content);
        return path;
    }
}
