using System.Management.Automation;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class FileSystemObjectConverterTests
{
    private readonly FileSystemObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleFileEntry_ReturnsFileEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = "test.txt",
            SizeHuman = "1.5 KB",
            Modified = "2024-01-15 10:30:00",
            Extension = ".txt",
            Permissions = "rw-r--r--"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleFileSearchResult_ReturnsFileSearchResultKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleFileSearchResult", new
        {
            Name = "config.json",
            SizeHuman = "512 B",
            Modified = "2024-01-15 10:30:00",
            MatchLine = "\"port\": 8080",
            MatchLineNumber = "15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileSearchResult, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleDiskUsageEntry_ReturnsDiskUsageEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleDiskUsageEntry", new
        {
            Name = "node_modules",
            SizeHuman = "150 MB",
            FileCount = 5000,
            DirectoryCount = 250
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.DiskUsageEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_UnknownTypeName_ReturnsNull()
    {
        var psObject = CreatePsObject("SomeOtherType", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Database action ----

    [Theory]
    [InlineData("/data/app.sqlite", true)]
    [InlineData("/data/app.SQLITE3", true)]
    [InlineData("C:\\data\\cache.db", true)]
    [InlineData("/data/notes.txt", false)]
    [InlineData("/data/db", false)]
    public void TryConvert_FileEntry_OffersTheDatabaseBrowserForSqliteExtensionsOnly(string fullPath, bool offered)
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = Path.GetFileName(fullPath),
            FullPath = fullPath,
            IsDirectory = false
        });

        var result = _sut.TryConvert(psObject);

        var database = result!.Actions.SingleOrDefault(a => a.ActionType == "database");
        Assert.Equal(offered, database is not null);
        if (database is not null) Assert.Equal("{FullPath}", database.Value);
    }

    [Fact]
    public void FileInfoActions_OfferTheDatabaseBrowserForASqliteFile()
    {
        var database = Assert.Single(ObjectTypeConverterHelpers.FileActionsFor("/work/app.sqlite"),
            a => a.ActionType == "database");

        Assert.Equal("{FullName}", database.Value);
        Assert.DoesNotContain(ObjectTypeConverterHelpers.FileActionsFor("/work/app.txt"),
            a => a.ActionType == "database");
    }

    // ---- Display Names ----

    [Fact]
    public void TryConvert_FileEntry_DisplayName_IsFileName()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = "document.pdf",
            SizeHuman = "2.5 MB",
            Modified = "2024-01-15",
            Extension = ".pdf",
            Permissions = "rw-r--r--"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("document.pdf", result.DisplayName);
    }

    [Fact]
    public void TryConvert_FileSearchResult_DisplayName_ContainsLineNumbers()
    {
        var psObject = CreatePsObject("BeagleFileSearchResult", new
        {
            Name = "app.js",
            SizeHuman = "10 KB",
            Modified = "2024-01-15",
            MatchLine = "function main()",
            MatchLineNumber = "42"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("app.js", result.DisplayName);
        Assert.Contains(":42", result.DisplayName);
    }

    [Fact]
    public void TryConvert_DiskUsageEntry_DisplayName_ContainsNameAndSize()
    {
        var psObject = CreatePsObject("BeagleDiskUsageEntry", new
        {
            Name = "src",
            SizeHuman = "25 MB",
            FileCount = 150,
            DirectoryCount = 20
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("src", result.DisplayName);
        Assert.Contains("25 MB", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_FileEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = "file.txt",
            SizeHuman = "100 B",
            Modified = "2024-01-15",
            Extension = ".txt",
            Permissions = "rw-r--r--"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Size");
        Assert.Contains(result.Columns, c => c.Name == "Modified");
        Assert.Contains(result.Columns, c => c.Name == "Extension");
        Assert.Contains(result.Columns, c => c.Name == "Permissions");
    }

    [Fact]
    public void TryConvert_FileSearchResult_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleFileSearchResult", new
        {
            Name = "file.txt",
            SizeHuman = "100 B",
            Modified = "2024-01-15",
            MatchLine = "search text",
            MatchLineNumber = "10"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "MatchLine");
        Assert.Contains(result.Columns, c => c.Name == "MatchLineNumber");
    }

    [Fact]
    public void TryConvert_DiskUsageEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleDiskUsageEntry", new
        {
            Name = "folder",
            SizeHuman = "1 GB",
            FileCount = 1000,
            DirectoryCount = 50
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Size");
        Assert.Contains(result.Columns, c => c.Name == "FileCount");
        Assert.Contains(result.Columns, c => c.Name == "DirectoryCount");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_FileEntry_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = "data.csv",
            SizeHuman = "5.2 MB",
            Modified = "2024-01-15 14:30",
            Extension = ".csv",
            Permissions = "rw-rw-r--"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var sizeIdx = result.Columns.FindIndex(c => c.Name == "Size");
        var extIdx = result.Columns.FindIndex(c => c.Name == "Extension");

        Assert.Equal("data.csv", result.ColumnValues[nameIdx]);
        Assert.Equal("5.2 MB", result.ColumnValues[sizeIdx]);
        Assert.Equal(".csv", result.ColumnValues[extIdx]);
    }

    [Fact]
    public void TryConvert_DiskUsageEntry_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleDiskUsageEntry", new
        {
            Name = "dist",
            SizeHuman = "12 MB",
            FileCount = 45,
            DirectoryCount = 8
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var fileIdx = result.Columns.FindIndex(c => c.Name == "FileCount");
        var dirIdx = result.Columns.FindIndex(c => c.Name == "DirectoryCount");

        Assert.Equal("45", result.ColumnValues[fileIdx]);
        Assert.Equal("8", result.ColumnValues[dirIdx]);
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_FileEntry_SizeColumn_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new
        {
            Name = "file",
            SizeHuman = "100 B",
            Modified = "",
            Extension = "",
            Permissions = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var sizeCol = result.Columns.First(c => c.Name == "Size");
        Assert.Equal(ColumnAlign.Right, sizeCol.Align);
    }

    [Fact]
    public void TryConvert_FileSearchResult_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleFileSearchResult", new
        {
            Name = "file",
            SizeHuman = "100 B",
            Modified = "",
            MatchLine = "text",
            MatchLineNumber = "10"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var sizeCol = result.Columns.First(c => c.Name == "Size");
        var lineCol = result.Columns.First(c => c.Name == "MatchLineNumber");

        Assert.Equal(ColumnAlign.Right, sizeCol.Align);
        Assert.Equal(ColumnAlign.Right, lineCol.Align);
    }

    [Fact]
    public void TryConvert_DiskUsageEntry_CountColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleDiskUsageEntry", new
        {
            Name = "folder",
            SizeHuman = "1 GB",
            FileCount = 100,
            DirectoryCount = 10
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var sizeCol = result.Columns.First(c => c.Name == "Size");
        var fileCol = result.Columns.First(c => c.Name == "FileCount");
        var dirCol = result.Columns.First(c => c.Name == "DirectoryCount");

        Assert.Equal(ColumnAlign.Right, sizeCol.Align);
        Assert.Equal(ColumnAlign.Right, fileCol.Align);
        Assert.Equal(ColumnAlign.Right, dirCol.Align);
    }

}
