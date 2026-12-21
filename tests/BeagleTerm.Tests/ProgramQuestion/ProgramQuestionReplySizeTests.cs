using System.Text.Json;
using BeagleTerm.SessionServer.ProgramQuestion;
using Xunit;

namespace BeagleTerm.Tests.ProgramQuestion;

/// <summary>
/// A reply too large for a client to read is answered with a specific too-large error for its id, never sent whole.
/// A client stops reading at its own limit (bctl at 4 MiB), so an oversized reply used to end as a dropped
/// connection or a reader error that named nothing.
/// </summary>
public class ProgramQuestionReplySizeTests
{
    private static readonly JsonElement Id = JsonDocument.Parse("7").RootElement.Clone();

    [Fact]
    public void AReplyOverTheLimit_IsATooLargeErrorForItsId()
    {
        var reply = "{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{\"content\":\"" + new string('x', 200) + "\"}}";

        var sent = ProgramQuestionService.FitReply(Id, reply, maxBytes: 100);

        using var doc = JsonDocument.Parse(sent);
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("too-large", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.Contains("100-byte", error.GetProperty("message").GetString());
    }

    [Fact]
    public void AReplyWithinTheLimit_IsSentAsItIs()
    {
        const string reply = "{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{}}";
        Assert.Same(reply, ProgramQuestionService.FitReply(Id, reply, maxBytes: 100));
    }
}
