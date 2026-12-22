using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests verifying that enhanced output types (ObjectData) survive the full
/// pipeline from PowerShell execution through JSON-RPC serialization and back to
/// <see cref="ObjectData"/> on the client side.
///
/// Tests are parameterized over "Local" (direct PowerShell) and "Remote" (JSON-RPC round-trip)
/// to confirm transport parity: the same command produces the same Kind/Widget/columns through
/// both paths. Remote-only tests specifically validate that ObjectData fields survive JSON
/// serialization/deserialization without loss.
///
/// Uses <see cref="SharedSessionServerFixture"/> so all tests share one PS runspace startup.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class EnhancedOutputIntegrationTests(SharedSessionServerFixture fixture)
{
    // ── Filesystem objects ────────────────────────────────────────────────────

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task FileSystem_Directory_ProducesDirectoryInfoKind(string ctx)
    {
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (objects, errors) = await fixture.RunContextAsync(ctx, $"Get-Item '{tempDir}'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.DirectoryInfo, objects[0].Kind);
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task FileSystem_File_ProducesFileInfoKind(string ctx)
    {
        // Write a temp file then Get-Item it — guaranteed to exist as a regular file.
        var tempFile = Path.Combine(Path.GetTempPath(), "beagle-enhanced-output-" + Guid.NewGuid().ToString("N") + ".txt")
            .Replace('\\', '/');
        List<ObjectData> objects;
        List<string> errors;
        try
        {
            (objects, errors) = await fixture.RunContextAsync(ctx,
                $"Set-Content '{tempFile}' 'x'; Get-Item '{tempFile}'");
        }
        finally
        {
            try { File.Delete(tempFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.FileInfo, objects[0].Kind);
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task FileSystem_Directory_HasExpectedColumns(string ctx)
    {
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (objects, errors) = await fixture.RunContextAsync(ctx, $"Get-Item '{tempDir}'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];
        Assert.NotEmpty(obj.Columns);
        Assert.Contains(obj.Columns, c => c.Name is "Name" or "FullName");
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task FileSystem_ColumnCount_MatchesColumnValues(string ctx)
    {
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (objects, errors) = await fixture.RunContextAsync(ctx, $"Get-Item '{tempDir}'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];
        Assert.Equal(obj.Columns.Count, obj.ColumnValues.Count);
    }

    // ── Process objects ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task Process_GetProcess_ProducesProcessKind(string ctx)
    {
        var (objects, errors) = await fixture.RunContextAsync(ctx,
            "Get-Process | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.Process, objects[0].Kind);
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task Process_HasRequiredFields(string ctx)
    {
        var (objects, errors) = await fixture.RunContextAsync(ctx,
            "Get-Process | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];

        Assert.False(string.IsNullOrEmpty(obj.Id));
        Assert.False(string.IsNullOrEmpty(obj.TypeName));
        Assert.False(string.IsNullOrEmpty(obj.DisplayName));
        Assert.NotNull(obj.Properties);
        Assert.NotNull(obj.Columns);
        Assert.NotNull(obj.ColumnValues);
    }

    // ── Generic PSCustomObject ────────────────────────────────────────────────

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task Generic_PSCustomObject_ProducesObjectWithRequiredFields(string ctx)
    {
        var (objects, errors) = await fixture.RunContextAsync(ctx,
            "[PSCustomObject]@{ Alpha = 'hello'; Beta = 42 }");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];

        Assert.False(string.IsNullOrEmpty(obj.Id));
        Assert.False(string.IsNullOrEmpty(obj.TypeName));
        Assert.NotNull(obj.Properties);
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("Remote")]
    public async Task Generic_Pipeline_StreamsAllObjects(string ctx)
    {
        var (objects, errors) = await fixture.RunContextAsync(ctx,
            "1..5 | ForEach-Object { [PSCustomObject]@{ N = $_; Label = \"item$_\" } }");

        Assert.Empty(errors);
        Assert.Equal(5, objects.Count);
    }

    // ── API session objects (Local only — Remote SessionServer has no injected services) ──

    [Fact]
    public async Task ApiSession_New_ProducesApiSessionKind()
    {
        var (objects, errors) = await fixture.RunContextAsync("Local",
            "New-ApiSession -Name 'enhanced-output-local' -BaseUrl 'https://api.example.com'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.ApiSession, objects[0].Kind);
    }

    [Fact]
    public async Task ApiSession_HasDisplayNameAndColumns()
    {
        var name = "enhanced-cols-local";
        var (objects, errors) = await fixture.RunContextAsync("Local",
            $"New-ApiSession -Name '{name}' -BaseUrl 'https://api.example.com'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];

        Assert.Contains(name, obj.DisplayName);
        Assert.Contains(obj.Columns, c => c.Name == "Name");
        Assert.Contains(obj.Columns, c => c.Name == "BaseUrl");
        Assert.Equal(obj.Columns.Count, obj.ColumnValues.Count);
    }

    // ── Network interface objects (Local only — Remote has no injected services) ──

    [Fact]
    public async Task NetworkInterface_ProducesInterfaceEntryKind()
    {
        var (objects, errors) = await fixture.RunContextAsync("Local",
            "Get-NetworkInterface | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.InterfaceEntry, objects[0].Kind);
    }

    [Fact]
    public async Task NetworkInterface_HasNetworkGridWidget()
    {
        var (objects, errors) = await fixture.RunContextAsync("Local",
            "Get-NetworkInterface | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.Equal("networkGrid", objects[0].Widget);
    }

    [Fact]
    public async Task NetworkInterface_HasRequiredColumns()
    {
        var (objects, errors) = await fixture.RunContextAsync("Local",
            "Get-NetworkInterface | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        var obj = objects[0];
        Assert.Contains(obj.Columns, c => c.Name == "Name");
        Assert.Contains(obj.Columns, c => c.Name == "IPv4Address");
        Assert.Equal(obj.Columns.Count, obj.ColumnValues.Count);
    }

    // ── JSON transport round-trip (Remote only) ───────────────────────────────
    // These tests verify that ObjectData fields survive JSON serialization through the bridge.
    // They use RemoteContext explicitly because it's the path that does JSON round-trips.

    [Fact]
    public async Task RemoteTransport_TypeName_NonEmptyAfterJsonRoundTrip()
    {
        var (objects, errors) = await fixture.RunContextAsync("Remote",
            "Get-Process | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.False(string.IsNullOrEmpty(objects[0].TypeName),
            "TypeName must survive JSON round-trip through the bridge");
    }

    [Fact]
    public async Task RemoteTransport_Kind_MapsToNonGenericForKnownTypes()
    {
        // DirectoryInfo comes from a known converter — must not fall back to Generic.
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (objects, errors) = await fixture.RunContextAsync("Remote", $"Get-Item '{tempDir}'");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.NotEqual(ObjectKind.Generic, objects[0].Kind);
    }

    [Fact]
    public async Task RemoteTransport_Properties_DictionaryPreservedAfterJsonRoundTrip()
    {
        // Properties dict must survive JSON deserialization.
        var (objects, errors) = await fixture.RunContextAsync("Remote",
            "[PSCustomObject]@{ X = 'round-trip-value'; Y = 99 }");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.NotNull(objects[0].Properties);
    }

    // ── Raw bridge JSON tests (via ps.object notification structure) ──────────
    // These verify the JSON envelope the SessionServer emits before ObjectData deserialization.
    // Use commands available without injected services (Get-Process, Get-Item).

    [Fact]
    public async Task BridgeJson_PsObject_HasDataProperty()
    {
        var (objects, _, _) = await fixture.ExecuteAndCollectAsync(
            "Get-Process | Select-Object -First 1");

        Assert.NotEmpty(objects);
        var obj = objects[0];
        Assert.True(obj.TryGetProperty("typeName", out var tn), "ps.object data must have 'typeName'");
        Assert.False(string.IsNullOrEmpty(tn.GetString()));
    }

    [Fact]
    public async Task BridgeJson_Kind_IsProcessForGetProcess()
    {
        var (objects, _, _) = await fixture.ExecuteAndCollectAsync(
            "Get-Process | Select-Object -First 1");

        Assert.NotEmpty(objects);
        var obj = objects[0];
        Assert.True(obj.TryGetProperty("kind", out var kindEl),
            "ps.object data must have 'kind' field");
        // The wire form is a name today; accept the numeric form too so the test pins the
        // kind, not the serializer's choice.
        var actual = kindEl.ValueKind == System.Text.Json.JsonValueKind.Number
            ? (ObjectKind)kindEl.GetInt32()
            : Enum.Parse<ObjectKind>(kindEl.GetString()!, ignoreCase: true);
        Assert.Equal(ObjectKind.Process, actual);
    }

    // ── Cross-transport parity ────────────────────────────────────────────────

    [Fact]
    public async Task Parity_DirectoryInfo_LocalAndRemote_ProduceSameKind()
    {
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (localObjects, _) = await fixture.RunContextAsync("Local", $"Get-Item '{tempDir}'");
        var (remoteObjects, _) = await fixture.RunContextAsync("Remote", $"Get-Item '{tempDir}'");

        Assert.NotEmpty(localObjects);
        Assert.NotEmpty(remoteObjects);
        Assert.Equal(localObjects[0].Kind, remoteObjects[0].Kind);
    }

    [Fact]
    public async Task Parity_Process_LocalAndRemote_ProduceSameKind()
    {
        var (localObjects, _) = await fixture.RunContextAsync("Local",
            "Get-Process | Select-Object -First 1");
        var (remoteObjects, _) = await fixture.RunContextAsync("Remote",
            "Get-Process | Select-Object -First 1");

        Assert.NotEmpty(localObjects);
        Assert.NotEmpty(remoteObjects);
        Assert.Equal(localObjects[0].Kind, remoteObjects[0].Kind);
    }

    // Parity tests for service-dependent types (NetworkInterface, ApiSession) removed —
    // Remote SessionServer no longer injects services (BeagleTerm.Core decoupling).
}
