using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// <c>surface.publish</c> — a published widget (agnt's incident table, its process list): owned by the
/// process its token proves, replaced in place by publishing the same name, its document validated and
/// rebuilt by the daemon, and kept as an ended record when its publisher exits.
/// </summary>
public partial class SurfaceRpcTests
{
    private static object Incidents(int rows = 2, string name = "agnt.incidents", string status = "error") => new
    {
        name,
        document = new
        {
            kind = "table",
            title = "Incidents",
            caption = "2 open",
            columns = new object[] { new { key = "time", label = "Time" }, new { key = "message", label = "Message", align = "left" }, "count" },
            rows = Enumerable.Range(1, rows).Select(i => new
            {
                id = "inc-" + i, status,
                cells = new Dictionary<string, object?> { ["time"] = "12:0" + i, ["message"] = "TypeError " + i, ["count"] = i },
            }).ToArray(),
        },
    };

    /// <summary>A second terminal on the same daemon, with its own token, for the "not yours" cases.</summary>
    private static (string Id, string Token) SeedOther(Rig rig)
    {
        var id = "p-other-" + Guid.NewGuid().ToString("N")[..8];
        var other = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, new QuietPty(), onExited: null, hasScreen: true);
        other.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(other);
        return (id, ProcessTokens.Issue(id));
    }

    private static Dictionary<string, object?> With(object args, string key, object? value)
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!;
        d[key] = value;
        return d;
    }

    [Fact]
    public void ARowMayCarryWhatItsColumnsSortBy()
    {
        static PublishedWidget.Outcome Of(string sort) => PublishedWidget.Sanitize(JsonDocument.Parse(
            $$"""{"kind":"table","columns":["when"],"rows":[{"cells":{"when":"2 Jan"},"sort":{{sort}}}]}""").RootElement);

        // A key no column shows is dropped, as its cell would be.
        var sort = Of("""{"when":17.5,"nobody":1}""").Data.GetProperty("rows")[0].GetProperty("sort");
        Assert.Equal("""{"when":17.5}""", sort.GetRawText());
        Assert.Contains("row 1", Of("""{"when":"soon"}""").Error);
        Assert.Contains("row 1", Of("""{"when":1e999}""").Error);
        Assert.Contains("row 1", Of("7").Error);
    }

    // ---- ownership ----------------------------------------------------------------------------

    [Fact]
    public async Task Publish_IsOwnedByTheProcessTheTokenProves_AndMarkedPublished()
    {
        var rig = NewRig();
        var s = Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents())).GetProperty("surface");

        Assert.Equal("agnt.incidents", s.GetProperty("id").GetString());
        Assert.Equal("p-agent", s.GetProperty("ownerProcessId").GetString());
        Assert.Equal("table", s.GetProperty("kind").GetString());
        Assert.Equal("panel", s.GetProperty("placement").GetString());
        Assert.True(s.GetProperty("published").GetBoolean());
        Assert.Equal("Incidents", s.GetProperty("title").GetString());
        Assert.True(DispatchOrdering.HasPolicy("surface.publish"));
    }

    [Fact]
    public async Task Publish_WithoutAToken_IsRefused_AndStoresNothing()
    {
        var rig = NewRig();
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.publish", Incidents())));
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.publish", With(Incidents(), "as", "p-agent"))));
        Assert.Empty(rig.Handler.Store.List());
    }

    [Fact]
    public async Task AnotherProcess_CannotReplaceOrRemoveYourWidget()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents(rows: 2)));
        var (otherId, otherToken) = SeedOther(rig);

        // Claiming to be the owner: refused outright.
        Assert.Equal("not-you", Reason(await CallAsync(rig, rig.Stranger, "surface.publish",
            With(With(Incidents(rows: 9), "as", "p-agent"), ProcessTokens.Param, otherToken))));
        // Publishing the same name as itself: its OWN widget, beside mine, never over it.
        var theirs = Result(await CallAsync(rig, rig.Stranger, "surface.publish",
            With(Incidents(rows: 5), ProcessTokens.Param, otherToken))).GetProperty("surface");
        Assert.Equal(otherId, theirs.GetProperty("ownerProcessId").GetString());
        Assert.Equal(2, rig.Handler.Store.Get("p-agent", "agnt.incidents")!.Data.GetProperty("rows").GetArrayLength());

        // Removing it: by naming me, refused; as itself, it has no such widget of mine to remove.
        Assert.Equal("not-you", Reason(await CallAsync(rig, rig.Stranger, "surface.close",
            new Dictionary<string, object?> { ["as"] = "p-agent", ["id"] = "agnt.incidents", [ProcessTokens.Param] = otherToken })));
        Assert.Equal("no-surface", Reason(await CallAsync(rig, rig.Stranger, "surface.close",
            new Dictionary<string, object?> { ["ownerProcessId"] = "p-agent", ["id"] = "agnt.other", [ProcessTokens.Param] = otherToken })));
        Result(await CallAsync(rig, rig.Stranger, "surface.close",
            new Dictionary<string, object?> { ["ownerProcessId"] = "p-agent", ["id"] = "agnt.incidents", [ProcessTokens.Param] = otherToken }));
        // That close removed ITS widget (the owner a live caller acts as is itself), and mine is still there.
        Assert.Null(rig.Handler.Store.Get(otherId, "agnt.incidents"));
        Assert.NotNull(rig.Handler.Store.Get("p-agent", "agnt.incidents"));
        // A token-less caller removes nothing.
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.close", new { @as = "p-agent", id = "agnt.incidents" })));
        Assert.NotNull(rig.Handler.Store.Get("p-agent", "agnt.incidents"));
    }

    [Fact]
    public async Task TheOwner_RemovesItsWidget_AndTheWindowHearsIt()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true, window = true });
        Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents()));
        Result(await CallAsync(rig, rig.Cli, "surface.close", new { id = "agnt.incidents" }));

        Assert.Null(rig.Handler.Store.Get("p-agent", "agnt.incidents"));
        Assert.Equal("closed", (await NotificationAsync(rig.Gui, "surface.removed")).GetProperty("reason").GetString());
    }

    // ---- replace in place ---------------------------------------------------------------------

    [Fact]
    public async Task Republishing_TheSameName_ReplacesItInPlace()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true, window = true });
        Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents(rows: 2)));
        var first = rig.Handler.Store.Get("p-agent", "agnt.incidents")!.Seq;
        Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents(rows: 3, status: "warn")));

        var now = Assert.Single(rig.Handler.Store.List());
        Assert.True(now.Seq > first);
        Assert.Equal(3, now.Data.GetProperty("rows").GetArrayLength());
        // A changed frame for the same key carrying the new rows, and no removal in between: the window
        // swaps the card's data rather than dropping and re-adding it.
        var deadline = DateTime.UtcNow + Bound;
        JsonElement changed;
        while (true)
        {
            changed = Frames(rig.Gui)
                .Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "surface.changed")
                .Select(f => f.GetProperty("params").GetProperty("surface"))
                .FirstOrDefault(x => x.GetProperty("seq").GetInt64() == now.Seq);
            if (changed.ValueKind != JsonValueKind.Undefined) break;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("no surface.changed for the republish");
            await Task.Delay(10);
        }
        Assert.Equal("agnt.incidents", changed.GetProperty("id").GetString());
        Assert.Equal("warn", changed.GetProperty("data").GetProperty("rows")[0].GetProperty("status").GetString());
        Assert.DoesNotContain(Frames(rig.Gui), f => f.TryGetProperty("method", out var m) && m.GetString() == "surface.removed");
    }

    [Fact]
    public async Task APublishedWidget_ChangesOnlyByBeingPublishedAgain()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents()));

        Assert.Equal("published", Reason(await CallAsync(rig, rig.Cli, "surface.post", new
        {
            id = "agnt.incidents", kind = "table", data = new { rows = new[] { new { raw = "<b>x</b>" } } },
        })));
        Assert.Equal("published", Reason(await CallAsync(rig, rig.Cli, "surface.update", new
        {
            id = "agnt.incidents", data = new { rows = Array.Empty<object>() },
        })));
    }

    [Fact]
    public async Task Publishing_OverAnOrdinarySurface_IsRefused()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.post", new { id = "agnt.incidents", kind = "markdown", data = new { markdown = "hi" } }));
        Assert.Equal("name-taken", Reason(await CallAsync(rig, rig.Cli, "surface.publish", Incidents())));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("consent:x")]
    public async Task Publish_WithABadName_IsRefused(string name)
    {
        var rig = NewRig();
        var args = name.StartsWith("consent", StringComparison.Ordinal)
            ? With(Incidents(), "name", UserConsent.IdPrefix + "x")
            : With(Incidents(), "name", name);
        Assert.Equal("bad-id", Reason(await CallAsync(rig, rig.Cli, "surface.publish", args)));
    }

    // ---- the owner exiting --------------------------------------------------------------------

    [Fact]
    public async Task OwnerExit_KeepsTheWidget_AsEnded_ReadOnly_AndAnyoneMayClearIt()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Cli, "surface.publish", With(Incidents(), "document", new
        {
            kind = "list", items = new[] { new { id = "a", label = "dev server", status = "ok" } },
            actions = new[] { new { id = "restart", label = "Restart" } },
        })));
        rig.Processes.ProcessGone!("p-agent");

        var ended = rig.Handler.Store.Get("p-agent", "agnt.incidents")!;
        Assert.Equal("closed", ended.State);
        Assert.True(ended.Published);
        Assert.Empty(ended.Actions);
        Assert.Equal("dev server", ended.Data.GetProperty("items")[0].GetProperty("label").GetString());
        // Nobody publishes over an ended one — its owner is gone.
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.publish", With(Incidents(), "as", "p-agent"))));
        Result(await CallAsync(rig, rig.Stranger, "surface.close", new { ownerProcessId = "p-agent", id = "agnt.incidents" }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "agnt.incidents"));
    }

    [Fact]
    public void EndedWidgets_AreBounded_LikeEveryEndedRecord()
    {
        var store = new SurfaceStore();
        for (var i = 0; i < SurfaceStore.MaxEnded + 5; i++)
        {
            var owner = "gone-" + i;
            Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record(owner, "w", published: true)));
            store.OwnerGone(owner);
        }
        var left = store.List();
        Assert.Equal(SurfaceStore.MaxEnded, left.Count);
        Assert.All(left, r => Assert.Equal("closed", r.State));
        Assert.DoesNotContain(left, r => r.OwnerProcessId == "gone-0"); // the oldest went first
    }

    [Fact]
    public void AnUnpublishedPanel_StillGoesWithItsOwner()
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "panel", published: false));
        store.OwnerGone("p1");
        Assert.Empty(store.List());
    }

    private static SurfaceRecord Record(string owner, string id, bool published) =>
        new(id, owner, new SurfaceEmitter(owner, "agnt", null), "rpc", "table", null, "panel",
            JsonSerializer.SerializeToElement(new { columns = new[] { "a" }, rows = Array.Empty<object>() }), [], "fresh", 1,
            DateTime.UtcNow, 64, Published: published);

    // ---- bounds and sanitising ----------------------------------------------------------------

    [Fact]
    public async Task TheStoredDocument_IsRebuilt_FromWhatTheDaemonAccepted()
    {
        var rig = NewRig();
        var s = Result(await CallAsync(rig, rig.Cli, "surface.publish", new
        {
            name = "agnt.procs",
            document = new
            {
                kind = "table",
                title = "Pro\u0007cesses",
                script = "<script>alert(1)</script>",
                columns = new object[] { new { key = "name", label = "Na\u001bme", onclick = "x" } },
                rows = new object[]
                {
                    new
                    {
                        id = 7, status = "ok", style = "color:red",
                        cells = new Dictionary<string, object?> { ["name"] = "dev\nserver\u0000" + new string('x', 900), ["hidden"] = "dropped" },
                    },
                },
            },
        })).GetProperty("surface");

        Assert.Equal("Processes", s.GetProperty("title").GetString());
        var data = s.GetProperty("data");
        Assert.False(data.TryGetProperty("script", out _));
        var col = data.GetProperty("columns")[0];
        Assert.Equal("Name", col.GetProperty("label").GetString());
        Assert.False(col.TryGetProperty("onclick", out _));
        var row = data.GetProperty("rows")[0];
        Assert.Equal("7", row.GetProperty("id").GetString());
        Assert.False(row.TryGetProperty("style", out _));
        var cells = row.GetProperty("cells");
        Assert.False(cells.TryGetProperty("hidden", out _));
        var name = cells.GetProperty("name").GetString()!;
        Assert.StartsWith("dev server", name);
        Assert.Equal(PublishedWidget.MaxCellChars, name.Length);
        Assert.DoesNotContain(name, c => char.IsControl(c));
    }

    [Theory]
    [InlineData("""{"kind":"pie","rows":[]}""", "kind")]
    [InlineData("""{"kind":"table","rows":[]}""", "columns")]
    [InlineData("""{"kind":"table","columns":["a"],"rows":[{"cells":{"a":{"nested":1}}}]}""", "string, number")]
    [InlineData("""{"kind":"table","columns":["a"],"rows":[{"cells":{"a":[1]}}]}""", "string, number")]
    [InlineData("""{"kind":"table","columns":["a"],"rows":[{"status":"exploded","cells":{}}]}""", "status")]
    [InlineData("""{"kind":"table","columns":["a"],"rows":[{"id":"x","cells":{}},{"id":"x","cells":{}}]}""", "twice")]
    [InlineData("""{"kind":"table","columns":["a","a"],"rows":[]}""", "twice")]
    [InlineData("""{"kind":"table","columns":[{"key":"has space"}],"rows":[]}""", "key")]
    [InlineData("""{"kind":"table","columns":["a"],"rows":[{"a":1}]}""", "cells")]
    [InlineData("""{"kind":"list","items":[{"id":"a"}]}""", "label")]
    [InlineData("""{"kind":"chart","series":[{"name":"s","points":[["a","b"]]}]}""", "finite")]
    [InlineData("""{"kind":"chart","type":"donut","series":[]}""", "type")]
    [InlineData("""[1,2]""", "object")]
    public void AMalformedDocument_IsRefused_SayingWhatWasWrong(string json, string says)
    {
        var outcome = PublishedWidget.Sanitize(JsonDocument.Parse(json).RootElement);
        Assert.NotNull(outcome.Error);
        Assert.Contains(says, outcome.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("pie")]
    [InlineData("scatter")]
    public void PieAndScatterCharts_AreAccepted_AsTheWindowDrawsThem(string type)
    {
        var outcome = PublishedWidget.Sanitize(JsonDocument.Parse($$"""{"kind":"chart","type":"{{type}}","series":[{"name":"s","points":[["a",3],["b",1]]}]}""").RootElement);
        Assert.Null(outcome.Error);
        Assert.Equal(type, outcome.Data.GetProperty("type").GetString());
    }

    [Fact]
    public void RowAndColumnCaps_AreCheckedBeforeAnythingIsBuilt()
    {
        var rows = string.Join(",", Enumerable.Repeat("""{"cells":{}}""", PublishedWidget.MaxRows + 1));
        Assert.Contains("at most", PublishedWidget.Sanitize(JsonDocument.Parse($$"""{"columns":["a"],"rows":[{{rows}}]}""").RootElement).Error);
        var cols = string.Join(",", Enumerable.Range(0, PublishedWidget.MaxColumns + 1).Select(i => $"\"c{i}\""));
        Assert.Contains("columns", PublishedWidget.Sanitize(JsonDocument.Parse($$"""{"columns":[{{cols}}],"rows":[]}""").RootElement).Error);
        var points = string.Join(",", Enumerable.Repeat("[1,2]", PublishedWidget.MaxPoints + 1));
        Assert.Contains("points", PublishedWidget.Sanitize(JsonDocument.Parse($$"""{"kind":"chart","series":[{"points":[{{points}}]}]}""").RootElement).Error);
    }

    [Fact]
    public async Task ADocumentOverTheByteCap_IsRefused_AndNothingIsStored()
    {
        var rig = NewRig();
        var big = new string('x', PublishedWidget.MaxCellChars);
        var reply = await CallAsync(rig, rig.Cli, "surface.publish", new
        {
            name = "agnt.big",
            document = new
            {
                columns = Enumerable.Range(0, 4).Select(i => "c" + i).ToArray(),
                rows = Enumerable.Range(0, PublishedWidget.MaxRows).Select(_ => new
                {
                    cells = new Dictionary<string, object?> { ["c0"] = big, ["c1"] = big, ["c2"] = big, ["c3"] = big },
                }).ToArray(),
            },
        });
        Assert.Equal("too-large", Reason(reply));
        Assert.Empty(rig.Handler.Store.List());
    }

    [Fact]
    public async Task ABadDocument_IsRefusedAsSuch_OverTheWire()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.publish", new { name = "agnt.x", document = new { kind = "table" } });
        Assert.Equal("bad-document", Reason(reply));
        Assert.Contains("columns", reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task AChart_AndAList_AreAcceptedAndNormalised()
    {
        var rig = NewRig();
        var chart = Result(await CallAsync(rig, rig.Cli, "surface.publish", new
        {
            name = "agnt.rps",
            document = new
            {
                kind = "chart", type = "bar", y = new { label = "req/s" },
                series = new object[] { new { name = "proxy", points = new object[] { new object[] { "12:00", 4 }, new { x = "12:01", y = 7.5 } } } },
            },
        })).GetProperty("surface");
        Assert.Equal("chart", chart.GetProperty("kind").GetString());
        var p = chart.GetProperty("data").GetProperty("series")[0].GetProperty("points")[1];
        Assert.Equal("12:01", p[0].GetString());
        Assert.Equal(7.5, p[1].GetDouble());
        Assert.Equal("req/s", chart.GetProperty("data").GetProperty("y").GetProperty("label").GetString());

        var list = Result(await CallAsync(rig, rig.Cli, "surface.publish", new
        {
            name = "agnt.servers",
            document = new { kind = "list", items = new[] { new { id = "dev", label = "dev", detail = ":5173", badge = "up", status = "ok" } } },
        })).GetProperty("surface");
        Assert.Equal("ok", list.GetProperty("data").GetProperty("items")[0].GetProperty("status").GetString());
    }
}
