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
    [Fact]
    public void ARefusedPasswordSaysToCheckTheUserNameAndPassword()
    {
        // What a manual workspace://beagle@<ip> reported with nothing more to go on.
        var ex = new Exception("Authentication failed. These methods failed: password, none.");
        Assert.Equal("tried: password, none; the server refused the password: check the user name and the password",
            SshAuthOutcome.DescribeWithAdvice(ex));
    }

    [Fact]
    public void AKeyOnlyServerWithNoKeyOfferedSaysToSetUpKeyLogin()
    {
        var ex = new Exception("These methods failed: none. These methods were rejected: password, keyboard-interactive.");
        Assert.Contains("accepts only key login, and no key was offered", SshAuthOutcome.DescribeWithAdvice(ex));
    }

    [Fact]
    public void AKeyOnlyServerThatRefusedEveryKeySaysToAddTheKey()
    {
        var ex = new Exception("These methods failed: publickey. These methods were rejected: password, keyboard-interactive.");
        Assert.Contains("none of your keys was accepted: add your public key", SshAuthOutcome.DescribeWithAdvice(ex));
    }

    [Fact]
    public void RefusedKeysOnAServerThatTakesPasswordsSuggestAPassword()
    {
        var ex = new Exception("These methods failed: publickey.");
        Assert.Contains("connect with a password", SshAuthOutcome.DescribeWithAdvice(ex));
    }

    [Fact]
    public void APasswordOnlyServerSaysToUseAPassword()
    {
        var ex = new Exception("These methods failed: none. These methods were rejected: publickey.");
        Assert.Contains("does not take key login: connect with a password", SshAuthOutcome.DescribeWithAdvice(ex));
    }

    [Fact]
    public void NoListsMeansNoAdvice() => Assert.Null(SshAuthOutcome.DescribeWithAdvice(new Exception("timed out")));
}
