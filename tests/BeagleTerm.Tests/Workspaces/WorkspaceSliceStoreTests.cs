using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Workspaces;

public sealed class WorkspaceSliceStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-ws-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void Put_RequiresTheVersionTheWriterRead()
    {
        var store = new WorkspaceSliceStore(_root);

        var first = store.Put("w1", "home", 0, Json("""{"name":"Work"}"""));
        Assert.Equal(WorkspaceSliceStore.Outcome.Ok, first.Outcome);
        Assert.Equal(1, first.Row!.Version);

        // A writer that missed the first write is refused with the current row, not merged over it.
        var stale = store.Put("w1", "home", 0, Json("""{"name":"Other"}"""));
        Assert.Equal(WorkspaceSliceStore.Outcome.Conflict, stale.Outcome);
        Assert.Equal(1, stale.CurrentVersion);
        Assert.Equal("Work", stale.Row!.Value.GetProperty("name").GetString());

        var second = store.Put("w1", "home", 1, Json("""{"name":"Renamed"}"""));
        Assert.Equal(2, second.Row!.Version);
        Assert.Equal("Renamed", store.Get("w1", "home")!.Value.GetProperty("name").GetString());
    }

    [Fact]
    public void Delete_IsAlsoVersionChecked_AndForgetsTheRow()
    {
        var store = new WorkspaceSliceStore(_root);
        store.Put("w1", "k", 0, Json("1"));

        Assert.Equal(WorkspaceSliceStore.Outcome.Conflict, store.Delete("w1", "k", 5).Outcome);
        Assert.NotNull(store.Get("w1", "k"));
        Assert.Equal(WorkspaceSliceStore.Outcome.Ok, store.Delete("w1", "k", 1).Outcome);
        Assert.Null(store.Get("w1", "k"));
        Assert.Equal(WorkspaceSliceStore.Outcome.Conflict, store.Delete("w1", "k", 1).Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("with space")]
    public void Ids_ThatCouldBeAPath_AreRefused_AndNothingIsWritten(string id)
    {
        var store = new WorkspaceSliceStore(_root);

        Assert.Equal(WorkspaceSliceStore.Outcome.Invalid, store.Put(id, "k", 0, Json("1")).Outcome);
        Assert.Equal(WorkspaceSliceStore.Outcome.Invalid, store.Put("w", id, 0, Json("1")).Outcome);
        Assert.Null(store.Get(id, "k"));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public void Put_RefusesAValueOverTheCap_WithoutTouchingTheRow()
    {
        var store = new WorkspaceSliceStore(_root);
        store.Put("w", "k", 0, Json("\"small\""));

        var big = Json("\"" + new string('x', WorkspaceSliceStore.MaxValueBytes) + "\"");
        Assert.Equal(WorkspaceSliceStore.Outcome.TooLarge, store.Put("w", "k", 1, big).Outcome);
        Assert.Equal("small", store.Get("w", "k")!.Value.GetString());
    }

    [Fact]
    public void HostId_IsStableAcrossReopen_AndDistinctBetweenInstalls()
    {
        var a = new WorkspaceSliceStore(_root).HostId;
        Assert.Equal(a, new WorkspaceSliceStore(_root).HostId);
        Assert.NotEqual(a, new WorkspaceSliceStore(_root + "-other").HostId);
        Directory.Delete(_root + "-other", recursive: true);
    }

    [Fact]
    public void Rows_SurviveReopen_AndOnlyHomeRowsMakeAWorkspaceDiscoverable()
    {
        var store = new WorkspaceSliceStore(_root);
        store.Put("w1", "home", 0, Json("""{"name":"Work"}"""));
        store.Put("w1", "draft:a.txt", 0, Json("""{"text":"x"}"""));
        store.Put("w2", "draft:b.txt", 0, Json("""{"text":"y"}"""));

        var reopened = new WorkspaceSliceStore(_root);
        Assert.Equal(["draft:a.txt", "home"], reopened.List("w1").Select(r => r.Key));
        Assert.Equal(["w1"], reopened.Homes().Select(r => r.WorkspaceId));
    }

    [Fact]
    public void ARowThatCannotBeRead_IsAbsent_NotAnException()
    {
        var store = new WorkspaceSliceStore(_root);
        store.Put("w", "k", 0, Json("1"));
        var file = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(file, "{not json");

        Assert.Null(store.Get("w", "k"));
        Assert.Empty(store.List("w"));
    }

    [Fact]
    public void WorkspaceCount_IsBounded()
    {
        var store = new WorkspaceSliceStore(_root);
        for (var i = 0; i < WorkspaceSliceStore.MaxWorkspaces; i++)
            Assert.Equal(WorkspaceSliceStore.Outcome.Ok, store.Put("w" + i, "k", 0, Json("1")).Outcome);

        Assert.Equal(WorkspaceSliceStore.Outcome.Full, store.Put("one-too-many", "k", 0, Json("1")).Outcome);
        // An existing workspace can still be written to.
        Assert.Equal(WorkspaceSliceStore.Outcome.Ok, store.Put("w0", "k2", 0, Json("1")).Outcome);
    }
}
