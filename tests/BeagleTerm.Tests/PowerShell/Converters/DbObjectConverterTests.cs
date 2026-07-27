using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class DbObjectConverterTests
{
    private readonly DbObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleDbSession_ReturnsDbSessionKind()
    {
        var psObject = CreatePsObject("BeagleDbSession", new
        {
            Name = "mydb",
            Provider = "SQLite",
            Database = "main",
            Server = ":memory:",
            IsConnected = "True",
            ServerVersion = "3.42.0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.DbSession, result.Kind);
        Assert.Null(result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleDbQueryResult_ReturnsDbQueryResultKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 100,
            AffectedRows = 0,
            ExecutionTime = "15",
            Query = "SELECT * FROM users"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.DbQueryResult, result.Kind);
        Assert.Equal("dbResultGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleDbTable_ReturnsDbTableKind()
    {
        var psObject = CreatePsObject("BeagleDbTable", new
        {
            Name = "users",
            Schema = "main",
            TableType = "TABLE",
            ColumnCount = 5,
            RowCount = "1000"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.DbTable, result.Kind);
        Assert.Null(result.Widget);
    }

    [Fact]
    public void TryConvert_UnknownTypeName_ReturnsNull()
    {
        var psObject = CreatePsObject("SomeOtherType", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Display Names ----

    [Fact]
    public void TryConvert_DbSession_DisplayName_ContainsNameProviderAndDatabase()
    {
        var psObject = CreatePsObject("BeagleDbSession", new
        {
            Name = "prod-db",
            Provider = "PostgreSQL",
            Database = "production",
            Server = "db.example.com",
            IsConnected = "True",
            ServerVersion = "15.2"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("prod-db", result.DisplayName);
        Assert.Contains("PostgreSQL", result.DisplayName);
        Assert.Contains("production", result.DisplayName);
    }

    [Fact]
    public void TryConvert_DbQueryResult_DisplayName_ContainsRowCountAndTime()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 250,
            AffectedRows = 0,
            ExecutionTime = "42",
            Query = "SELECT * FROM orders"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("250", result.DisplayName);
        Assert.Contains("42ms", result.DisplayName);
    }

    [Fact]
    public void TryConvert_DbTable_DisplayName_ContainsSchemaNameAndColumnCount()
    {
        var psObject = CreatePsObject("BeagleDbTable", new
        {
            Name = "orders",
            Schema = "public",
            TableType = "TABLE",
            ColumnCount = 12,
            RowCount = "50000"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("public.orders", result.DisplayName);
        Assert.Contains("12 cols", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_DbSession_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleDbSession", new
        {
            Name = "test",
            Provider = "SQLite",
            Database = "test.db",
            Server = "localhost",
            IsConnected = "True",
            ServerVersion = "3.42.0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Provider");
        Assert.Contains(result.Columns, c => c.Name == "Database");
        Assert.Contains(result.Columns, c => c.Name == "Server");
        Assert.Contains(result.Columns, c => c.Name == "IsConnected");
        Assert.Contains(result.Columns, c => c.Name == "ServerVersion");
    }

    [Fact]
    public void TryConvert_DbQueryResult_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 10,
            AffectedRows = 0,
            ExecutionTime = "5",
            Query = "SELECT 1"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "RowCount");
        Assert.Contains(result.Columns, c => c.Name == "AffectedRows");
        Assert.Contains(result.Columns, c => c.Name == "ExecutionTime");
        Assert.Contains(result.Columns, c => c.Name == "Query");
    }

    [Fact]
    public void TryConvert_DbTable_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleDbTable", new
        {
            Name = "users",
            Schema = "main",
            TableType = "TABLE",
            ColumnCount = 5,
            RowCount = "100"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Schema");
        Assert.Contains(result.Columns, c => c.Name == "TableType");
        Assert.Contains(result.Columns, c => c.Name == "ColumnCount");
        Assert.Contains(result.Columns, c => c.Name == "RowCount");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_DbQueryResult_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 42,
            AffectedRows = 0,
            ExecutionTime = "7",
            Query = "SELECT * FROM products WHERE active = 1"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var rowIdx = result.Columns.FindIndex(c => c.Name == "RowCount");
        var affectedIdx = result.Columns.FindIndex(c => c.Name == "AffectedRows");
        var timeIdx = result.Columns.FindIndex(c => c.Name == "ExecutionTime");
        var queryIdx = result.Columns.FindIndex(c => c.Name == "Query");

        Assert.Equal("42", result.ColumnValues[rowIdx]);
        Assert.Equal("0", result.ColumnValues[affectedIdx]);
        Assert.Equal("7", result.ColumnValues[timeIdx]);
        Assert.Equal("SELECT * FROM products WHERE active = 1", result.ColumnValues[queryIdx]);
    }

    [Fact]
    public void TryConvert_DbTable_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleDbTable", new
        {
            Name = "products",
            Schema = "inventory",
            TableType = "VIEW",
            ColumnCount = 8,
            RowCount = "1500"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var schemaIdx = result.Columns.FindIndex(c => c.Name == "Schema");
        var typeIdx = result.Columns.FindIndex(c => c.Name == "TableType");
        var colCountIdx = result.Columns.FindIndex(c => c.Name == "ColumnCount");
        var rowCountIdx = result.Columns.FindIndex(c => c.Name == "RowCount");

        Assert.Equal("products", result.ColumnValues[nameIdx]);
        Assert.Equal("inventory", result.ColumnValues[schemaIdx]);
        Assert.Equal("VIEW", result.ColumnValues[typeIdx]);
        Assert.Equal("8", result.ColumnValues[colCountIdx]);
        Assert.Equal("1500", result.ColumnValues[rowCountIdx]);
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_DbQueryResult_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 10,
            AffectedRows = 5,
            ExecutionTime = "10",
            Query = "UPDATE users SET active = 1"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var rowCol = result.Columns.First(c => c.Name == "RowCount");
        var affectedCol = result.Columns.First(c => c.Name == "AffectedRows");
        var timeCol = result.Columns.First(c => c.Name == "ExecutionTime");

        Assert.Equal(ColumnAlign.Right, rowCol.Align);
        Assert.Equal(ColumnAlign.Right, affectedCol.Align);
        Assert.Equal(ColumnAlign.Right, timeCol.Align);
    }

    [Fact]
    public void TryConvert_DbTable_CountColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleDbTable", new
        {
            Name = "test",
            Schema = "main",
            TableType = "TABLE",
            ColumnCount = 3,
            RowCount = "100"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var colCountCol = result.Columns.First(c => c.Name == "ColumnCount");
        var rowCountCol = result.Columns.First(c => c.Name == "RowCount");

        Assert.Equal(ColumnAlign.Right, colCountCol.Align);
        Assert.Equal(ColumnAlign.Right, rowCountCol.Align);
    }

    // ---- Missing Properties ----

    [Fact]
    public void TryConvert_MissingProperties_DefaultToEmptyOrZero()
    {
        var psObject = CreatePsObject("BeagleDbQueryResult", new
        {
            RowCount = 0
            // Missing other properties
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var affectedIdx = result.Columns.FindIndex(c => c.Name == "AffectedRows");
        var timeIdx = result.Columns.FindIndex(c => c.Name == "ExecutionTime");
        var queryIdx = result.Columns.FindIndex(c => c.Name == "Query");

        Assert.Equal("0", result.ColumnValues[affectedIdx]);
        Assert.Equal("", result.ColumnValues[timeIdx]);
        Assert.Equal("", result.ColumnValues[queryIdx]);
    }

}
