using System.Text;
using BeagleTerm.Acp;
using BeagleTerm.App.RemoteAccess;
using Xunit;

namespace BeagleTerm.Tests.Limits;

/// <summary>Limits that used to end in silence, a wait or a misleading "not answering" now say what was too large.</summary>
public class LimitsSaySoTests
{
    /// <summary>
    /// An agent reply over the ACP line limit was dropped and its request waited until cancelled. The id is read
    /// from the head of the dropped line so that request fails at once.
    /// </summary>
    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":42,\"result\":{\"x\":\"", 42L)]
    [InlineData("{\"id\" : 7, \"jsonrpc\":\"2.0\",\"error\":{", 7L)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"id\":3,\"params\":{", null)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{", null)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"result\":{\"id\":5,\"x\":\"", null)]
    public void TheReplyIdOfAnOversizedLine_IsReadFromItsHead(string head, long? id)
    {
        Assert.Equal(id, AcpConnection.ReplyIdOf(head));
    }

    /// <summary>A web control answer over its line limit read as "the host is not answering".</summary>
    [Fact]
    public async Task AnOversizedWebControlAnswer_IsTooLarge_NotSilence()
    {
        var line = new string('a', WebControlClient.MaxLineBytes + 10) + "\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line));

        var ex = await Assert.ThrowsAsync<WebControlClient.AnswerTooLargeException>(
            () => WebControlClient.ReadLineAsync(stream, CancellationToken.None));
        Assert.Contains(WebControlClient.MaxLineBytes.ToString(), ex.Message);
    }
}
