using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;

using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class DbRpcHandlerConnectTests : IDisposable
{
    private readonly TestTempDir _directoryTmp = TestTempDir.Create("db");
    private string _directory => _directoryTmp.Path;

    [Fact]
    public async Task Connect_OpensExistingSqliteReadOnlyAndReturnsOpaqueClientHandle()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, new { path });

        var id = response.GetProperty("result").GetProperty("connectionId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.DoesNotContain(path, id!, StringComparison.OrdinalIgnoreCase);
        Assert.True(handler.OwnsConnection(client.Id, id!));
    }

    [Theory]
    [InlineData("relative.db", "sqlite", "readOnly")]
    [InlineData("relative.db", "postgres", "readOnly")]
    [InlineData("relative.db", "sqlite", "readWrite")]
    [InlineData("Data Source=/tmp/db.sqlite", "sqlite", "readOnly")]
    public async Task Connect_RejectsUnsafeInputsBeforeOpening(string path, string driver, string accessMode)
    {
        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, new { path, driver, accessMode });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    [Fact]
    public async Task Connect_RejectsMissingFileWithoutCreatingIt()
    {
        var path = Path.Combine(_directory, "missing.sqlite");
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, new { path });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Connect_RejectsExistingNonSqliteFileBeforeOpening()
    {
        var path = Path.Combine(_directory, "not-sqlite.db");
        await File.WriteAllTextAsync(path, "this is not a sqlite database");
        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    [Fact]
    public async Task Handle_IsScopedToCreatorClientAndCleanupDisposesIt()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var owner = CreateClient(out var output);
        await using var other = CreateClient(out _);
        var response = await Dispatch(handler, owner, output, new { path });
        var id = response.GetProperty("result").GetProperty("connectionId").GetString()!;

        Assert.True(handler.OwnsConnection(owner.Id, id));
        Assert.False(handler.OwnsConnection(other.Id, id));
        Assert.False(handler.OwnsConnection(owner.Id, "unknown"));

        handler.CleanupClient(owner.Id);
        Assert.False(handler.OwnsConnection(owner.Id, id));
        using var writable = new SqliteConnection($"Data Source={path};Mode=ReadWrite;Pooling=False");
        writable.Open();
    }

    [Fact]
    public async Task HandleResolution_ReturnsSameOpaqueErrorForUnknownAndOtherClientHandles()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var owner = CreateClient(out var ownerOutput);
        await using var other = CreateClient(out var otherOutput);
        var connected = await Dispatch(handler, owner, ownerOutput, DbCapabilityMethods.Connect, new { path });
        var id = connected.GetProperty("result").GetProperty("connectionId").GetString()!;

        var crossClient = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Schema, new { connectionId = id });
        var unknown = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Schema, new { connectionId = "unknown" });

        Assert.Equal(crossClient.GetProperty("error").GetRawText(), unknown.GetProperty("error").GetRawText());
        Assert.DoesNotContain(id, crossClient.GetProperty("error").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnavailableDriver_ReturnsTypedCapabilityUnavailable()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler(_ => throw new DllNotFoundException("sqlite native unavailable"));
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, new { path });

        var error = response.GetProperty("error");
        Assert.Equal(CapabilityErrors.CapabilityUnavailable, error.GetProperty("code").GetInt32());
        Assert.Equal(CapabilityIds.Database, error.GetProperty("data").GetProperty("capabilityId").GetString());
        Assert.Equal(CapabilityUnavailableReasons.PreconditionsNotMet,
            error.GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Composition_AdvertisesBundledSqliteReadOnlyMetadata()
    {
        using var composition = CapabilityComposition.Create();
        var response = await composition.Catalog.ListAsync(CancellationToken.None);
        var db = Assert.Single(response.Capabilities, item => item.Id == CapabilityIds.Database);

        Assert.True(db.Available);
        var driver = Assert.Single(db.Details!.Drivers!);
        Assert.Equal(DbDrivers.Sqlite, driver.Id);
        Assert.Equal([DbAccessModes.ReadOnly], driver.AccessModes);
    }

    public void Dispose() => _directoryTmp.Dispose();

    private string CreateDatabase()
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sample(id INTEGER PRIMARY KEY);";
        command.ExecuteNonQuery();
        return path;
    }

    private static ServerClient CreateClient(out MemoryStream output)
    {
        output = new MemoryStream();
        return new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
    }

    private static async Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client,
        MemoryStream output, object parameters)
        => await Dispatch(handler, client, output, DbCapabilityMethods.Connect, parameters);

    private static async Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client,
        MemoryStream output, string method, object parameters)
    {
        output.SetLength(0);
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
