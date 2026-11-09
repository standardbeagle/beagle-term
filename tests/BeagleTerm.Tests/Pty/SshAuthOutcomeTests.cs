using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

public class SshAuthOutcomeTests
{
    [Fact]
    public void ReadsWhatWasTriedAndWhatTheServerRejected()
    {
        var ex = new Exception("The connection could not be established - AuthenticationFailed - Authentication failed. These methods failed: password. No methods were skipped. These methods were rejected: publickey, keyboard-interactive.");
        Assert.Equal("tried: password; not offered by the server: publickey, keyboard-interactive", SshAuthOutcome.Describe(ex));
    }

    [Fact]
    public void DropsAnythingThatIsNotAStandardMethodName_AndFindsTextOnAnInnerException()
    {
        var ex = new InvalidOperationException("outer", new Exception("These methods failed: password, /etc/shadow, x."));
        Assert.Equal("tried: password", SshAuthOutcome.Describe(ex));
    }

    [Fact]
    public void AListWithNoClosingPeriodIsStillRead()
    {
        // The final list of a message may end the text without a period.
        var ex = new Exception("Authentication failed. These methods failed: password. These methods were rejected: publickey");
        Assert.Equal("tried: password; not offered by the server: publickey", SshAuthOutcome.Describe(ex));
    }

    [Fact]
    public void NoListsMeansNoHint() => Assert.Null(SshAuthOutcome.Describe(new Exception("timed out")));

    [Fact]
    public void TheHintReachesTheUserMessage()
    {
        var e = new ConnectionFailedException(ConnectionFailureReason.AuthFailed, stage: "ssh:auth", host: "h", hint: "tried: password");
        Assert.Contains("authentication failed (tried: password)", e.Message);
    }
}
