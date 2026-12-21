using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="ObjectRowFrames"/>: a batch sends each distinct column/action list once and every row a ref to it,
/// and putting the lists back yields exactly the row a per-row frame carried; a single <c>sm.object</c> is the
/// frame it always was; an oversized row goes out reduced and says so.
/// REGRESSION GUARD (size): a 1,000-row ls-shaped batch must be well under its per-row size — if the lists go back
/// on every row, <see cref="ALsBatch_SendsTheSharedListsOnce"/> fails.
/// </summary>
public sealed class ObjectRowFramesTests
{
    private static readonly ColumnDef[] Columns =
    [
        new() { Name = "Permissions", Label = "Mode" }, new() { Name = "Owner", Label = "Owner" },
        new() { Name = "Size", Label = "Size", Align = ColumnAlign.Right }, new() { Name = "Name", Label = "Name" },
    ];
    private static readonly ObjectAction[] FileActions =
    [
        new() { Icon = "v", Label = "View", Title = "View file", ActionType = "view", Value = "{FullPath}" },
        new() { Icon = "e", Label = "Edit", Title = "Edit file", ActionType = "edit", Value = "{FullPath}" },
    ];
    private static readonly ObjectAction[] DirActions =
    [
        new() { Icon = "c", Label = "CD", Title = "Change to this directory", ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullPath"] },
    ];

    /// <summary>An ls-shaped row: shared column/action elements, a fresh List per row (as the converters do).</summary>
    internal static ObjectData Row(int n) => new()
    {
        Id = $"id-{n}",
        TypeName = "PsBash.LsEntry",
        DisplayName = $"row-{n}",
        Kind = ObjectKind.FileEntry,
        Widget = "fileGrid",
        Properties = new() { ["Name"] = $"row-{n}", ["FullPath"] = $"/work/x/row-{n}", ["SizeBytes"] = (long)n },
        Columns = new(Columns),
        ColumnValues = ["-rw-r--r--", "me", n.ToString(), $"row-{n}"],
        Actions = n % 3 == 0 ? new(DirActions) : new(FileActions),
    };

    private static string RowJson(ObjectData row) =>
        JsonSerializer.Serialize(row, JsonRpcProtocol.SerializerOptions);

    /// <summary>What the frontend's expandObjectsBatch does.</summary>
    private static List<JsonNode> Expand(string frame)
    {
        var p = JsonNode.Parse(frame)!["params"]!;
        var colSets = p["columnSets"]!.AsArray();
        var actSets = p["actionSets"]!.AsArray();
        var colRef = p["columnsRef"]!.AsArray();
        var actRef = p["actionsRef"]!.AsArray();
        var rows = new List<JsonNode>();
        var data = p["data"]!.AsArray();
        for (int i = 0; i < data.Count; i++)
        {
            var row = data[i]!.DeepClone().AsObject();
            int c = (int)colRef[i]!, a = (int)actRef[i]!;
            if (c >= 0) { Assert.False(row.ContainsKey("columns")); row["columns"] = colSets[c]!.DeepClone(); }
            if (a >= 0) { Assert.False(row.ContainsKey("actions")); row["actions"] = actSets[a]!.DeepClone(); }
            rows.Add(row);
        }
        return rows;
    }

    [Fact]
    public void ABatch_ExpandsToExactlyTheRowsAPerRowFrameCarried()
    {
        var b = new ObjectRowFrames.Builder();
        var rows = Enumerable.Range(0, 10).Select(Row).ToList();
        foreach (var r in rows) b.Add(r);
        var frame = b.Build("sm-1", "ex-1");

        var expanded = Expand(frame);
        Assert.Equal(rows.Count, expanded.Count);
        for (int i = 0; i < rows.Count; i++)
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(RowJson(rows[i])), expanded[i]), $"row {i}");

        var p = JsonNode.Parse(frame)!["params"]!;
        Assert.Single(p["columnSets"]!.AsArray());
        Assert.Equal(2, p["actionSets"]!.AsArray().Count);
        Assert.Equal("sm-1", (string?)p["sessionId"]);
        Assert.Equal(0, b.Count); // Build empties the builder
    }

    [Fact]
    public void ALsBatch_SendsTheSharedListsOnce()
    {
        var b = new ObjectRowFrames.Builder();
        var rows = Enumerable.Range(0, 1000).Select(Row).ToList();
        foreach (var r in rows) b.Add(r);
        var batched = b.Build("sm-1", "ex-1").Length;
        var perRow = rows.Sum(r => RowJson(r).Length);
        Assert.True(batched < perRow * 0.6, $"batched {batched} vs per-row {perRow}");
    }

    [Fact]
    public void PastTheSetLimit_ARowKeepsItsOwnLists()
    {
        var b = new ObjectRowFrames.Builder();
        var rows = Enumerable.Range(0, ObjectRowFrames.MaxSharedSets + 3).Select(n => Row(n) with
        {
            Columns = [new() { Name = $"c{n}", Label = $"C{n}" }],
        }).ToList();
        foreach (var r in rows) b.Add(r);
        var frame = b.Build("sm-1", "ex-1");
        var p = JsonNode.Parse(frame)!["params"]!;
        Assert.Equal(ObjectRowFrames.MaxSharedSets, p["columnSets"]!.AsArray().Count);
        Assert.Equal(-1, (int)p["columnsRef"]![ObjectRowFrames.MaxSharedSets]!);
        var expanded = Expand(frame);
        for (int i = 0; i < rows.Count; i++)
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(RowJson(rows[i])), expanded[i]), $"row {i}");
    }

    [Fact]
    public void ASingleRow_IsTheFrameSmObjectAlwaysWas()
    {
        var row = Row(7);
        var old = JsonRpcProtocol.SerializeNotification("sm.object", new { sessionId = "sm-1", executionId = "ex-1", data = row });
        Assert.Equal(old, ObjectRowFrames.Single("sm-1", "ex-1", row));
    }

    [Fact]
    public void AnOversizedRow_GoesOutReduced_AndSaysHowBigItWas()
    {
        var huge = new string('y', ObjectRowFrames.MaxRowBytes + 10);
        var row = Row(1) with
        {
            Properties = new() { ["Name"] = "row-1", ["FullPath"] = "/work/x/row-1", ["Blob"] = huge, ["Nested"] = new Dictionary<string, object?> { ["a"] = huge } },
            ColumnValues = ["-rw-r--r--", huge],
        };
        var frame = ObjectRowFrames.Single("sm-1", "ex-1", row);
        Assert.True(frame.Length < 64 * 1024, $"{frame.Length}");
        var data = JsonNode.Parse(frame)!["params"]!["data"]!;
        Assert.True((long)data["truncated"]! > ObjectRowFrames.MaxRowBytes);
        Assert.Equal("/work/x/row-1", (string?)data["properties"]!["FullPath"]); // the drop target / actions still resolve
        Assert.Null(data["properties"]!["Nested"]);
        Assert.Equal(ObjectRowFrames.MaxCellChars + 1, ((string)data["columnValues"]![1]!).Length);
        Assert.Equal("row-1", (string?)data["displayName"]);
    }

    [Fact]
    public void ARowUnderTheCap_IsNotTouched()
    {
        var row = Row(2) with { ColumnValues = ["-", new string('z', 100_000)] };
        var data = JsonNode.Parse(ObjectRowFrames.Single("sm-1", "ex-1", row))!["params"]!["data"]!;
        Assert.Null(data["truncated"]);
        Assert.Equal(100_000, ((string)data["columnValues"]![1]!).Length);
    }
}
