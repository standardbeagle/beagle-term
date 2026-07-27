using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class ApiObjectConverterTests
{
    private readonly ApiObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleApiSession_ReturnsApiSessionKind()
    {
        var psObject = CreatePsObject("BeagleApiSession", new
        {
            Name = "test-session",
            BaseUrl = "https://api.example.com",
            Auth = "Bearer",
            HeaderCount = 2
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ApiSession, result.Kind);
        Assert.Null(result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleApiResponse_ReturnsApiResponseKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleApiResponse", new
        {
            StatusCode = 200,
            Method = "GET",
            Url = "https://api.example.com/users",
            ContentType = "application/json",
            ContentLength = 1024,
            Duration = "45ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ApiResponse, result.Kind);
        Assert.Equal("apiResponse", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleApiHistory_ReturnsApiHistoryEntryKind()
    {
        var psObject = CreatePsObject("BeagleApiHistory", new
        {
            Id = 1,
            Timestamp = "2024-01-15T10:30:00Z",
            Method = "POST",
            Url = "https://api.example.com/items",
            StatusCode = 201,
            Duration = "120ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ApiHistoryEntry, result.Kind);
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
    public void TryConvert_ApiSession_DisplayName_ContainsNameAndUrl()
    {
        var psObject = CreatePsObject("BeagleApiSession", new
        {
            Name = "my-api",
            BaseUrl = "https://api.example.com",
            Auth = "Bearer",
            HeaderCount = 2
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("my-api", result.DisplayName);
        Assert.Contains("https://api.example.com", result.DisplayName);
    }

    [Fact]
    public void TryConvert_ApiResponse_DisplayName_ContainsMethodUrlAndStatus()
    {
        var psObject = CreatePsObject("BeagleApiResponse", new
        {
            StatusCode = 201,
            Method = "POST",
            Url = "https://api.example.com/items",
            ContentType = "application/json",
            ContentLength = 256,
            Duration = "50ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("POST", result.DisplayName);
        Assert.Contains("201", result.DisplayName);
        Assert.Contains("https://api.example.com/items", result.DisplayName);
    }

    [Fact]
    public void TryConvert_ApiHistory_DisplayName_ContainsIdMethodAndStatus()
    {
        var psObject = CreatePsObject("BeagleApiHistory", new
        {
            Id = 42,
            Timestamp = "2024-01-15T10:30:00Z",
            Method = "DELETE",
            Url = "https://api.example.com/items/1",
            StatusCode = 204,
            Duration = "30ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("#42", result.DisplayName);
        Assert.Contains("DELETE", result.DisplayName);
        Assert.Contains("204", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_ApiSession_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleApiSession", new
        {
            Name = "session",
            BaseUrl = "https://api.example.com",
            Auth = "None",
            HeaderCount = 0
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "BaseUrl");
        Assert.Contains(result.Columns, c => c.Name == "Auth");
        Assert.Contains(result.Columns, c => c.Name == "Headers");
    }

    [Fact]
    public void TryConvert_ApiResponse_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleApiResponse", new
        {
            StatusCode = 200,
            Method = "GET",
            Url = "https://api.example.com",
            ContentType = "application/json",
            ContentLength = 100,
            Duration = "10ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "StatusCode");
        Assert.Contains(result.Columns, c => c.Name == "Method");
        Assert.Contains(result.Columns, c => c.Name == "Url");
        Assert.Contains(result.Columns, c => c.Name == "ContentType");
        Assert.Contains(result.Columns, c => c.Name == "ContentLength");
        Assert.Contains(result.Columns, c => c.Name == "Duration");
    }

    [Fact]
    public void TryConvert_ApiHistory_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleApiHistory", new
        {
            Id = 1,
            Timestamp = "2024-01-15T10:30:00Z",
            Method = "GET",
            Url = "https://api.example.com",
            StatusCode = 200,
            Duration = "10ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Id");
        Assert.Contains(result.Columns, c => c.Name == "Timestamp");
        Assert.Contains(result.Columns, c => c.Name == "Method");
        Assert.Contains(result.Columns, c => c.Name == "Url");
        Assert.Contains(result.Columns, c => c.Name == "StatusCode");
        Assert.Contains(result.Columns, c => c.Name == "Duration");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_ApiSession_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleApiSession", new
        {
            Name = "my-session",
            BaseUrl = "https://api.test.com",
            Auth = "Bearer",
            HeaderCount = 5
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var urlIdx = result.Columns.FindIndex(c => c.Name == "BaseUrl");
        var authIdx = result.Columns.FindIndex(c => c.Name == "Auth");
        var headersIdx = result.Columns.FindIndex(c => c.Name == "Headers");

        Assert.Equal("my-session", result.ColumnValues[nameIdx]);
        Assert.Equal("https://api.test.com", result.ColumnValues[urlIdx]);
        Assert.Equal("Bearer", result.ColumnValues[authIdx]);
        Assert.Equal("5", result.ColumnValues[headersIdx]);
    }

    [Fact]
    public void TryConvert_MissingProperties_DefaultToEmpty()
    {
        var psObject = CreatePsObject("BeagleApiResponse", new
        {
            StatusCode = 200
            // Missing other properties
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var methodIdx = result.Columns.FindIndex(c => c.Name == "Method");
        var urlIdx = result.Columns.FindIndex(c => c.Name == "Url");

        Assert.Equal("", result.ColumnValues[methodIdx]);
        Assert.Equal("", result.ColumnValues[urlIdx]);
        Assert.Equal("200", result.ColumnValues[result.Columns.FindIndex(c => c.Name == "StatusCode")]);
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_ApiResponse_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleApiResponse", new
        {
            StatusCode = 200,
            Method = "GET",
            Url = "https://api.example.com",
            ContentType = "application/json",
            ContentLength = 1024,
            Duration = "50ms"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var statusCol = result.Columns.First(c => c.Name == "StatusCode");
        var lengthCol = result.Columns.First(c => c.Name == "ContentLength");
        var durationCol = result.Columns.First(c => c.Name == "Duration");

        Assert.Equal(ColumnAlign.Right, statusCol.Align);
        Assert.Equal(ColumnAlign.Right, lengthCol.Align);
        Assert.Equal(ColumnAlign.Right, durationCol.Align);
    }

}
