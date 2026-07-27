using System.Management.Automation;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Converters;

/// <summary>
/// Shared host fixture for <see cref="ObjectConverterIntegrationTests"/>. Every test creates its
/// own uniquely-named sessions and asserts on the object(s) that command returns (Single / >=N),
/// so accumulated state from earlier tests is harmless — they can share one PowerShellHost instead
/// of paying a runspace cold-start per test. Tests within a class always run serially, so the
/// shared runspace is never touched concurrently.
/// </summary>
public sealed class ConverterHostFixture : IDisposable
{
    public PowerShellHost Host { get; }

    public ConverterHostFixture()
    {
        Host = new PowerShellHost("ConverterIntegrationTest",
            converters: BeagleServices.Converters,
            services: BeagleServices.Registrations);
    }

    public void Dispose() => Host.Dispose();
}

/// <summary>
/// Integration tests that verify PowerShellHost correctly routes objects to converters.
/// These tests use a real PowerShellHost instance to validate the end-to-end flow.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ObjectConverterIntegrationTests : IClassFixture<ConverterHostFixture>
{
    private readonly PowerShellHost _host;

    public ObjectConverterIntegrationTests(ConverterHostFixture fixture)
    {
        _host = fixture.Host;
    }

    private async Task<(List<OutputBlock> Output, List<ObjectData> Objects, List<string> Errors)>
        ExecuteCommand(string command)
    {
        var output = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            command,
            block => output.Add(block),
            obj => objects.Add(obj),
            err => errors.Add(err)
        );

        return (output, objects, errors);
    }

    // ---- API Converter Integration ----

    [Fact]
    public async Task Api_NewSession_ReturnsApiSessionKind()
    {
        var (_, objects, errors) = await ExecuteCommand("New-ApiSession -Name 'test' -BaseUrl 'https://api.example.com'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.ApiSession, objects[0].Kind);
    }

    [Fact]
    public async Task Api_GetSession_ReturnsApiSessionKind()
    {
        await ExecuteCommand("New-ApiSession -Name 'gettest' -BaseUrl 'https://api.example.com'");
        var (_, objects, errors) = await ExecuteCommand("Get-ApiSession -Name 'gettest'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.ApiSession, objects[0].Kind);
    }

    [Fact]
    public async Task Api_GetAllSessions_ReturnsApiSessionKinds()
    {
        await ExecuteCommand("New-ApiSession -Name 'list1' -BaseUrl 'https://api1.example.com'");
        await ExecuteCommand("New-ApiSession -Name 'list2' -BaseUrl 'https://api2.example.com'");

        var (_, objects, errors) = await ExecuteCommand("Get-ApiSession");

        Assert.Empty(errors);
        Assert.True(objects.Count >= 2);
        Assert.All(objects, obj => Assert.Equal(ObjectKind.ApiSession, obj.Kind));
    }

    [Fact]
    public async Task Api_Session_HasCorrectDisplayName()
    {
        var (_, objects, errors) = await ExecuteCommand("New-ApiSession -Name 'display-test' -BaseUrl 'https://api.test.com'");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);
        Assert.Contains("display-test", obj.DisplayName);
        Assert.Contains("https://api.test.com", obj.DisplayName);
    }

    [Fact]
    public async Task Api_Session_HasCorrectColumns()
    {
        var (_, objects, errors) = await ExecuteCommand("New-ApiSession -Name 'col-test' -BaseUrl 'https://api.example.com'");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);
        Assert.Contains(obj.Columns, c => c.Name == "Name");
        Assert.Contains(obj.Columns, c => c.Name == "BaseUrl");
    }

    // ---- Database Converter Integration ----

    [Fact]
    public async Task Db_NewConnection_ReturnsDbSessionKind()
    {
        var (_, objects, errors) = await ExecuteCommand("New-DbConnection -Name 'testdb' -Provider 'SQLite' -ConnectionString 'Data Source=:memory:'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.DbSession, objects[0].Kind);
    }

    [Fact]
    public async Task Db_Connection_HasCorrectDisplayName()
    {
        var (_, objects, errors) = await ExecuteCommand("New-DbConnection -Name 'displaydb' -Provider 'SQLite' -ConnectionString 'Data Source=:memory:'");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);
        Assert.Contains("displaydb", obj.DisplayName);
        Assert.Contains("SQLite", obj.DisplayName);
    }

    // ---- Network Converter Integration ----

    [Fact]
    public async Task Network_GetNetworkInterfaces_ReturnsInterfaceEntryKind_AndWidget()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-NetworkInterface");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.All(objects, obj =>
        {
            Assert.Equal(ObjectKind.InterfaceEntry, obj.Kind);
            Assert.Equal("networkGrid", obj.Widget);
        });
    }

    [Fact]
    public async Task Network_Interface_HasRequiredColumns()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-NetworkInterface | Select-Object -First 1");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);
        Assert.Contains(obj.Columns, c => c.Name == "Name");
        Assert.Contains(obj.Columns, c => c.Name == "IPv4Address");
    }

    // ---- Code Converter Integration ----

    [Fact]
    public async Task Code_GetSymbols_ReturnsCodeSymbolEntryKind_AndWidget()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"test-{Guid.NewGuid():N}.cs");
        try
        {
            File.WriteAllText(tempFile, "public class TestClass { public void Method() { } }");

            var (_, objects, errors) = await ExecuteCommand($"Get-CodeSymbol -Path '{tempFile}'");

            Assert.Empty(errors);
            Assert.NotEmpty(objects);
            Assert.All(objects, obj =>
            {
                Assert.Equal(ObjectKind.CodeSymbolEntry, obj.Kind);
                Assert.Equal("codeGrid", obj.Widget);
            });
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Code_Symbol_HasCorrectDisplayName()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"display-{Guid.NewGuid():N}.cs");
        try
        {
            File.WriteAllText(tempFile, "public class DisplayClass { }");

            var (_, objects, errors) = await ExecuteCommand($"Get-CodeSymbol -Path '{tempFile}'");

            Assert.Empty(errors);
            var obj = Assert.Single(objects);
            Assert.Contains("DisplayClass", obj.DisplayName);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    // ---- ObjectData Properties Validation ----

    [Fact]
    public async Task ObjectData_HasRequiredProperties()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-NetworkInterface | Select-Object -First 1");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);

        Assert.False(string.IsNullOrEmpty(obj.Id));
        Assert.False(string.IsNullOrEmpty(obj.TypeName));
        Assert.False(string.IsNullOrEmpty(obj.DisplayName));
        Assert.NotEqual(ObjectKind.Generic, obj.Kind);
        Assert.NotNull(obj.Properties);
        Assert.NotNull(obj.Columns);
        Assert.NotNull(obj.ColumnValues);
    }

    [Fact]
    public async Task ObjectData_ColumnCountMatchesValuesCount()
    {
        var (_, objects, errors) = await ExecuteCommand("New-ApiSession -Name 'colmatch' -BaseUrl 'https://api.example.com'");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);

        Assert.Equal(obj.Columns.Count, obj.ColumnValues.Count);
    }

    // ---- PSTypeName Preservation Through Pipeline ----

    [Fact]
    public async Task Pipeline_WhereObject_PreservesTypeName()
    {
        await ExecuteCommand("New-ApiSession -Name 'pipe1' -BaseUrl 'https://api1.example.com'");
        await ExecuteCommand("New-ApiSession -Name 'pipe2' -BaseUrl 'https://api2.example.com'");

        var (_, objects, errors) = await ExecuteCommand("Get-ApiSession | Where-Object { $_.Name -eq 'pipe1' }");

        Assert.Empty(errors);
        var obj = Assert.Single(objects);
        Assert.Equal(ObjectKind.ApiSession, obj.Kind);
        Assert.Equal("pipe1", obj.Properties["Name"]?.ToString());
    }
}
