using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for ProfileMessageHandler: profile CRUD roundtrips,
/// desktop save/restore, connection history, detection, SSH import,
/// error handling, and deserialization helpers.
/// </summary>
public class ProfileMessageHandlerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionStore _store;
    private readonly ConnectionProfileService _profileService;
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly ProfileMessageHandler _handler;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();

    public ProfileMessageHandlerTests()
    {
        _tempDir = Path.Combine(TestTemp.Root, $"beagleterm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "sessions.db");
        _store = new SessionStore(TempStore.Migrated(dbPath));
        _profileService = new ConnectionProfileService(_store);
        _transport = new RecordingTransport();
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        _sender = new MessageSender(_transport, _jsonOptions);
        _handler = new ProfileMessageHandler(_sender, _profileService, _store);
        _handler.Register((type, handler) => _handlers[type] = handler);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -- Handler Registration -------------------------------------------------

    [Fact]
    public void Register_RegistersAllExpectedMessageTypes()
    {
        var expectedTypes = new[]
        {
            "profile:list", "profile:get", "profile:create", "profile:update",
            "profile:delete", "profile:pin", "profile:import-ssh", "profile:detect-wsl",
            "profile:detect-docker", "profile:connect",
            "history:recent", "history:clear", "history:add"
        };

        foreach (var type in expectedTypes)
            Assert.True(_handlers.ContainsKey(type), $"Missing handler for '{type}'");
    }

    // -- Profile CRUD ---------------------------------------------------------

    /// <summary>
    /// <c>profile:pin</c> lists a profile's host in the rail always; the reply is the profile with
    /// <c>alwaysShow</c> and the <c>uri</c> a desktop there is opened by.
    /// </summary>
    [Fact]
    public async Task ProfilePin_SetsAlwaysShow_AndTheReplyCarriesTheUri()
    {
        await InvokeHandler("profile:create", """
        { "profile": { "name": "box", "transportKind": "ssh", "hostname": "box.lan", "port": 2222, "username": "beagle" } }
        """);
        var created = GetLastMessage().Payload.GetProperty("profile");
        Assert.False(created.GetProperty("alwaysShow").GetBoolean());
        Assert.Equal("workspace://beagle@box.lan:2222", created.GetProperty("uri").GetString());
        var id = created.GetProperty("id").GetString();

        await InvokeHandler("profile:pin", $$"""{ "id": "{{id}}", "alwaysShow": true, "correlationId": "p1" }""");
        var (type, payload) = GetLastMessage();
        Assert.Equal("profile:updated", type);
        Assert.Equal("p1", payload.GetProperty("correlationId").GetString());
        Assert.True(payload.GetProperty("profile").GetProperty("alwaysShow").GetBoolean());
        Assert.True(_profileService.Get(id!)!.AlwaysShow);

        await InvokeHandler("profile:pin", """{ "id": "x", "correlationId": "p2" }""");
        Assert.Equal("profile:error", GetLastMessage().Type);
    }

    /// <summary>
    /// Every profile reply carries the key its connection is reported under, computed by the
    /// connect's own factory — so the page never rebuilds it, and a user-less SSH profile is keyed
    /// as the account the connect fills in instead of matching any user's connection to that host.
    /// </summary>
    [Fact]
    public async Task ProfileReplies_CarryTheBackendsConnectionKey()
    {
        await InvokeHandler("profile:create", """
        { "profile": { "name": "box", "transportKind": "ssh", "hostname": "box.lan", "port": 2222, "username": "beagle" } }
        """);
        var created = GetLastMessage().Payload.GetProperty("profile");
        Assert.Equal("beagle@box.lan:2222", created.GetProperty("connectionKey").GetString());

        await InvokeHandler("profile:create", """
        { "profile": { "name": "nouser", "transportKind": "ssh", "hostname": "box.lan", "port": 22 } }
        """);
        Assert.Equal($"{Environment.UserName}@box.lan:22",
            GetLastMessage().Payload.GetProperty("profile").GetProperty("connectionKey").GetString());

        await InvokeHandler("profile:create", """
        { "profile": { "name": "ubuntu", "transportKind": "wsl", "distro": "Ubuntu" } }
        """);
        await InvokeHandler("profile:create", """
        { "profile": { "name": "wsl", "transportKind": "wsl" } }
        """);
        await InvokeHandler("profile:create", """
        { "profile": { "name": "here", "transportKind": "local" } }
        """);

        await InvokeHandler("profile:list", "{}");
        var list = GetLastMessage().Payload;
        var keys = list.GetProperty("profiles").EnumerateArray().ToDictionary(
            p => p.GetProperty("name").GetString()!,
            p => p.TryGetProperty("connectionKey", out var k) ? k.GetString() : null);
        Assert.Equal("beagle@box.lan:2222", keys["box"]);
        Assert.Equal("Ubuntu", keys["ubuntu"]);
        Assert.Equal("default", keys["wsl"]);
        Assert.Null(keys["here"]); // no session server, no key
        Assert.All(list.GetProperty("grouped").GetProperty("ssh").EnumerateArray(),
            p => Assert.True(p.TryGetProperty("connectionKey", out _)));

        var id = created.GetProperty("id").GetString();
        await InvokeHandler("profile:get", $$"""{ "id": "{{id}}" }""");
        Assert.Equal("beagle@box.lan:2222",
            GetLastMessage().Payload.GetProperty("profile").GetProperty("connectionKey").GetString());
    }

    [Fact]
    public async Task ProfileList_ReturnsEmptyInitially()
    {
        await InvokeHandler("profile:list", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:list:result", msg.Type);
        msg.Payload.GetProperty("profiles"); // Throws if missing
    }

    [Fact]
    public async Task ProfileCreate_ValidSsh_ReturnsCreatedProfile()
    {
        var payload = """
        {
            "profile": {
                "name": "Test SSH",
                "transportKind": "ssh",
                "hostname": "example.com",
                "port": 22,
                "username": "user"
            }
        }
        """;

        await InvokeHandler("profile:create", payload);

        var msg = GetLastMessage();
        Assert.Equal("profile:created", msg.Type);
        var profile = msg.Payload.GetProperty("profile");
        Assert.Equal("Test SSH", profile.GetProperty("name").GetString());
        Assert.Equal("ssh", profile.GetProperty("transportKind").GetString());
    }

    [Fact]
    public async Task ProfileCreate_MissingProfile_ReturnsError()
    {
        await InvokeHandler("profile:create", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("profile object", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileCreate_InvalidTransportKind_ReturnsError()
    {
        var payload = """
        {
            "profile": {
                "name": "Bad",
                "transportKind": "invalid"
            }
        }
        """;

        await InvokeHandler("profile:create", payload);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("Invalid TransportKind", msg.Payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// The editor's alias field reached the backend as nothing (the field was not deserialized),
    /// and the refusal named the hostname instead. The alias is read, refused by name, and the
    /// refusal answers THIS request.
    /// </summary>
    [Fact]
    public async Task ProfileCreate_AliasWithoutHostname_IsRefusedForTheAlias_OnTheRequestsIds()
    {
        await InvokeHandler("profile:create", """
            { "correlationId": "c1",
              "profile": { "name": "Box", "transportKind": "ssh", "sshConfigHost": "devbox" } }
            """);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Equal("c1", msg.Payload.GetProperty("correlationId").GetString());
        var error = msg.Payload.GetProperty("error").GetString();
        Assert.Contains("enter the alias as the Hostname", error);
        Assert.DoesNotContain("Hostname is required", error);
        Assert.Empty(_profileService.GetAll());
    }

    [Fact]
    public async Task ProfileCreate_ValidationError_EchoesTheRequestsIds()
    {
        await InvokeHandler("profile:create", """
            { "correlationId": "c2", "profile": { "name": "Box", "transportKind": "ssh", "hostname": "h", "port": 0 } }
            """);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Equal("c2", msg.Payload.GetProperty("correlationId").GetString());
        Assert.Contains("Invalid port", msg.Payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// The read-only refusal is the whole message the user needs — where to edit instead. It was a
    /// bare InvalidOperationException, which the sanitizer (rightly) replaced with a generic text.
    /// </summary>
    [Fact]
    public async Task ProfileUpdate_ImportedProfile_TellsTheUserWhereToEditIt()
    {
        _store.UpsertConnectionProfile(new ConnectionProfile
        {
            Id = "imp", Name = "devbox", TransportKind = "ssh", Hostname = "dev.example.com",
            SshConfigHost = "devbox", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        await InvokeHandler("profile:update", """
            { "id": "imp", "correlationId": "c3",
              "profile": { "name": "x", "transportKind": "ssh", "hostname": "h" } }
            """);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Equal("c3", msg.Payload.GetProperty("correlationId").GetString());
        Assert.Contains("~/.ssh/config", msg.Payload.GetProperty("error").GetString());
        Assert.Equal("devbox", _profileService.Get("imp")!.Name);
    }

    /// <summary>A storage failure is an answer on the request's ids, never silence or internals.</summary>
    [Fact]
    public async Task ProfileCreate_StorageFailure_AnswersWithASanitizedError()
    {
        var dir = Path.Combine(_tempDir, "broken");
        var store = new SessionStore(TempStore.Migrated(Path.Combine(dir, "sessions.db")));
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new ProfileMessageHandler(_sender, new ConnectionProfileService(store), store)
            .Register((type, h) => handlers[type] = h);
        store.Dispose(); // every later write fails

        await handlers["profile:create"](JsonDocument.Parse("""
            { "correlationId": "c4", "profile": { "name": "Box", "transportKind": "ssh", "hostname": "h" } }
            """).RootElement);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Equal("c4", msg.Payload.GetProperty("correlationId").GetString());
        Assert.StartsWith("The request failed on the backend", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileGet_ExistingProfile_ReturnsProfile()
    {
        var created = _profileService.Create(MakeSshProfile("MyServer"));

        await InvokeHandler("profile:get", $"{{ \"id\": \"{created.Id}\" }}");

        var msg = GetLastMessage();
        Assert.Equal("profile:get:result", msg.Type);
        Assert.Equal("MyServer", msg.Payload.GetProperty("profile").GetProperty("name").GetString());
    }

    [Fact]
    public async Task ProfileGet_MissingId_ReturnsError()
    {
        await InvokeHandler("profile:get", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("requires an id", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileGet_NonexistentId_ReturnsError()
    {
        await InvokeHandler("profile:get", """{ "id": "nonexistent" }""");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("not found", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileUpdate_ValidUpdate_ReturnsUpdatedProfile()
    {
        var created = _profileService.Create(MakeSshProfile("Original"));

        var payload = $$"""
        {
            "id": "{{created.Id}}",
            "profile": {
                "name": "Updated",
                "transportKind": "ssh",
                "hostname": "updated.com",
                "port": 2222,
                "username": "newuser"
            }
        }
        """;

        await InvokeHandler("profile:update", payload);

        var msg = GetLastMessage();
        Assert.Equal("profile:updated", msg.Type);
        Assert.Equal("Updated", msg.Payload.GetProperty("profile").GetProperty("name").GetString());
    }

    [Fact]
    public async Task ProfileUpdate_MissingId_ReturnsError()
    {
        await InvokeHandler("profile:update", """{ "profile": { "name": "X", "transportKind": "ssh", "hostname": "h" } }""");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
    }

    [Fact]
    public async Task ProfileUpdate_NonexistentId_ReturnsError()
    {
        var payload = """
        {
            "id": "nonexistent",
            "profile": {
                "name": "X",
                "transportKind": "ssh",
                "hostname": "h"
            }
        }
        """;

        await InvokeHandler("profile:update", payload);

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("not found", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileDelete_ExistingProfile_ReturnsDeletedId()
    {
        var created = _profileService.Create(MakeSshProfile("ToDelete"));

        await InvokeHandler("profile:delete", $"{{ \"id\": \"{created.Id}\" }}");

        var msg = GetLastMessage();
        Assert.Equal("profile:deleted", msg.Type);
        Assert.Equal(created.Id, msg.Payload.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ProfileDelete_NonexistentId_ReturnsError()
    {
        await InvokeHandler("profile:delete", """{ "id": "nonexistent" }""");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("not found", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileDelete_MissingId_ReturnsError()
    {
        await InvokeHandler("profile:delete", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("requires an id", msg.Payload.GetProperty("error").GetString());
    }

    // -- Profile CRUD Roundtrip -----------------------------------------------

    [Fact]
    public async Task ProfileCrudRoundtrip_CreateListGetUpdateDelete()
    {
        // Create
        await InvokeHandler("profile:create", """
        {
            "profile": {
                "name": "Roundtrip",
                "transportKind": "ssh",
                "hostname": "test.com",
                "port": 22
            }
        }
        """);
        var createMsg = GetLastMessage();
        Assert.Equal("profile:created", createMsg.Type);
        var id = createMsg.Payload.GetProperty("profile").GetProperty("id").GetString()!;

        // List
        await InvokeHandler("profile:list", "{}");
        var listMsg = GetLastMessage();
        Assert.Equal("profile:list:result", listMsg.Type);
        var profiles = listMsg.Payload.GetProperty("profiles");
        Assert.Equal(1, profiles.GetArrayLength());

        // Get
        await InvokeHandler("profile:get", $"{{ \"id\": \"{id}\" }}");
        var getMsg = GetLastMessage();
        Assert.Equal("profile:get:result", getMsg.Type);

        // Update
        await InvokeHandler("profile:update", $$"""
        {
            "id": "{{id}}",
            "profile": {
                "name": "Updated",
                "transportKind": "ssh",
                "hostname": "updated.com",
                "port": 2222
            }
        }
        """);
        var updateMsg = GetLastMessage();
        Assert.Equal("profile:updated", updateMsg.Type);

        // Delete
        await InvokeHandler("profile:delete", $"{{ \"id\": \"{id}\" }}");
        var deleteMsg = GetLastMessage();
        Assert.Equal("profile:deleted", deleteMsg.Type);

        // Confirm deleted
        await InvokeHandler("profile:list", "{}");
        var finalListMsg = GetLastMessage();
        Assert.Equal(0, finalListMsg.Payload.GetProperty("profiles").GetArrayLength());
    }

    // -- Detection Handlers ---------------------------------------------------

    [Fact]
    public async Task DetectWsl_ReturnsDistrosArray()
    {
        await InvokeHandler("profile:detect-wsl", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:wsl:result", msg.Type);
        msg.Payload.GetProperty("distros"); // Throws if missing
    }

    [Fact]
    public async Task DetectDocker_ReturnsContainersArray()
    {
        await InvokeHandler("profile:detect-docker", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:docker:result", msg.Type);
        msg.Payload.GetProperty("containers"); // Throws if missing
    }

    // -- Import SSH -----------------------------------------------------------

    [Fact]
    public async Task ImportSsh_ReturnsProfileList()
    {
        await InvokeHandler("profile:import-ssh", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:list:result", msg.Type);
    }

    // -- Profile Connect ------------------------------------------------------

    [Fact]
    public async Task ProfileConnect_MissingId_ReturnsError()
    {
        await InvokeHandler("profile:connect", "{}");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("requires an id", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileConnect_NonexistentId_ReturnsError()
    {
        await InvokeHandler("profile:connect", """{ "id": "nonexistent" }""");

        var msg = GetLastMessage();
        Assert.Equal("profile:error", msg.Type);
        Assert.Contains("not found", msg.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProfileConnect_ValidProfile_SendsConnectingAndRecordsHistory()
    {
        var created = _profileService.Create(MakeSshProfile("ConnectTest"));

        await InvokeHandler("profile:connect", $"{{ \"id\": \"{created.Id}\", \"desktopId\": \"d1\" }}");

        var msg = GetLastMessage();
        Assert.Equal("profile:connecting", msg.Type);
        Assert.Equal(created.Id, msg.Payload.GetProperty("profileId").GetString());
        Assert.Equal("d1", msg.Payload.GetProperty("desktopId").GetString());

        var history = _store.GetRecentHistory(10);
        Assert.Single(history);
        Assert.Equal(created.Id, history[0].ConnectionProfileId);
        Assert.False(msg.Payload.TryGetProperty("into", out _));
    }

    /// <summary>
    /// A connect into the console (docs/features/cli.md, Decision 7) is validated and recorded exactly as a tab's,
    /// and its reply says <c>into: console</c> so the window opens no tab for it.
    /// </summary>
    [Fact]
    public async Task ProfileConnect_IntoConsole_EchoesIt_AndStillRecordsHistory()
    {
        var created = _profileService.Create(MakeSshProfile("IntoConsole"));

        await InvokeHandler("profile:connect", $"{{ \"id\": \"{created.Id}\", \"into\": \"console\" }}");

        var msg = GetLastMessage();
        Assert.Equal("profile:connecting", msg.Type);
        Assert.Equal("console", msg.Payload.GetProperty("into").GetString());
        Assert.StartsWith("workspace://", msg.Payload.GetProperty("host").GetString());
        Assert.Single(_store.GetRecentHistory(10));

        // Anything else is not echoed: the window would read it as a tab.
        await InvokeHandler("profile:connect", $"{{ \"id\": \"{created.Id}\", \"into\": \"elsewhere\" }}");
        Assert.False(GetLastMessage().Payload.TryGetProperty("into", out _));
    }

    // -- Connection History ---------------------------------------------------

    [Fact]
    public async Task HistoryRecent_ReturnsEmptyInitially()
    {
        await InvokeHandler("history:recent", "{}");

        var msg = GetLastMessage();
        Assert.Equal("history:recent:result", msg.Type);
        Assert.Equal(0, msg.Payload.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task HistoryRecent_ReturnsEntries()
    {
        _store.AddHistoryEntry(new ConnectionHistoryEntry
        {
            SourceKind = "ssh",
            SourceUri = "workspace://user@host:22",
            UsedAt = DateTime.UtcNow,
        });

        await InvokeHandler("history:recent", "{}");

        var msg = GetLastMessage();
        Assert.Equal("history:recent:result", msg.Type);
        Assert.Equal(1, msg.Payload.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task HistoryRecent_RespectsLimit()
    {
        for (int i = 0; i < 10; i++)
        {
            _store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = "ssh",
                SourceUri = $"workspace://user@host{i}:22",
                UsedAt = DateTime.UtcNow,
            });
        }

        await InvokeHandler("history:recent", """{ "limit": 3 }""");

        var msg = GetLastMessage();
        Assert.Equal(3, msg.Payload.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task HistoryClear_ClearsAllEntries()
    {
        _store.AddHistoryEntry(new ConnectionHistoryEntry
        {
            SourceKind = "ssh",
            SourceUri = "workspace://user@host:22",
            UsedAt = DateTime.UtcNow,
        });

        await InvokeHandler("history:clear", "{}");
        var clearMsg = GetLastMessage();
        Assert.Equal("history:cleared", clearMsg.Type);

        await InvokeHandler("history:recent", "{}");
        var historyMsg = GetLastMessage();
        Assert.Equal(0, historyMsg.Payload.GetProperty("entries").GetArrayLength());
    }

    /// <summary>A host typed into the picker's Host box comes back under Recent once it connected.</summary>
    [Fact]
    public async Task HistoryAdd_RecordsATypedHost_WithTheKindItsUriParsesAs()
    {
        await InvokeHandler("history:add", """{ "sourceUri": "workspace://beagle@10.0.0.7:2222" }""");
        Assert.Equal("history:added", GetLastMessage().Type);

        await InvokeHandler("history:recent", "{}");
        var entry = GetLastMessage().Payload.GetProperty("entries")[0];
        Assert.Equal("workspace://beagle@10.0.0.7:2222", entry.GetProperty("sourceUri").GetString());
        Assert.Equal("workspace", entry.GetProperty("sourceKind").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "sourceUri": "ftp://host" }""")]
    [InlineData("""{ "sourceUri": "docker://box" }""")]
    [InlineData("""{ "sourceUri": 42 }""")]
    public async Task HistoryAdd_RefusesWhatIsNotAHostUri(string payload)
    {
        await InvokeHandler("history:add", payload);
        Assert.Equal("profile:error", GetLastMessage().Type);
        Assert.Empty(_store.GetRecentHistory());
    }

    // -- History Edge Cases ----------------------------------------------------

    [Fact]
    public async Task HistoryRecent_DefaultLimit_Returns50OrLess()
    {
        // The default limit in the handler is 50
        for (int i = 0; i < 60; i++)
        {
            _store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = "ssh",
                SourceUri = $"host-{i}",
                UsedAt = DateTime.UtcNow.AddMinutes(i),
            });
        }

        // No limit specified - should use default of 50
        await InvokeHandler("history:recent", "{}");

        var msg = GetLastMessage();
        Assert.Equal("history:recent:result", msg.Type);
        Assert.Equal(50, msg.Payload.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task HistoryClear_EmptyHistory_Succeeds()
    {
        // Clear on empty history should not error
        await InvokeHandler("history:clear", "{}");

        var msg = GetLastMessage();
        Assert.Equal("history:cleared", msg.Type);
    }

    // -- DeserializeProfile ---------------------------------------------------

    [Fact]
    public void DeserializeProfile_ValidJson_ReturnsProfile()
    {
        var json = JsonDocument.Parse("""
        {
            "profile": {
                "name": "Test",
                "transportKind": "ssh",
                "hostname": "h.com",
                "port": 2222,
                "username": "u",
                "authMethod": "keyfile"
            }
        }
        """).RootElement;

        var profile = ProfileMessageHandler.DeserializeProfile(json, "profile");

        Assert.NotNull(profile);
        Assert.Equal("Test", profile!.Name);
        Assert.Equal("ssh", profile.TransportKind);
        Assert.Equal("h.com", profile.Hostname);
        Assert.Equal(2222, profile.Port);
        Assert.Equal("u", profile.Username);
        Assert.Equal("keyfile", profile.AuthMethod);
    }

    [Fact]
    public void DeserializeProfile_MissingProperty_ReturnsNull()
    {
        var json = JsonDocument.Parse("{}").RootElement;
        var result = ProfileMessageHandler.DeserializeProfile(json, "profile");
        Assert.Null(result);
    }

    [Fact]
    public void DeserializeProfile_DefaultPort_Is22()
    {
        var json = JsonDocument.Parse("""
        {
            "profile": {
                "name": "Test",
                "transportKind": "ssh",
                "hostname": "h.com"
            }
        }
        """).RootElement;

        var profile = ProfileMessageHandler.DeserializeProfile(json, "profile");
        Assert.Equal(22, profile!.Port);
    }

    // -- BuildSourceUri -------------------------------------------------------

    [Fact]
    public void BuildSourceUri_Ssh_ReturnsWorkspaceUri()
    {
        var profile = MakeSshProfile("Test");
        var uri = ProfileMessageHandler.BuildSourceUri(profile);
        Assert.Equal("workspace://user@example.com:22", uri);
    }

    [Fact]
    public void BuildSourceUri_SshWithoutAUser_LeavesTheUserOutRatherThanEmpty()
    {
        // "workspace://@host:22" parses to an EMPTY username, which nothing downstream fills in.
        var profile = MakeSshProfile("Test") with { Username = "" };
        var uri = ProfileMessageHandler.BuildSourceUri(profile);
        Assert.Equal("workspace://example.com:22", uri);
    }

    [Fact]
    public void BuildSourceUri_WslDefaultDistro_NamesNoDistro()
    {
        var profile = new ConnectionProfile { Id = "id1", Name = "WSL", TransportKind = "wsl", Distro = "" };
        Assert.Equal("wsl://", ProfileMessageHandler.BuildSourceUri(profile));
    }

    [Fact]
    public void BuildSourceUri_Wsl_ReturnsWslUri()
    {
        var profile = new ConnectionProfile
        {
            Id = "id1", Name = "WSL", TransportKind = "wsl", Distro = "Ubuntu"
        };
        Assert.Equal("wsl://Ubuntu", ProfileMessageHandler.BuildSourceUri(profile));
    }

    [Fact]
    public void BuildSourceUri_Docker_ReturnsDockerUri()
    {
        var profile = new ConnectionProfile
        {
            Id = "id1", Name = "Docker", TransportKind = "docker", Container = "myapp"
        };
        Assert.Equal("docker://myapp", ProfileMessageHandler.BuildSourceUri(profile));
    }

    [Fact]
    public void BuildSourceUri_Local_ReturnsNull()
    {
        var profile = new ConnectionProfile
        {
            Id = "id1", Name = "Local", TransportKind = "local"
        };
        Assert.Null(ProfileMessageHandler.BuildSourceUri(profile));
    }

    // -- Helpers --------------------------------------------------------------

    private async Task InvokeHandler(string type, string payloadJson)
    {
        var payload = JsonDocument.Parse(payloadJson).RootElement;
        await _handlers[type](payload);
    }

    private ParsedMessage GetLastMessage()
    {
        Assert.NotEmpty(_transport.Messages);
        var json = _transport.Messages[^1];
        var doc = JsonDocument.Parse(json);
        return new ParsedMessage(
            doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload"));
    }

    private static ConnectionProfile MakeSshProfile(string name) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = name,
        TransportKind = "ssh",
        Hostname = "example.com",
        Port = 22,
        Username = "user",
    };

    private sealed record ParsedMessage(string Type, JsonElement Payload);

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }
}
