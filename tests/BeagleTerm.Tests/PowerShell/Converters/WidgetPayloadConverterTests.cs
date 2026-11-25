using System.Collections;
using System.Management.Automation;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.PowerShell.Converters;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Converters;

/// <summary>
/// The kinds whose widget reads ONE object's structure — a query result, an HTTP response, a
/// complexity report — get their payload converted as data, not as table cells. The cell conversion
/// turns a nested PSCustomObject into its "@{k=v}" text and keeps ten items of any list: a 15-row
/// query reached the grid as ten "System.Collections.DictionaryEntry" strings. Each object here is
/// built the way the cmdlet builds it (DbFunctions.ps1, ApiFunctions.ps1, CodeFunctions.ps1).
/// </summary>
[Trait("Category", "Converters")]
public class WidgetPayloadConverterTests
{
    /// <summary>A real PSCustomObject with note properties, as <c>[PSCustomObject]@{...}</c> makes.</summary>
    private static PSObject Custom(string? typeName, params (string Name, object? Value)[] props)
    {
        var ps = new PSObject();
        if (typeName != null) ps.TypeNames.Insert(0, typeName);
        foreach (var (name, value) in props)
            ps.Properties.Add(new PSNoteProperty(name, value));
        return ps;
    }

    [Fact]
    public void DbQueryResult_KeepsEveryRowAndColumnAsObjects()
    {
        var columns = new object[]
        {
            Custom(null, ("Name", "id"), ("DataType", "INTEGER"), ("IsNullable", false), ("IsPrimaryKey", true)),
            Custom(null, ("Name", "name"), ("DataType", "TEXT"), ("IsNullable", true), ("IsPrimaryKey", false)),
        };
        var rows = Enumerable.Range(1, 15)
            .Select(i => (object)new Hashtable { ["id"] = i, ["name"] = $"user{i}" })
            .ToArray();
        var ps = Custom("BeagleDbQueryResult",
            ("__BeagleWidget", "dbResultGrid"), ("Columns", columns), ("Rows", rows), ("RowCount", 15),
            ("Truncated", false), ("AffectedRows", 0), ("ExecutionTime", "1.5"), ("Query", "SELECT * FROM users"),
            ("IsNonQuery", false), ("Error", null));

        var data = new DbObjectConverter().TryConvert(ps)!;

        Assert.Equal("dbResultGrid", data.Widget);
        var rowList = Assert.IsType<List<object?>>(data.Properties["Rows"]);
        Assert.Equal(15, rowList.Count);
        var last = Assert.IsType<Dictionary<string, object?>>(rowList[14]);
        Assert.Equal(15, last["id"]);
        Assert.Equal("user15", last["name"]);
        var colList = Assert.IsType<List<object?>>(data.Properties["Columns"]);
        var first = Assert.IsType<Dictionary<string, object?>>(colList[0]);
        Assert.Equal("id", first["Name"]);
        Assert.Equal("INTEGER", first["DataType"]);
        // The table row is unchanged.
        Assert.Equal(["15", "0", "1.5", "SELECT * FROM users"], data.ColumnValues);
    }

    [Fact]
    public void DbSession_KeepsTheCellConversion()
    {
        var ps = Custom("BeagleDbSession", ("Name", "db"), ("Tags", Enumerable.Range(0, 12).ToArray()));

        var data = new DbObjectConverter().TryConvert(ps)!;

        Assert.Equal(10, Assert.IsType<List<object?>>(data.Properties["Tags"]).Count);
    }

    [Fact]
    public void ApiResponse_SendsHeadersAsAMap_AndRequestAndTimingAsObjectsInMilliseconds()
    {
        var headers = Enumerable.Range(0, 12).ToDictionary(i => $"X-H{i}", i => $"v{i}");
        var request = new ApiRequest
        {
            Method = "POST", Uri = "https://api.example.test/items",
            Headers = new() { ["Accept"] = "application/json" },
            Body = "{\"a\":1}", ContentType = "application/json",
        };
        var timing = new ApiTimingInfo
        {
            Total = TimeSpan.FromMilliseconds(150),
            ServerProcessing = TimeSpan.FromMilliseconds(100),
            ContentDownload = TimeSpan.FromMilliseconds(20),
        };
        var ps = Custom("BeagleApiResponse",
            ("__BeagleWidget", "apiResponse"), ("StatusCode", 201), ("StatusDescription", "Created"),
            ("Headers", headers), ("Body", "{\"id\":7}"), ("RawBody", "{\"id\":7}"),
            ("ContentType", "application/json"), ("ContentLength", 8L), ("Timing", timing),
            ("Request", request), ("Method", "POST"), ("Url", request.Uri), ("Duration", timing.Total.ToString()));

        var data = new ApiObjectConverter().TryConvert(ps)!;

        var sentHeaders = Assert.IsType<Dictionary<string, object?>>(data.Properties["Headers"]);
        Assert.Equal(12, sentHeaders.Count);
        Assert.Equal("v11", sentHeaders["X-H11"]);

        var sentTiming = Assert.IsType<Dictionary<string, object?>>(data.Properties["Timing"]);
        Assert.Equal(150.0, (double)sentTiming["Total"]!, 3);
        Assert.Equal(100.0, (double)sentTiming["ServerProcessing"]!, 3);
        Assert.Equal(20.0, (double)sentTiming["ContentDownload"]!, 3);

        var sentRequest = Assert.IsType<Dictionary<string, object?>>(data.Properties["Request"]);
        Assert.Equal("POST", sentRequest["Method"]);
        Assert.Equal("https://api.example.test/items", sentRequest["Uri"]);
        Assert.Equal("{\"a\":1}", sentRequest["Body"]);
        Assert.Equal("application/json",
            Assert.IsType<Dictionary<string, object?>>(sentRequest["Headers"])["Accept"]);
    }

    [Fact]
    public void ApiResponse_WithNoRequestOrTiming_LeavesThemNull()
    {
        var ps = Custom("BeagleApiResponse", ("StatusCode", 0), ("Timing", null), ("Request", null));

        var data = new ApiObjectConverter().TryConvert(ps)!;

        Assert.Null(data.Properties["Timing"]);
        Assert.Null(data.Properties["Request"]);
    }

    [Fact]
    public void CodeComplexity_KeepsEveryFunctionAsAnObject()
    {
        var funcs = Enumerable.Range(1, 12)
            .Select(i => (object)Custom(null, ("Name", $"F{i}"), ("Line", i * 10), ("CyclomaticComplexity", i),
                ("NestingDepth", 1), ("LinesOfCode", 5), ("Signature", $"void F{i}()")))
            .ToArray();
        var ps = Custom("BeagleCodeComplexity",
            ("FilePath", "/src/a.cs"), ("Language", "CSharp"), ("TotalLines", 200), ("CodeLines", 150),
            ("CommentLines", 20), ("BlankLines", 30), ("FunctionCount", 12), ("MaxComplexity", 12),
            ("AvgComplexity", 6.5), ("Functions", funcs), ("__BeagleWidget", "codeGrid"));

        var data = new CodeObjectConverter().TryConvert(ps)!;

        var list = Assert.IsType<List<object?>>(data.Properties["Functions"]);
        Assert.Equal(12, list.Count);
        Assert.Equal("F12", Assert.IsType<Dictionary<string, object?>>(list[11])["Name"]);
    }

    [Fact]
    public void CodeSymbolRows_KeepTheCellConversion()
    {
        var ps = Custom("BeagleCodeType", ("Name", "T"), ("Kind", "Class"), ("FilePath", "/a.cs"),
            ("Interfaces", Enumerable.Range(0, 12).Select(i => $"I{i}").ToArray()));

        var data = new CodeObjectConverter().TryConvert(ps)!;

        Assert.Equal(10, Assert.IsType<List<object?>>(data.Properties["Interfaces"]).Count);
    }
}
