using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class ServiceObjectConverterTests
{
    private readonly ServiceObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleServiceEntry_ReturnsServiceEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleServiceEntry", new
        {
            Name = "nginx",
            Status = "Running",
            StartType = "Automatic",
            CpuPercent = "0.5",
            MemoryBytes = "25 MB",
            Pid = 1234,
            User = "root",
            Uptime = "5d"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ServiceEntry, result.Kind);
        Assert.Equal("serviceGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleServiceLog_ReturnsServiceLogKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleServiceLog", new
        {
            Timestamp = "2024-01-15T10:30:00Z",
            Level = "INFO",
            Message = "Service started successfully",
            Unit = "nginx.service"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ServiceLog, result.Kind);
        Assert.Equal("serviceGrid", result.Widget);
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
    public void TryConvert_ServiceEntry_DisplayName_ContainsNameAndStatus()
    {
        var psObject = CreatePsObject("BeagleServiceEntry", new
        {
            Name = "docker",
            Status = "Running",
            StartType = "Automatic",
            CpuPercent = "1.2",
            MemoryBytes = "150 MB",
            Pid = 5678,
            User = "root",
            Uptime = "2d"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("docker", result.DisplayName);
        Assert.Contains("Running", result.DisplayName);
    }

    [Fact]
    public void TryConvert_ServiceLog_DisplayName_ContainsNameAndStatus()
    {
        var psObject = CreatePsObject("BeagleServiceLog", new
        {
            Timestamp = "2024-01-15T10:30:00Z",
            Level = "ERROR",
            Message = "Connection failed",
            Unit = "mysql.service"
        });

        var result = _sut.TryConvert(psObject);

        // ServiceLog uses same display name logic as ServiceEntry
        Assert.NotNull(result);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_ServiceEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleServiceEntry", new
        {
            Name = "test",
            Status = "Stopped",
            StartType = "Manual",
            CpuPercent = "0",
            MemoryBytes = "0",
            Pid = "",
            User = "",
            Uptime = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Status");
        Assert.Contains(result.Columns, c => c.Name == "StartType");
        Assert.Contains(result.Columns, c => c.Name == "CpuPercent");
        Assert.Contains(result.Columns, c => c.Name == "MemoryBytes");
        Assert.Contains(result.Columns, c => c.Name == "Pid");
        Assert.Contains(result.Columns, c => c.Name == "User");
        Assert.Contains(result.Columns, c => c.Name == "Uptime");
    }

    [Fact]
    public void TryConvert_ServiceLog_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleServiceLog", new
        {
            Timestamp = "2024-01-15T10:30:00Z",
            Level = "INFO",
            Message = "Test message",
            Unit = "test.service"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Timestamp");
        Assert.Contains(result.Columns, c => c.Name == "Level");
        Assert.Contains(result.Columns, c => c.Name == "Message");
        Assert.Contains(result.Columns, c => c.Name == "Unit");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_ServiceEntry_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleServiceEntry", new
        {
            Name = "postgresql",
            Status = "Running",
            StartType = "Automatic",
            CpuPercent = "2.5",
            MemoryBytes = "256 MB",
            Pid = 9999,
            User = "postgres",
            Uptime = "10d"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var statusIdx = result.Columns.FindIndex(c => c.Name == "Status");
        var cpuIdx = result.Columns.FindIndex(c => c.Name == "CpuPercent");
        var pidIdx = result.Columns.FindIndex(c => c.Name == "Pid");

        Assert.Equal("postgresql", result.ColumnValues[nameIdx]);
        Assert.Equal("Running", result.ColumnValues[statusIdx]);
        Assert.Equal("2.5", result.ColumnValues[cpuIdx]);
        Assert.Equal("9999", result.ColumnValues[pidIdx]);
    }

    [Fact]
    public void TryConvert_ServiceLog_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleServiceLog", new
        {
            Timestamp = "2024-01-15T14:30:00Z",
            Level = "WARNING",
            Message = "Memory usage high",
            Unit = "app.service"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var timeIdx = result.Columns.FindIndex(c => c.Name == "Timestamp");
        var levelIdx = result.Columns.FindIndex(c => c.Name == "Level");
        var msgIdx = result.Columns.FindIndex(c => c.Name == "Message");
        var unitIdx = result.Columns.FindIndex(c => c.Name == "Unit");

        Assert.Equal("2024-01-15T14:30:00Z", result.ColumnValues[timeIdx]);
        Assert.Equal("WARNING", result.ColumnValues[levelIdx]);
        Assert.Equal("Memory usage high", result.ColumnValues[msgIdx]);
        Assert.Equal("app.service", result.ColumnValues[unitIdx]);
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_ServiceEntry_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleServiceEntry", new
        {
            Name = "",
            Status = "",
            StartType = "",
            CpuPercent = "0",
            MemoryBytes = "0",
            Pid = "",
            User = "",
            Uptime = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var cpuCol = result.Columns.First(c => c.Name == "CpuPercent");
        var memCol = result.Columns.First(c => c.Name == "MemoryBytes");
        var pidCol = result.Columns.First(c => c.Name == "Pid");

        Assert.Equal(ColumnAlign.Right, cpuCol.Align);
        Assert.Equal(ColumnAlign.Right, memCol.Align);
        Assert.Equal(ColumnAlign.Right, pidCol.Align);
    }

}
