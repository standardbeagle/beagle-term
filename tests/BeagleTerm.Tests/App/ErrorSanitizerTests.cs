using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="ErrorSanitizer"/> is the one gate between a caught exception and the wire. The
/// generic path must hide the message; the allowlist must be by TYPE, so that an exception whose
/// constructor composed a user-facing message still reaches the user intact.
/// </summary>
public class ErrorSanitizerTests
{
    [Fact]
    public void GenericException_HidesTheMessageAndNamesTheType()
    {
        const string secret = @"C:\Users\someone\.ssh\id_ed25519";
        var text = ErrorSanitizer.ForClient(new IOException($"cannot open {secret}"));

        Assert.DoesNotContain(secret, text);
        Assert.Contains("IOException", text);
    }

    [Fact]
    public void InvalidOperationException_IsNotUserFacing()
    {
        // The thrower controls the text, so it can say anything — including a socket path.
        var text = ErrorSanitizer.ForClient(new InvalidOperationException("bridge at /run/user/1000/beagle.sock is gone"));
        Assert.DoesNotContain("/run/user", text);
    }

    [Fact]
    public void UnknownSession_KeepsItsMessage()
    {
        // The id is the client's own; hiding it turns an actionable error into a generic one.
        var ex = new UnknownSessionException("sm-42");
        Assert.True(ErrorSanitizer.IsUserFacing(ex));
        Assert.Equal(ex.Message, ErrorSanitizer.ForClient(ex));
        Assert.Contains("sm-42", ErrorSanitizer.ForClient(ex));
    }

    [Fact]
    public void ConnectionOutcomes_KeepTheirMessages()
    {
        var timeout = new ConnectionTimeoutException("user@host:22", TimeSpan.FromSeconds(15));
        // The second argument is DETAIL (log only). The message a client sees is composed by
        // the exception from the reason — that is what makes the type safe to allowlist.
        var failed = new ConnectionFailedException(ConnectionFailureReason.AuthFailed,
            "ssh: /home/u/.ssh/id_rsa: Permission denied (publickey)", stage: "ssh:connect", host: "user@host");

        Assert.Equal(timeout.Message, ErrorSanitizer.ForClient(timeout));
        var text = ErrorSanitizer.ForClient(failed);
        Assert.Equal(failed.Message, text);
        Assert.Contains("authentication failed", text);
        Assert.Contains("ssh:connect", text);
        Assert.Contains("user@host", text);
        Assert.DoesNotContain("Permission denied", text);
        Assert.DoesNotContain("/home/u", text);
        Assert.Contains("Permission denied", failed.ToString()); // the log keeps the detail
    }

    [Fact]
    public void PlainArgumentException_IsClientInputValidation_AndKeepsItsMessage()
    {
        // ConnectionProfileService rejects a bad profile this way; the text describes the request.
        Assert.Equal("Invalid TransportKind 'x'.", ErrorSanitizer.ForClient(new ArgumentException("Invalid TransportKind 'x'.")));
    }

    [Fact]
    public void DerivedArgumentExceptions_NameOurParameters_AndAreHidden()
    {
        Assert.DoesNotContain("socketPath", ErrorSanitizer.ForClient(new ArgumentNullException("socketPath")));
        Assert.DoesNotContain("cols", ErrorSanitizer.ForClient(new ArgumentOutOfRangeException("cols")));
    }

    [Fact]
    public void Cancellation_GetsAFixedMessage()
    {
        var text = ErrorSanitizer.ForClient(new OperationCanceledException("gave up on /var/secret/path"));
        Assert.DoesNotContain("/var/secret", text);
        Assert.Contains("cancelled", text);
    }

    [Fact]
    public void AcpUserFacing_KeepsItsMessage()
    {
        // The agent's own authentication instructions, composed for its user. Scrubbing them
        // turned "run `opencode auth login`" into "The request failed on the backend".
        var ex = new BeagleTerm.Acp.AcpUserFacingException(
            "The agent could not start a session and reports it needs authentication: Run `opencode auth login`");
        Assert.True(ErrorSanitizer.IsUserFacing(ex));
        Assert.Contains("opencode auth login", ErrorSanitizer.ForClient(ex));
    }
}
