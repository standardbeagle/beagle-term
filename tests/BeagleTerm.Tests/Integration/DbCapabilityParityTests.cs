using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// ORDER-7 acceptance slice: proves the SQLite database capability behaves identically no
/// matter which channel carries it. The feature logic is transport-neutral (a single
/// <see cref="DbRpcHandler"/> that every host runs), so ONE shared parity scenario is run
/// against multiple channel adapters:
///
///   • DirectHandlerChannel  — the transport-neutral core every host shares.
///   • InProcessBridgeChannel — the real JSON-RPC transport (SessionBridge → SessionServer)
///     that local, WSL, SSH-FD and SSH-SC all funnel through identically.
///
/// The cross-machine WSL / SSH-FD (2232) / SSH-SC (2229) legs of the same scenario run in
/// tests/playwright/tests/database-capability.spec.ts (they need Docker/WSL fixtures). Here the
/// channel setup differs but the assertions are byte-identical, which is the parity guarantee.
///
/// Also proves the "deliberately removed native SQLite → typed CapabilityUnavailable" contract,
/// which is exactly the failure mode a mis-packaged FD/SC artifact would exhibit.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DbCapabilityParityTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("beagle-db-parity-").FullName;

    [Fact]
    public async Task DbCapabilityParity_DirectHandlerChannel_MatchesTypedScenario()
    {
        var (path, blob) = CreateParityFixture();
        using var handler = new DbRpcHandler();
        var channel = new DirectHandlerChannel(handler);

        await RunParityScenarioAsync(channel, path, blob);
    }

    [Fact]
    public async Task DbCapabilityParity_InProcessBridgeChannel_MatchesTypedScenario()
    {
        // The bridge carries db.* over real JSON-RPC to the server's DbRpcHandler — the exact
        // path local/WSL/SSH share. Identical scenario, identical assertions, different channel.
        // Own the server so disposing it cleans up the client-scoped connection and releases the
        // sqlite file handle before the fixture directory is deleted.
        var (path, blob) = CreateParityFixture();
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using (server)
        {
            var channel = new BridgeChannel(bridge);
            await RunParityScenarioAsync(channel, path, blob);
        }
    }

    [Fact]
    public async Task DbCapabilityParity_TypedCapabilityUnavailable_WhenNativeSqliteRemoved()
    {
        // Simulate a host where the native SQLite asset was not packaged (the exact symptom of a
        // broken FD/SC artifact): connect must fail fast with typed CapabilityUnavailable, never
        // fall back to dummy data.
        var (path, _) = CreateParityFixture();
        using var handler = new DbRpcHandler(_ => throw new DllNotFoundException("native sqlite deliberately removed"));
        var channel = new DirectHandlerChannel(handler);

        var connect = await channel.DispatchAsync(DbCapabilityMethods.Connect, new { path });

        Assert.True(connect.IsError);
        Assert.Equal(CapabilityErrors.CapabilityUnavailable, connect.ErrorCode);
        Assert.Equal(CapabilityIds.Database,
            connect.Error.GetProperty("data").GetProperty("capabilityId").GetString());
        Assert.Equal(CapabilityUnavailableReasons.PreconditionsNotMet,
            connect.Error.GetProperty("data").GetProperty("reason").GetString());
    }

    // ── The one shared parity scenario ─────────────────────────────────────────────

    private static async Task RunParityScenarioAsync(IDbChannel channel, string dbPath, byte[] largeBlob)
    {
        var connect = await channel.DispatchAsync(DbCapabilityMethods.Connect, new { path = dbPath });
        Assert.False(connect.IsError, $"[{channel.Name}] connect failed: {connect.Raw}");
        var connectionId = connect.Result.GetProperty("connectionId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(connectionId), $"[{channel.Name}] no connectionId");

        // ── Typed values: null, lossless integer, text, bounded/truncated BLOB ──────
        var query = await channel.DispatchAsync(DbCapabilityMethods.Query, new
        {
            connectionId,
            sql = "SELECT id, label, note, payload FROM parity ORDER BY id",
            maxRows = 10
        });
        Assert.False(query.IsError, $"[{channel.Name}] query failed: {query.Raw}");

        var columns = query.Result.GetProperty("columns").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "id", "label", "note", "payload" }, columns);

        var rows = query.Result.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);

        // ORDER BY id → row 0 is id=2, row 1 is id=long.MaxValue.
        var first = rows[0].GetProperty("values");
        Assert.Equal("2", first[0].GetProperty("integerValue").GetString());
        Assert.Equal("Null", first[3].GetProperty("kind").GetString());          // NULL blob column

        var second = rows[1].GetProperty("values");
        Assert.Equal(long.MaxValue.ToString(), second[0].GetProperty("integerValue").GetString()); // lossless int
        Assert.Equal("parity-text", second[1].GetProperty("textValue").GetString());               // text
        Assert.Equal("Null", second[2].GetProperty("kind").GetString());                            // NULL note
        var blobValue = second[3].GetProperty("blobValue");
        Assert.Equal(largeBlob.Length, blobValue.GetProperty("byteLength").GetInt32());
        Assert.True(blobValue.GetProperty("truncated").GetBoolean());                                // bounded/truncated
        Assert.Equal(DbContractLimits.MaxBlobBytes,
            Convert.FromBase64String(blobValue.GetProperty("base64").GetString()!).Length);

        // ── Deterministic tables/views/columns ─────────────────────────────────────
        var schema = await channel.DispatchAsync(DbCapabilityMethods.Schema, new { connectionId });
        Assert.False(schema.IsError, $"[{channel.Name}] schema failed: {schema.Raw}");

        var tables = schema.Result.GetProperty("tables").EnumerateArray().ToArray();
        Assert.Equal(new[] { "parity", "parity_view" },
            tables.Select(t => t.GetProperty("name").GetString()).ToArray());
        Assert.Equal(new[] { "id", "label", "note", "payload" },
            tables[0].GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray());
        Assert.True(tables[0].GetProperty("columns")[0].GetProperty("primaryKey").GetBoolean());
        // `label TEXT NOT NULL` reports nullable=false; (INTEGER PRIMARY KEY is nullable in SQLite,
        // so assert the explicitly-constrained column instead.)
        Assert.False(tables[0].GetProperty("columns")[1].GetProperty("nullable").GetBoolean());
        // The view exposes exactly its two projected columns.
        Assert.Equal(new[] { "id", "label" },
            tables[1].GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray());

        // ── Invalid write / multi-statement requests rejected identically ───────────
        foreach (var rejected in new[]
        {
            "INSERT INTO parity(id) VALUES (99)",
            "UPDATE parity SET label = 'x'",
            "DELETE FROM parity",
            "SELECT 1; SELECT 2",
            "PRAGMA user_version",
        })
        {
            var response = await channel.DispatchAsync(DbCapabilityMethods.Query,
                new { connectionId, sql = rejected });
            Assert.True(response.IsError, $"[{channel.Name}] expected rejection for: {rejected}");
            Assert.Equal(JsonRpcProtocol.InvalidParams, response.ErrorCode);
        }
    }

    // ── Deterministic fixture identical for every channel ──────────────────────────

    private (string Path, byte[] Blob) CreateParityFixture()
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        var blob = Enumerable.Range(0, DbContractLimits.MaxBlobBytes + 64).Select(i => (byte)(i % 251)).ToArray();
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText =
                "CREATE TABLE parity(id INTEGER PRIMARY KEY, label TEXT NOT NULL, note TEXT, payload BLOB);" +
                "CREATE VIEW parity_view AS SELECT id, label FROM parity;";
            create.ExecuteNonQuery();
        }
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText =
                "INSERT INTO parity(id, label, note, payload) VALUES ($big, 'parity-text', NULL, $blob);" +
                "INSERT INTO parity(id, label, note, payload) VALUES (2, 'second', NULL, NULL);";
            insert.Parameters.AddWithValue("$big", long.MaxValue);
            insert.Parameters.AddWithValue("$blob", blob);
            insert.ExecuteNonQuery();
        }
        return (path, blob);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* a server-held sqlite handle may still be releasing; temp dir is disposable */ }
    }

    // ── Channel abstraction: one scenario, many transports ─────────────────────────

    private interface IDbChannel
    {
        string Name { get; }
        Task<ChannelResponse> DispatchAsync(string method, object parameters);
    }

    private readonly record struct ChannelResponse(JsonElement Root)
    {
        public bool IsError => Root.TryGetProperty("error", out _);
        public JsonElement Result => Root.GetProperty("result");
        public JsonElement Error => Root.GetProperty("error");
        public int ErrorCode => Error.GetProperty("code").GetInt32();
        public string Raw => Root.GetRawText();
    }

    /// <summary>Dispatches straight into the transport-neutral handler (no server, no wire).</summary>
    private sealed class DirectHandlerChannel : IDbChannel
    {
        private readonly DbRpcHandler _handler;
        private readonly ServerClient _client;
        private readonly MemoryStream _output;

        public DirectHandlerChannel(DbRpcHandler handler)
        {
            _handler = handler;
            _client = CreateClient(out _output);
        }

        public string Name => "direct-handler";

        public async Task<ChannelResponse> DispatchAsync(string method, object parameters)
        {
            _output.SetLength(0);
            var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)}," +
                       $"\"params\":{JsonSerializer.Serialize(parameters)}}}";
            await _handler.HandleAsync(method, _client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
            return new ChannelResponse(
                JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray())).RootElement.Clone());
        }

        private static ServerClient CreateClient(out MemoryStream output)
        {
            output = new MemoryStream();
            return new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        }
    }

    /// <summary>Dispatches over the real JSON-RPC bridge, normalizing to the shared shape.</summary>
    private sealed class BridgeChannel(ISessionBridge bridge) : IDbChannel
    {
        public string Name => "in-process-bridge";

        public async Task<ChannelResponse> DispatchAsync(string method, object parameters)
        {
            var response = await bridge.SendRequestAsync(method, parameters);
            var root = new JsonObject();
            if (response.Error is { } error)
            {
                root["error"] = new JsonObject
                {
                    ["code"] = error.Code,
                    ["message"] = error.Message,
                };
            }
            else
            {
                root["result"] = response.Result is { } result
                    ? JsonNode.Parse(result.GetRawText())
                    : null;
            }
            return new ChannelResponse(JsonSerializer.SerializeToElement(root));
        }
    }
}
