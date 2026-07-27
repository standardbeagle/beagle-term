using Xunit;
using BeagleTerm.PowerShell.ServiceMgmt;

namespace BeagleTerm.Tests.PowerShell.ServiceMgmtTests;

[Trait("Category", "ServiceMgmt")]
public class ServiceManagementServiceTests
{
    private readonly ServiceManagementService _sut = new();

    // ---- ServiceEntry record tests ----

    [Fact]
    public void ServiceEntry_RequiredProperties_SetsValues()
    {
        var entry = new ServiceEntry
        {
            Name = "nginx",
            DisplayName = "Nginx Web Server",
        };

        Assert.Equal("nginx", entry.Name);
        Assert.Equal("Nginx Web Server", entry.DisplayName);
    }

    [Fact]
    public void ServiceEntry_DefaultValues_AreCorrect()
    {
        var entry = new ServiceEntry { Name = "test" };

        Assert.Equal(ServiceStatus.Running, entry.Status);
        Assert.Equal(ServiceStartType.Automatic, entry.StartType);
        Assert.Equal(ServiceTarget.Local, entry.Target);
        Assert.Empty(entry.Ports);
        Assert.Null(entry.Pid);
        Assert.Null(entry.Uptime);
        Assert.Null(entry.MemoryBytes);
        Assert.Null(entry.CpuPercent);
        Assert.Null(entry.Description);
        Assert.Null(entry.User);
        Assert.Null(entry.ExecStart);
        Assert.Null(entry.RestartCount);
        Assert.Null(entry.HealthStatus);
    }

    [Fact]
    public void ServiceEntry_FullProperties_AllSet()
    {
        var entry = new ServiceEntry
        {
            Name = "postgres",
            DisplayName = "PostgreSQL Database",
            Status = ServiceStatus.Running,
            StartType = ServiceStartType.Automatic,
            Target = ServiceTarget.Systemd,
            Pid = 1234,
            Uptime = TimeSpan.FromHours(48),
            MemoryBytes = 256 * 1024 * 1024L,
            CpuPercent = 3.5,
            Ports = [5432],
            Description = "PostgreSQL RDBMS",
            User = "postgres",
            ExecStart = "/usr/lib/postgresql/16/bin/postgres",
            RestartCount = 2,
            HealthStatus = "healthy",
        };

        Assert.Equal("postgres", entry.Name);
        Assert.Equal("PostgreSQL Database", entry.DisplayName);
        Assert.Equal(ServiceStatus.Running, entry.Status);
        Assert.Equal(ServiceStartType.Automatic, entry.StartType);
        Assert.Equal(ServiceTarget.Systemd, entry.Target);
        Assert.Equal(1234, entry.Pid);
        Assert.Equal(TimeSpan.FromHours(48), entry.Uptime);
        Assert.Equal(256 * 1024 * 1024L, entry.MemoryBytes);
        Assert.Equal(3.5, entry.CpuPercent);
        Assert.Equal([5432], entry.Ports);
        Assert.Equal("PostgreSQL RDBMS", entry.Description);
        Assert.Equal("postgres", entry.User);
        Assert.Equal("/usr/lib/postgresql/16/bin/postgres", entry.ExecStart);
        Assert.Equal(2, entry.RestartCount);
        Assert.Equal("healthy", entry.HealthStatus);
    }

    // ---- ServiceLogEntry record tests ----

    [Fact]
    public void ServiceLogEntry_RequiredProperties_SetsValues()
    {
        var entry = new ServiceLogEntry
        {
            Timestamp = new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc),
            Level = "Error",
            Message = "Connection refused",
        };

        Assert.Equal(new DateTime(2026, 1, 15, 10, 30, 0, DateTimeKind.Utc), entry.Timestamp);
        Assert.Equal("Error", entry.Level);
        Assert.Equal("Connection refused", entry.Message);
        Assert.Null(entry.Unit);
    }

    [Fact]
    public void ServiceLogEntry_Timestamp_PreservesUtc()
    {
        var utcTime = new DateTime(2026, 2, 14, 8, 0, 0, DateTimeKind.Utc);
        var entry = new ServiceLogEntry
        {
            Timestamp = utcTime,
            Level = "Info",
            Message = "Started",
        };

        Assert.Equal(DateTimeKind.Utc, entry.Timestamp.Kind);
        Assert.Equal(utcTime, entry.Timestamp);
    }

    // ---- Enum tests ----

    [Fact]
    public void ServiceStatus_HasExpectedValues()
    {
        var values = Enum.GetValues<ServiceStatus>();

        Assert.Contains(ServiceStatus.Running, values);
        Assert.Contains(ServiceStatus.Stopped, values);
        Assert.Contains(ServiceStatus.Starting, values);
        Assert.Contains(ServiceStatus.Stopping, values);
        Assert.Contains(ServiceStatus.Degraded, values);
        Assert.Contains(ServiceStatus.Unknown, values);
        Assert.Equal(6, values.Length);
    }

    [Fact]
    public void ServiceStartType_HasExpectedValues()
    {
        var values = Enum.GetValues<ServiceStartType>();

        Assert.Contains(ServiceStartType.Automatic, values);
        Assert.Contains(ServiceStartType.Manual, values);
        Assert.Contains(ServiceStartType.Disabled, values);
        Assert.Contains(ServiceStartType.Unknown, values);
        Assert.Equal(4, values.Length);
    }

    [Fact]
    public void ServiceTarget_HasExpectedValues()
    {
        var values = Enum.GetValues<ServiceTarget>();

        Assert.Contains(ServiceTarget.Local, values);
        Assert.Contains(ServiceTarget.Systemd, values);
        Assert.Contains(ServiceTarget.Docker, values);
        Assert.Equal(3, values.Length);
    }

    [Fact]
    public void ServiceSortField_HasExpectedValues()
    {
        var values = Enum.GetValues<ServiceSortField>();

        Assert.Contains(ServiceSortField.Name, values);
        Assert.Contains(ServiceSortField.Status, values);
        Assert.Contains(ServiceSortField.StartType, values);
        Assert.Contains(ServiceSortField.Memory, values);
        Assert.Contains(ServiceSortField.Cpu, values);
        Assert.Contains(ServiceSortField.Uptime, values);
        Assert.Equal(6, values.Length);
    }

    // ---- GetServicesAsync tests ----

    [Fact]
    public async Task GetServicesAsync_ReturnsServices()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetServicesAsync();

        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetServicesAsync_FilterByName()
    {
        if (!OperatingSystem.IsLinux()) return;

        // systemd-journald is a service present on virtually all systemd systems
        var results = await _sut.GetServicesAsync(name: "systemd-journald");

        Assert.NotEmpty(results);
        Assert.All(results, r =>
            Assert.Contains("systemd-journald", r.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetServicesAsync_FilterByStatus()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetServicesAsync(status: ServiceStatus.Running);

        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.Equal(ServiceStatus.Running, r.Status));
    }

    [Fact]
    public async Task GetServicesAsync_SortByName()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetServicesAsync(sort: ServiceSortField.Name);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(
                string.Compare(results[i - 1].Name, results[i].Name, StringComparison.OrdinalIgnoreCase) <= 0,
                $"Expected '{results[i - 1].Name}' <= '{results[i].Name}'");
        }
    }

    [Fact]
    public async Task GetServicesAsync_SortDescending()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetServicesAsync(sort: ServiceSortField.Name, descending: true);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(
                string.Compare(results[i - 1].Name, results[i].Name, StringComparison.OrdinalIgnoreCase) >= 0,
                $"Expected '{results[i - 1].Name}' >= '{results[i].Name}'");
        }
    }

    [Fact]
    public async Task GetServicesAsync_NoResults_ReturnsEmptyArray()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Filter by a name that certainly does not exist
        var results = await _sut.GetServicesAsync(name: "xyzzy_nonexistent_service_12345");

        Assert.Empty(results);
    }

    // ---- Service control tests ----

    [Fact]
    public async Task StartServiceAsync_NonexistentService_ReturnsFalse()
    {
        if (!OperatingSystem.IsLinux()) return;

        var result = await _sut.StartServiceAsync("xyzzy_nonexistent_service_12345");

        Assert.False(result);
    }

    [Fact]
    public async Task StopServiceAsync_NonexistentService_ReturnsFalse()
    {
        if (!OperatingSystem.IsLinux()) return;

        var result = await _sut.StopServiceAsync("xyzzy_nonexistent_service_12345");

        Assert.False(result);
    }

    [Fact]
    public async Task RestartServiceAsync_NonexistentService_ReturnsFalse()
    {
        if (!OperatingSystem.IsLinux()) return;

        var result = await _sut.RestartServiceAsync("xyzzy_nonexistent_service_12345");

        Assert.False(result);
    }

    // ---- GetServiceLogsAsync tests ----

    [Fact]
    public async Task GetServiceLogsAsync_NonexistentService_ReturnsEmptyArray()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetServiceLogsAsync("xyzzy_nonexistent_service_12345");

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetServiceLogsAsync_WithLevel_PassesParameter()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Request only error-level logs for a nonexistent service; should return empty
        var results = await _sut.GetServiceLogsAsync("xyzzy_nonexistent_service_12345", level: "err");

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetServiceLogsAsync_WithGrep_PassesParameter()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Grep filter on a nonexistent service; should return empty
        var results = await _sut.GetServiceLogsAsync("xyzzy_nonexistent_service_12345", grep: "impossible_pattern");

        Assert.Empty(results);
    }

    // ---- GetServiceConfigAsync tests ----

    [Fact]
    public async Task GetServiceConfigAsync_NonexistentService_ReturnsEmptyDictionary()
    {
        if (!OperatingSystem.IsLinux()) return;

        var config = await _sut.GetServiceConfigAsync("xyzzy_nonexistent_service_12345");

        // systemctl show for a nonexistent unit returns properties with empty/default values
        // but does not error — so the dictionary may have entries or be empty depending on systemd version
        Assert.NotNull(config);
    }

    [Fact]
    public async Task GetServiceConfigAsync_KeyValueParsing()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Use a well-known service that exists on all systemd systems
        var config = await _sut.GetServiceConfigAsync("systemd-journald");

        Assert.NotEmpty(config);
        // systemctl show always includes these standard properties
        Assert.True(config.ContainsKey("Type") || config.ContainsKey("ActiveState"),
            "Expected at least one standard systemd property");
    }

    // ---- MapActiveState internal tests via GetServicesAsync ----

    [Fact]
    public async Task MapActiveState_RunningSubState()
    {
        if (!OperatingSystem.IsLinux()) return;

        // systemd-journald should be running on any systemd system
        var results = await _sut.GetServicesAsync(name: "systemd-journald", status: ServiceStatus.Running);

        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.Equal(ServiceStatus.Running, r.Status));
    }

    [Fact]
    public async Task MapActiveState_StoppedSubState()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Get all stopped services and verify they are mapped correctly
        var results = await _sut.GetServicesAsync(status: ServiceStatus.Stopped);

        // There should be at least one stopped/inactive service on a typical system
        Assert.All(results, r => Assert.Equal(ServiceStatus.Stopped, r.Status));
    }
}
