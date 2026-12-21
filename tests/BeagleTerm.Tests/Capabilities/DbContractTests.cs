using System.Text.Json;
using BeagleTerm.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public class DbContractTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Connect_Query_And_Schema_RoundTrip()
    {
        var connect = new DbConnectRequest(Path.GetFullPath("fixture.sqlite"));
        var query = new DbQueryRequest("connection-1", "select * from sample", 25);
        var schema = new DbSchemaRequest("connection-1");

        AssertJsonRoundTrip(connect);
        AssertJsonRoundTrip(query);
        AssertJsonRoundTrip(schema);
        Assert.Equal(DbDrivers.Sqlite, connect.Driver);
        Assert.Equal(DbAccessModes.ReadOnly, connect.AccessMode);
    }

    [Fact]
    public void Connect_Rejects_RelativePaths_And_HasNoConnectionString()
    {
        Assert.Throws<ArgumentException>(() => new DbConnectRequest("relative.sqlite"));
        // A POSIX absolute path is a valid HOST path for a Linux daemon; the GUI builds this DTO
        // on Windows for exactly that case (WSL/SSH sessions), and must not judge it by Windows
        // rules. The daemon's containment decides on its own host.
        Assert.Equal("/work/fixture.sqlite", new DbConnectRequest("/work/fixture.sqlite").Path);
        Assert.Throws<ArgumentException>(() => new DbConnectRequest("/"));
        Assert.Throws<ArgumentException>(() => new DbConnectRequest("/work\\mixed.sqlite"));
        Assert.Throws<ArgumentException>(() =>
            new DbConnectRequest(Path.GetFullPath("fixture.sqlite"), "postgres", DbAccessModes.ReadOnly));
        Assert.Throws<ArgumentException>(() =>
            new DbConnectRequest(Path.GetFullPath("fixture.sqlite"), DbDrivers.Sqlite, "readWrite"));
        Assert.DoesNotContain(typeof(DbConnectRequest).GetProperties(),
            property => property.Name.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Query_Rejects_Unbounded_RowLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DbQueryRequest("connection-1", "select 1", DbContractLimits.MaxRows + 1));
    }

    [Fact]
    public void Descriptor_RoundTrips_DriverMetadata_And_Allows_MissingDetails()
    {
        var descriptor = new CapabilityDescriptor(
            CapabilityIds.Database,
            1,
            true,
            new CapabilityDetails(new[]
            {
                new DbDriverAdvertisement(DbDrivers.Sqlite, new[] { DbAccessModes.ReadOnly })
            }));

        AssertJsonRoundTrip(descriptor);

        var legacy = JsonSerializer.Deserialize<CapabilityDescriptor>(
            "{\"id\":\"filetree\",\"version\":1,\"available\":true}", Options);
        Assert.NotNull(legacy);
        Assert.Null(legacy!.Details);
    }

    [Fact]
    public void CapabilityUnavailable_HasStableSafeTypedDetail()
    {
        var detail = new CapabilityUnavailable(CapabilityIds.Database, CapabilityUnavailableReasons.NotAdvertised);

        Assert.Equal(-32010, CapabilityErrors.CapabilityUnavailableCode);
        Assert.Equal(detail, RoundTrip(detail));
        Assert.DoesNotContain("exception", JsonSerializer.Serialize(detail, Options), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Results_RoundTrip_Nulls_LosslessIntegers_Blobs_And_Truncation()
    {
        var result = new DbQueryResult(
            new[] { new DbColumn("nothing"), new DbColumn("integer"), new DbColumn("blob") },
            new[]
            {
                new DbRow(new[]
                {
                    DbScalar.Null(),
                    DbScalar.Integer("9223372036854775807"),
                    DbScalar.Blob("AQID", byteLength: 10, truncated: true)
                })
            },
            truncated: true);

        var restored = RoundTrip(result);
        Assert.Equal("9223372036854775807", restored.Rows[0].Values[1].IntegerValue);
        Assert.Equal(10, restored.Rows[0].Values[2].BlobValue!.ByteLength);
        Assert.True(restored.Rows[0].Values[2].BlobValue!.Truncated);
        Assert.True(restored.Truncated);
        Assert.Equal(DbScalarKind.Null, restored.Rows[0].Values[0].Kind);
    }

    [Fact]
    public void TruncatedText_RoundTrips_AndPlainTextOmitsTheTruncationFields()
    {
        var truncated = RoundTrip(DbScalar.TruncatedText("abc", byteLength: 70_000));
        var plain = JsonSerializer.Serialize(DbScalar.Text("abc"), Options);

        Assert.True(truncated.TextTruncated);
        Assert.Equal(70_000, truncated.TextByteLength);
        Assert.Equal("abc", truncated.TextValue);
        Assert.DoesNotContain("textTruncated", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("textByteLength", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void TruncatedText_RequiresTextKindAndALongerRealLength()
    {
        Assert.Throws<ArgumentException>(() => DbScalar.TruncatedText("abc", byteLength: 3));
        Assert.Throws<ArgumentException>(() =>
            new DbScalar(DbScalarKind.Integer, null, null, "1", null, textTruncated: true, textByteLength: 9));
        Assert.Throws<ArgumentException>(() =>
            new DbScalar(DbScalarKind.Text, "abc", null, null, null, textTruncated: false, textByteLength: 9));
        Assert.Throws<ArgumentException>(() =>
            new DbScalar(DbScalarKind.Text, "abc", null, null, null, textTruncated: true, textByteLength: null));
    }

    [Fact]
    public void Close_RoundTrips_AndRequiresAConnectionId()
    {
        AssertJsonRoundTrip(new DbCloseRequest("connection-1"));
        AssertJsonRoundTrip(new DbCloseResult(true));
        Assert.Throws<ArgumentException>(() => new DbCloseRequest(" "));
    }

    [Fact]
    public void ErrorMessages_AreAClosedAllowlist()
    {
        Assert.True(DbErrorMessages.IsAllowlisted(DbErrorMessages.NotSingleSelect));
        Assert.False(DbErrorMessages.IsAllowlisted("SQLite Error 1: no such table: secret"));
        Assert.False(DbErrorMessages.IsAllowlisted(null));
    }

    [Fact]
    public void Schema_RoundTrips_BoundedTypedShape()
    {
        var result = new DbSchemaResult(new[]
        {
            new DbTable("sample", new[] { new DbSchemaColumn("id", "INTEGER", false, true) })
        }, truncated: false);

        AssertJsonRoundTrip(result);
    }

    private static T RoundTrip<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    private static void AssertJsonRoundTrip<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, Options);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(json, Options), Options));
    }
}
