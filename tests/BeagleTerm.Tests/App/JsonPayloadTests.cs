using System.Text.Json;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class JsonPayloadTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("""{"name":5}""")]
    public void AbsentOrWrongKind_ReadsAsNull_WithoutThrowing(string json)
    {
        var payload = Parse(json);
        Assert.Null(JsonPayload.String(payload, "name"));
        Assert.Null(JsonPayload.Int(payload, "count"));
    }

    [Fact]
    public void ReadsStringsAndIntegers()
    {
        var payload = Parse("""{"name":"x","count":42}""");
        Assert.Equal("x", JsonPayload.String(payload, "name"));
        Assert.Equal(42, JsonPayload.Int(payload, "count"));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1e20")]
    [InlineData("9999999999")]
    public void ANumberThatIsNotAnInt32_IsAbsent(string number)
        => Assert.Null(JsonPayload.Int(Parse($$"""{"count":{{number}}}"""), "count"));
}
