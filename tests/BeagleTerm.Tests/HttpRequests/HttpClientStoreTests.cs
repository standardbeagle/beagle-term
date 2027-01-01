using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Http;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// Collections and environments on the host: bounded, written atomically, a bad file reported and
/// kept rather than fatal or overwritten, and a secret's value refused.
/// </summary>
public sealed class HttpClientStoreTests : IDisposable
{
    private const string HeldValue = "held-secret-value-42";
    private readonly TestTempDir _rootTemp = TestTempDir.Create("http-store");
    private string _root => _rootTemp.Path;
    private readonly HttpClientStore _store;

    public HttpClientStoreTests()
    {
        _store = new HttpClientStore(_root, text => text.Contains(HeldValue, StringComparison.Ordinal));
    }

    public void Dispose() => _rootTemp.Dispose();

    private static HttpCollection Collection(string name, int items = 1) => new()
    {
        Name = name,
        Items = Enumerable.Range(0, items)
            .Select(i => new HttpCollectionItem { Name = "r" + i, Folder = "users/admin", Request = new HttpRequestSpec { Url = "https://x.test/" + i } })
            .ToList(),
    };

    [Fact]
    public void SaveListDelete_RoundTrips_AndAssignsIds()
    {
        Assert.Null(_store.SaveCollection(Collection("api")).Error);
        Assert.Null(_store.SaveCollection(Collection("api", 2)).Error); // upsert by name

        var listed = _store.ListCollections();
        Assert.Null(listed.Problem);
        var only = Assert.Single(listed.Items);
        Assert.Equal(2, only.Items.Count);
        Assert.All(only.Items, i => Assert.False(string.IsNullOrEmpty(i.Id)));
        Assert.Equal("users/admin", only.Items[0].Folder);

        Assert.Null(_store.DeleteCollection("api").Error);
        Assert.Empty(_store.ListCollections().Items);
        Assert.NotNull(_store.DeleteCollection("api").Error);
    }

    [Fact]
    public void Writes_LeaveNoTempFiles()
    {
        for (var i = 0; i < 5; i++) _store.SaveEnvironment(new HttpEnvironment { Name = "e" + i });
        Assert.Equal([HttpClientStore.EnvironmentsFile], Directory.GetFiles(_root).Select(Path.GetFileName));
    }

    [Fact]
    public void SavingOneRequest_KeepsTheOthersInItsCollection()
    {
        Assert.Null(_store.SaveCollection(Collection("api", 2)).Error);
        var before = _store.ListCollections().Items[0].Items[1];

        Assert.Null(_store.SaveRequest("api", new HttpCollectionItem { Name = "new", Request = new HttpRequestSpec { Url = "https://x.test/new" } }).Error);
        Assert.Null(_store.SaveRequest("api", new HttpCollectionItem { Name = "r1", Request = new HttpRequestSpec { Url = "https://x.test/changed" } }).Error);

        var items = Assert.Single(_store.ListCollections().Items).Items;
        Assert.Equal(["r0", "r1", "new"], items.Select(i => i.Name));
        Assert.Equal((before.Id, before.Folder, "https://x.test/changed"), (items[1].Id, items[1].Folder, items[1].Request.Url));
    }

    [Fact]
    public void SavingOneRequest_SaysWhatItBlankedInTheOthers_Once()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, HttpClientStore.CollectionsFile),
            """{"version":1,"items":[{"name":"api","items":[{"id":"1","name":"old","request":{"url":"https://x.test/a?token=made-up"}}]}]}""");
        HttpCollectionItem Item(string name) => new() { Name = name, Request = new HttpRequestSpec { Url = "https://x.test" } };

        Assert.Equal(["old: token query parameter"], _store.SaveRequest("api", Item("new")).Redacted!);
        Assert.Null(_store.SaveRequest("api", Item("newer")).Redacted);
    }

    [Fact]
    public void SavingOneRequest_IntoANewCollection_MakesIt()
    {
        Assert.Null(_store.SaveRequest("fresh", Collection("x").Items[0]).Error);
        Assert.Equal("fresh", Assert.Single(_store.ListCollections().Items).Name);
        Assert.NotNull(_store.SaveRequest(" ", Collection("x").Items[0]).Error);
    }

    [Fact]
    public void AFileThatCannotBeOpenedNow_IsNeitherReplacedNorMovedAside()
    {
        Assert.Null(_store.SaveCollection(Collection("api", 2)).Error);
        var path = Path.Combine(_root, HttpClientStore.CollectionsFile);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(_store.ListCollections().Problem);
            Assert.NotNull(_store.SaveRequest("api", Collection("x").Items[0]).Error);
            Assert.NotNull(_store.SaveCollection(Collection("other")).Error);
        }
        Assert.Equal(2, Assert.Single(_store.ListCollections().Items).Items.Count);
        Assert.Equal([HttpClientStore.CollectionsFile], Directory.GetFiles(_root).Select(Path.GetFileName));
    }

    [Fact]
    public void Bounds_AreEnforcedOnSave()
    {
        Assert.NotNull(_store.SaveCollection(Collection("big", HttpClientStore.MaxItemsPerCollection + 1)).Error);
        Assert.NotNull(_store.SaveCollection(Collection(new string('n', HttpClientStore.MaxNameChars + 1))).Error);
        Assert.NotNull(_store.SaveCollection(Collection("  ")).Error);
        for (var i = 0; i < HttpClientStore.MaxEnvironments; i++)
            Assert.Null(_store.SaveEnvironment(new HttpEnvironment { Name = "e" + i }).Error);
        Assert.NotNull(_store.SaveEnvironment(new HttpEnvironment { Name = "one-too-many" }).Error);
        // Replacing an existing one is still allowed at the cap.
        Assert.Null(_store.SaveEnvironment(new HttpEnvironment { Name = "e0" }).Error);
    }

    [Fact]
    public void AnOversizedFile_IsReported_NotRead()
    {
        File.WriteAllBytes(Path.Combine(_root, HttpClientStore.CollectionsFile), new byte[HttpClientStore.MaxFileBytes + 1]);
        var listed = _store.ListCollections();
        Assert.Empty(listed.Items);
        Assert.NotNull(listed.Problem);
    }

    [Fact]
    public void ABadFile_IsReported_AndMovedAsideOnTheNextSave()
    {
        var path = Path.Combine(_root, HttpClientStore.EnvironmentsFile);
        File.WriteAllText(path, "{ not json");

        var listed = _store.ListEnvironments();
        Assert.Empty(listed.Items);
        Assert.Contains("not valid JSON", listed.Problem);

        var saved = _store.SaveEnvironment(new HttpEnvironment { Name = "fresh" });
        Assert.Null(saved.Error);
        Assert.NotNull(saved.Preserved);
        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(_root, saved.Preserved!)));
        Assert.Equal("fresh", Assert.Single(_store.ListEnvironments().Items).Name);
    }

    [Fact]
    public void AListedEnvironment_SavedBack_KeepsWhatTheFileHolds_AndATypedValueIsBlankedOnce()
    {
        var path = Path.Combine(_root, HttpClientStore.EnvironmentsFile);
        File.WriteAllText(path,
            """{"version":1,"items":[{"name":"e","variables":[{"name":"token","value":"made-up-1","enabled":false},{"name":"token","value":"made-up-2"},{"name":"base","value":"https://x.test"}]}]}""");
        var listed = HttpCredentials.NamesOnly(Assert.Single(_store.ListEnvironments().Items));
        Assert.All(listed.Variables, v => Assert.Equal("", v.Value));

        Assert.Null(_store.SaveEnvironment(listed).Redacted);
        Assert.Equal(["made-up-1", "made-up-2", "https://x.test"], _store.FindEnvironment("e")!.Variables.Select(v => v.Value));

        // Emptied on purpose is not "as it was listed".
        var emptied = listed with { Variables = [new HttpKeyValue { Name = "base" }, new HttpKeyValue { Name = "token", Value = "made-up-3" }] };
        Assert.Equal(["token"], _store.SaveEnvironment(emptied).Redacted!);
        Assert.Equal([("base", "", false), ("token", "", true)], _store.FindEnvironment("e")!.Variables.Select(v => (v.Name, v.Value, v.Redacted)));
        Assert.DoesNotContain("made-up", File.ReadAllText(path));
    }

    /// <summary>A listed variable whose saved value can't be found again is refused, never saved blank or with another's value.</summary>
    [Theory]
    [InlineData("renamed")]
    [InlineData("other environment")]
    [InlineData("one of two removed")]
    [InlineData("two swapped")]
    public void AListedEnvironment_ThatNoLongerMatches_IsRefused_AndTheFileStays(string change)
    {
        var path = Path.Combine(_root, HttpClientStore.EnvironmentsFile);
        File.WriteAllText(path,
            """{"version":1,"items":[{"name":"e","variables":[{"name":"token","value":"made-up-old","enabled":false},{"name":"token","value":"made-up-live"},{"name":"key","value":"made-up-key"}]}]}""");
        var before = File.ReadAllText(path);
        var listed = HttpCredentials.ForPersistence(Assert.Single(_store.ListEnvironments().Items));
        var v = listed.Variables;

        var refused = _store.SaveEnvironment(change switch
        {
            "renamed" => listed with { Variables = [v[0], v[1], v[2] with { Name = "api_key" }] },
            "other environment" => listed with { Name = "copy" },
            "one of two removed" => listed with { Variables = [v[1], v[2]] },
            _ => listed with { Variables = [v[1], v[0], v[2]] },
        });

        Assert.Contains("{{secret:NAME}}", refused.Error);
        Assert.Contains(change == "renamed" ? "api_key" : "token", refused.Error);
        Assert.Equal(before, File.ReadAllText(path));
        // Another order of different names is no loss.
        Assert.Null(_store.SaveEnvironment(listed with { Variables = [v[2], v[0], v[1]] }).Error);
        Assert.Equal(["made-up-key", "made-up-old", "made-up-live"], _store.FindEnvironment("e")!.Variables.Select(x => x.Value));
    }

    [Fact]
    public void ASecretValue_IsRefused_AReferenceIsKept()
    {
        var refused = _store.SaveEnvironment(new HttpEnvironment
        {
            Name = "prod",
            Variables = [new HttpKeyValue { Name = "token", Value = HeldValue }],
        });
        Assert.NotNull(refused.Error);
        Assert.Contains("{{secret:NAME}}", refused.Error);
        Assert.False(File.Exists(Path.Combine(_root, HttpClientStore.EnvironmentsFile)));

        var collection = Collection("c") with
        {
            Items = [new HttpCollectionItem { Name = "r", Request = new HttpRequestSpec { Url = "https://x.test", Auth = new HttpAuthSpec { Type = "bearer", Token = HeldValue } } }],
        };
        Assert.NotNull(_store.SaveCollection(collection).Error);

        Assert.Null(_store.SaveEnvironment(new HttpEnvironment
        {
            Name = "prod",
            Variables = [new HttpKeyValue { Name = "token", Value = "{{secret:API_TOKEN}}" }],
        }).Error);
        var text = File.ReadAllText(Path.Combine(_root, HttpClientStore.EnvironmentsFile));
        Assert.Contains("{{secret:API_TOKEN}}", text);
        Assert.DoesNotContain(HeldValue, text);
    }
}
