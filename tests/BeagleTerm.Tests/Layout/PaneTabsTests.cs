using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// A desktop's pane tab groups (model <c>pane-tabs</c>) belong to its daemon: each window sends a change, never its
/// copy, so two windows cannot overwrite each other. The rules are the window's too
/// (tests/fixtures/pane-tabs-vectors.json).
/// </summary>
public sealed class PaneTabsTests : IAsyncDisposable
{
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SessionStore _store = TempStore.Create();
    private readonly DesktopRpcHandler _desktops;

    public PaneTabsTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _store.Dispose();
    }

    private static JsonElement Vectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "pane-tabs-vectors.json"))).RootElement;
    }

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("cases").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheRulesTheWindowShares(string name)
    {
        var c = Vectors().GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);

        var after = PaneTabsRules.Apply(c.GetProperty("before"), c.GetProperty("change"));

        var expected = System.Text.Json.Nodes.JsonNode.Parse(c.GetProperty("after").GetRawText())!;
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(expected, after), after.ToJsonString());
    }

    private async Task<JsonElement> Desktop(string method, object payload)
    {
        _output.SetLength(0);
        await _desktops.HandleAsync(method, _client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
        var frames = Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var reply = frames.Select(f => JsonDocument.Parse(f).RootElement)
            .Last(r => r.TryGetProperty("result", out _) || r.TryGetProperty("error", out _)).Clone();
        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        return reply.GetProperty("result");
    }

    private Task<JsonElement> Fold(string processId) => Desktop("desktop.changePaneTabs",
        new { desktopId = "d1", change = new { type = "fold", host = "p1", processId, select = false } });

    [Fact]
    public async Task WhatTwoWindowsChange_IsBothKept_AndTheStateOnlyMovesForward()
    {
        await Desktop("desktop.create", new { id = "d1", name = "Work" });

        var first = (await Fold("browser-1")).GetProperty("result");
        var second = (await Fold("viewer-1")).GetProperty("result");

        Assert.True(second.GetProperty("seq").GetInt64() > first.GetProperty("seq").GetInt64());
        var procs = second.GetProperty("groups").GetProperty("p1").GetProperty("procs").EnumerateArray().Select(p => p.GetString());
        Assert.Equal(["browser-1", "viewer-1"], procs);
        var listed = (await Desktop("desktop.list", new { })).GetProperty("desktops")[0].GetProperty("attachments")[0];
        Assert.Equal("pane-tabs:d1", listed.GetProperty("id").GetString());
    }

    [Fact]
    public async Task AnEmptiedRecordLeavesNoAttachment()
    {
        await Desktop("desktop.create", new { id = "d1", name = "Work" });
        await Fold("browser-1");

        var after = await Desktop("desktop.changePaneTabs", new { desktopId = "d1", change = new { type = "unfold", processId = "browser-1" } });

        Assert.Empty(after.GetProperty("result").GetProperty("groups").EnumerateObject());
        var desktop = (await Desktop("desktop.list", new { })).GetProperty("desktops")[0];
        Assert.True(!desktop.TryGetProperty("attachments", out var rows) || rows.GetArrayLength() == 0);
    }
}
