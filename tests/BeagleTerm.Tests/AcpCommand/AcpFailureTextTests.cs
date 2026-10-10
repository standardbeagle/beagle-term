using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// What a failed agent request may say to the client as <c>acp.error</c>. A turn's failure used to
/// go out as the raw <c>ex.Message</c>, so a broken stdin pipe or a disposed connection named
/// daemon internals. Deliberately not in the <c>.Acp.</c> namespace: the fast gate excludes it.
/// </summary>
public class AcpFailureTextTests
{
    [Fact]
    public void UserFacingAndAgentErrors_GoOutAsWritten()
    {
        Assert.Equal("wait for the previous prompt",
            AcpService.PublicFailureText(new AcpUserFacingException("wait for the previous prompt")));
        // AcpConnection's prefix marks the agent's own JSON-RPC error, addressed to its user.
        Assert.Equal("ACP error: rate limited",
            AcpService.PublicFailureText(new InvalidOperationException("ACP error: rate limited")));
    }

    [Theory]
    [MemberData(nameof(InternalFailures))]
    public void InternalFailures_AreReplacedWithFixedText(Exception ex)
    {
        var text = AcpService.PublicFailureText(ex);

        Assert.DoesNotContain("__SENTINEL__", text);
        Assert.DoesNotContain("AcpConnection", text);
    }

    public static TheoryData<Exception> InternalFailures() => new()
    {
        new IOException("Broken pipe : '/run/user/1000/__SENTINEL__'"),
        new ObjectDisposedException("AcpConnection"),
        new InvalidOperationException("__SENTINEL__ is not an agent error"),
        new OperationCanceledException("__SENTINEL__"),
        new UnauthorizedAccessException("/home/__SENTINEL__"),
    };
}
