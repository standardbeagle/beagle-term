using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class ProcessObjectConverterTests
{
    private readonly ProcessObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleProcessEntry_ReturnsProcessEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "chrome",
            Id = 12345,
            CpuPercent = "5.2",
            MemoryResident = "150 MB",
            ThreadCount = 25,
            HandleCount = 500,
            User = "testuser",
            Uptime = "2h 30m"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ProcessEntry, result.Kind);
        Assert.Equal("processGrid", result.Widget);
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
    public void TryConvert_ProcessEntry_DisplayName_ContainsNameAndPid()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "node",
            Id = 9876,
            CpuPercent = "12.5",
            MemoryResident = "256 MB",
            ThreadCount = 10,
            HandleCount = 200,
            User = "developer",
            Uptime = "1h 15m"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("node", result.DisplayName);
        Assert.Contains("9876", result.DisplayName);
        Assert.Contains("PID", result.DisplayName);
    }

    [Fact]
    public void TryConvert_ProcessEntry_WithMissingName_UsesUnknown()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Id = 123
            // Missing Name
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("unknown", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_ProcessEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "process",
            Id = 1,
            CpuPercent = "0",
            MemoryResident = "10 MB",
            ThreadCount = 1,
            HandleCount = 50,
            User = "root",
            Uptime = "1d"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Id");
        Assert.Contains(result.Columns, c => c.Name == "CpuPercent");
        Assert.Contains(result.Columns, c => c.Name == "MemoryResident");
        Assert.Contains(result.Columns, c => c.Name == "ThreadCount");
        Assert.Contains(result.Columns, c => c.Name == "HandleCount");
        Assert.Contains(result.Columns, c => c.Name == "User");
        Assert.Contains(result.Columns, c => c.Name == "Uptime");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_ProcessEntry_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "dotnet",
            Id = 54321,
            CpuPercent = "25.8",
            MemoryResident = "512 MB",
            ThreadCount = 32,
            HandleCount = 1200,
            User = "appuser",
            Uptime = "45m"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var idIdx = result.Columns.FindIndex(c => c.Name == "Id");
        var cpuIdx = result.Columns.FindIndex(c => c.Name == "CpuPercent");
        var memIdx = result.Columns.FindIndex(c => c.Name == "MemoryResident");
        var threadIdx = result.Columns.FindIndex(c => c.Name == "ThreadCount");

        Assert.Equal("dotnet", result.ColumnValues[nameIdx]);
        Assert.Equal("54321", result.ColumnValues[idIdx]);
        Assert.Equal("25.8", result.ColumnValues[cpuIdx]);
        Assert.Equal("512 MB", result.ColumnValues[memIdx]);
        Assert.Equal("32", result.ColumnValues[threadIdx]);
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_ProcessEntry_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "test",
            Id = 1,
            CpuPercent = "0",
            MemoryResident = "1 MB",
            ThreadCount = 1,
            HandleCount = 1,
            User = "",
            Uptime = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var idCol = result.Columns.First(c => c.Name == "Id");
        var cpuCol = result.Columns.First(c => c.Name == "CpuPercent");
        var memCol = result.Columns.First(c => c.Name == "MemoryResident");
        var threadCol = result.Columns.First(c => c.Name == "ThreadCount");
        var handleCol = result.Columns.First(c => c.Name == "HandleCount");

        Assert.Equal(ColumnAlign.Right, idCol.Align);
        Assert.Equal(ColumnAlign.Right, cpuCol.Align);
        Assert.Equal(ColumnAlign.Right, memCol.Align);
        Assert.Equal(ColumnAlign.Right, threadCol.Align);
        Assert.Equal(ColumnAlign.Right, handleCol.Align);
    }

    // ---- Missing Properties ----

    [Fact]
    public void TryConvert_MissingProperties_DefaultToEmptyOrZero()
    {
        var psObject = CreatePsObject("BeagleProcessEntry", new
        {
            Name = "minimal"
            // Missing most properties
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var cpuIdx = result.Columns.FindIndex(c => c.Name == "CpuPercent");
        var threadIdx = result.Columns.FindIndex(c => c.Name == "ThreadCount");
        var handleIdx = result.Columns.FindIndex(c => c.Name == "HandleCount");

        Assert.Equal("0", result.ColumnValues[cpuIdx]);
        Assert.Equal("0", result.ColumnValues[threadIdx]);
        Assert.Equal("0", result.ColumnValues[handleIdx]);
    }

}
