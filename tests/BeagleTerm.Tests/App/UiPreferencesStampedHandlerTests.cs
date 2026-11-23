using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// B8, the wire: the stamped ui:pref:* surface (set with a stamp, delete, rekey, list with a
/// prefix) is answered with <c>{method}:result</c> / <c>{method}:error</c> carrying the request's
/// ids, and the plain uncorrelated messages today's callers send keep working as they did.
/// The rule itself is pinned in <c>UiPreferenceRowsTests</c>.
/// </summary>
public sealed class UiPreferencesStampedHandlerTests : IDisposable
{
    private readonly SessionStoreFixture _fixture = new();
    private readonly RecordingTransport _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public UiPreferencesStampedHandlerTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        new UiPreferencesHandler(sender, _fixture.Store!).Register((type, h) => _routes[type] = h);
    }

    public void Dispose() => _fixture.Dispose();

    private async Task<(string Type, JsonElement Payload)> Send(string type, string json)
    {
        _transport.Messages.Clear();
        await _routes[type](JsonDocument.Parse(json).RootElement);
        var doc = JsonDocument.Parse(Assert.Single(_transport.Messages));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    [Fact]
    public void TheStampedMessages_AreRegistered()
    {
        Assert.True(_routes.ContainsKey("ui:pref:delete"));
        Assert.True(_routes.ContainsKey("ui:pref:rekey"));
    }

    [Fact]
    public async Task AStampedSet_IsAnsweredWithItsIds_AppliedAndTheRow()
    {
        var (type, p) = await Send("ui:pref:set", """
            { "key": "inbox.t.agent:a1", "value": "{\"w\":1}", "inc": "a1", "turn": 1, "rev": 0, "by": "win-1",
              "correlationId": "c1" }
            """);

        Assert.Equal("ui:pref:set:result", type);
        Assert.Equal("c1", p.GetProperty("correlationId").GetString());
        Assert.True(p.GetProperty("applied").GetBoolean());
        var current = p.GetProperty("current");
        Assert.Equal("{\"w\":1}", current.GetProperty("value").GetString());
        Assert.Equal("a1", current.GetProperty("inc").GetString());
        Assert.Equal(1, current.GetProperty("turn").GetInt64());
        Assert.Equal("win-1", current.GetProperty("by").GetString());
        Assert.False(current.GetProperty("deleted").GetBoolean());
        Assert.True(current.GetProperty("seq").GetInt64() > 0);
    }

    [Fact]
    public async Task ARefusedSet_SaysWhy_AndHandsBackTheStoredRow()
    {
        await Send("ui:pref:set", """{ "key": "inbox.t.x", "value": "turn 5", "inc": "i", "turn": 5, "rev": 0, "by": "w" }""");

        var (type, p) = await Send("ui:pref:set",
            """{ "key": "inbox.t.x", "value": "turn 4", "inc": "i", "turn": 4, "rev": 3, "by": "w", "correlationId": "c2" }""");

        Assert.Equal("ui:pref:set:result", type);
        Assert.False(p.GetProperty("applied").GetBoolean());
        Assert.Equal("stale-turn", p.GetProperty("reason").GetString());
        Assert.Equal("turn 5", p.GetProperty("current").GetProperty("value").GetString());
    }

    [Fact]
    public async Task Delete_OutsideInbox_IsRefused_WithItsIds()
    {
        var (type, p) = await Send("ui:pref:delete",
            """{ "key": "sidebar.width", "inc": "i", "turn": 1, "rev": 0, "by": "w", "correlationId": "c3" }""");

        Assert.Equal("ui:pref:delete:error", type);
        Assert.Equal("c3", p.GetProperty("correlationId").GetString());
        Assert.Contains("inbox.", p.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_LeavesATombstone_TheListReportsAsDeleted()
    {
        await Send("ui:pref:set", """{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": 1, "rev": 0, "by": "w" }""");

        var (type, p) = await Send("ui:pref:delete", """{ "key": "inbox.t.x", "inc": "i", "turn": 1, "rev": 1, "by": "w" }""");

        Assert.Equal("ui:pref:delete:result", type);
        Assert.True(p.GetProperty("applied").GetBoolean());
        Assert.True(p.GetProperty("current").GetProperty("deleted").GetBoolean());
    }

    [Theory]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": 1, "rev": 0 }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": -1, "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": 1.5, "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": "1", "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "", "turn": 1, "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": "v", "inc": "i", "turn": 9007199254740992, "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.", "value": "v", "inc": "i", "turn": 1, "rev": 0, "by": "w" }""")]
    [InlineData("""{ "key": "inbox.t.x", "value": 5, "inc": "i", "turn": 1, "rev": 0, "by": "w" }""")]
    public async Task AMalformedStampedSet_IsAFixedError_AndStoresNothing(string json)
    {
        var (type, p) = await Send("ui:pref:set", json);

        Assert.Equal("ui:pref:set:error", type);
        Assert.DoesNotContain("Exception", p.GetProperty("error").GetString());
        Assert.Empty(_fixture.Store!.ListUiPreferenceRows("inbox.").Rows);
    }

    [Fact]
    public async Task Rekey_RepliesWithTheRowUnderTo()
    {
        await Send("ui:pref:set", """{ "key": "inbox.t.agent:old", "value": "v", "inc": "old", "turn": 3, "rev": 0, "by": "w" }""");

        var (type, p) = await Send("ui:pref:rekey",
            """{ "from": "inbox.t.agent:old", "to": "inbox.t.agent:new", "toInc": "new", "correlationId": "c4" }""");

        Assert.Equal("ui:pref:rekey:result", type);
        Assert.Equal("c4", p.GetProperty("correlationId").GetString());
        Assert.True(p.GetProperty("applied").GetBoolean());
        Assert.Equal("inbox.t.agent:new", p.GetProperty("to").GetString());
        Assert.Equal("new", p.GetProperty("current").GetProperty("inc").GetString());
        Assert.Equal(0, p.GetProperty("current").GetProperty("turn").GetInt64());

        var (_, late) = await Send("ui:pref:set",
            """{ "key": "inbox.t.agent:old", "value": "late", "inc": "old", "turn": 4, "rev": 0, "by": "w" }""");
        Assert.False(late.GetProperty("applied").GetBoolean());
        Assert.Equal("inbox.t.agent:new", late.GetProperty("current").GetProperty("movedTo").GetString());
    }

    [Theory]
    [InlineData("""{ "from": "inbox.t.a", "to": "inbox.t.a", "toInc": "x" }""")]
    [InlineData("""{ "from": "sidebar.width", "to": "inbox.t.a", "toInc": "x" }""")]
    [InlineData("""{ "from": "inbox.t.a", "to": "inbox.t.b" }""")]
    public async Task AMalformedRekey_IsAFixedError(string json)
    {
        var (type, _) = await Send("ui:pref:rekey", json);

        Assert.Equal("ui:pref:rekey:error", type);
    }

    [Fact]
    public async Task ListWithAPrefix_IsCorrelated_AndCarriesRowsAndMaxSeq()
    {
        await Send("ui:pref:set", """{ "key": "inbox.t.a", "value": "1", "inc": "i", "turn": 1, "rev": 0, "by": "w" }""");
        await Send("ui:pref:set", """{ "key": "sidebar.width", "value": "240" }""");

        var (type, p) = await Send("ui:pref:list", """{ "prefix": "inbox.", "correlationId": "c5" }""");

        Assert.Equal("ui:pref:list:result", type);
        Assert.Equal("c5", p.GetProperty("correlationId").GetString());
        var row = Assert.Single(p.GetProperty("prefs").EnumerateArray());
        Assert.Equal("inbox.t.a", row.GetProperty("key").GetString());
        var maxSeq = p.GetProperty("maxSeq").GetInt64();
        Assert.True(maxSeq >= row.GetProperty("seq").GetInt64());

        var (_, empty) = await Send("ui:pref:list", $$"""{ "prefix": "inbox.", "afterSeq": {{maxSeq}}, "correlationId": "c6" }""");
        Assert.Empty(empty.GetProperty("prefs").EnumerateArray());
    }

    // -- today's callers, unchanged -----------------------------------------------------

    [Fact]
    public async Task ThePlainSet_StillAnswersSaved_AndThePlainListIsAKeyValueMap()
    {
        var (savedType, saved) = await Send("ui:pref:set", """{ "key": "sidebar.width", "value": "240" }""");
        Assert.Equal("ui:pref:saved", savedType);
        Assert.Equal("sidebar.width", saved.GetProperty("key").GetString());

        var (listType, list) = await Send("ui:pref:list", "{}");
        Assert.Equal("ui:pref:list:result", listType);
        Assert.Equal("240", list.GetProperty("prefs").GetProperty("sidebar.width").GetString());
    }

    /// <summary>A thread mark written unconditionally would step around the rule.</summary>
    [Fact]
    public async Task ThePlainSet_UnderInbox_IsRefused()
    {
        var (type, _) = await Send("ui:pref:set", """{ "key": "inbox.t.a", "value": "v" }""");

        Assert.Equal("ui:pref:error", type);
        Assert.Empty(_fixture.Store!.ListUiPreferenceRows("inbox.").Rows);
    }

    [Fact]
    public async Task ThePlainList_DoesNotShowTombstones()
    {
        await Send("ui:pref:set", """{ "key": "inbox.t.a", "value": "1", "inc": "i", "turn": 1, "rev": 0, "by": "w" }""");
        await Send("ui:pref:delete", """{ "key": "inbox.t.a", "inc": "i", "turn": 1, "rev": 1, "by": "w" }""");

        var (_, list) = await Send("ui:pref:list", "{}");

        Assert.False(list.GetProperty("prefs").TryGetProperty("inbox.t.a", out _));
    }

    /// <summary>Tombstones older than the retention are pruned when the handler is built (backend start).</summary>
    [Fact]
    public void BuildingTheHandler_PrunesOldTombstones()
    {
        var store = _fixture.Store!;
        store.WriteUiPreferenceRow("inbox.t.old", "", new UiPreferenceStamp("i", 1, 0, "w"), delete: true);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE ui_preferences SET deleted_at = @t WHERE key = 'inbox.t.old'";
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.AddDays(-8).ToString("o"));
            cmd.ExecuteNonQuery();
        }

        _ = new UiPreferencesHandler(new MessageSender(new RecordingTransport(), new JsonSerializerOptions()), store);

        Assert.Empty(store.ListUiPreferenceRows("inbox.").Rows);
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
#pragma warning disable CS0067 // never raised: replies are what these tests read
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
