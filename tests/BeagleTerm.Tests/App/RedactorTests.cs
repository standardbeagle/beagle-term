using BeagleTerm.App.Reports;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// What a bug report must never carry out of the machine. Each case is a shape a real log or stack
/// trace contains; the assertion is on what is GONE, plus that ordinary text survives.
/// </summary>
public class RedactorTests
{
    private static Redactor Win() => new(@"C:\Users\dev", "jdoe", "ANDY-PC");
    private static Redactor Mac() => new("/Users/runner", "runner", "Mac-123");

    [Fact]
    public void HomePath_BecomesTilde_InBothSlashStyles()
    {
        var r = Win();
        Assert.Equal(@"~\work\x.log", r.Redact(@"C:\Users\dev\work\x.log"));
        Assert.Equal("~/work/x.log", r.Redact("C:/Users/dev/work/x.log"));
        Assert.Equal("opened ~\\a and ~\\b", r.Redact(@"opened c:\users\dev\a and C:\Users\dev\b"));
    }

    [Fact]
    public void AnotherUsersHome_IsScrubbed_Too()
    {
        // A log line from a remote host names that host's user, not this machine's.
        var r = Win();
        Assert.DoesNotContain("deploy", r.Redact("/home/deploy/.beagle-term/server.log"));
        Assert.DoesNotContain("alice", r.Redact(@"C:\Users\alice\AppData\x"));
        Assert.StartsWith("/Users/~", r.Redact("/Users/bob/Library/x"));
    }

    [Fact]
    public void MachineAndUserName_AreReplaced_OnlyAsWholeWords()
    {
        var r = Mac();
        Assert.Equal("on <host> as <user>", r.Redact("on Mac-123 as runner"));
        // "runners" and "Mac-1234" are other words; they are not this machine or this user.
        Assert.Equal("runners Mac-1234", r.Redact("runners Mac-1234"));
    }

    [Theory]
    [InlineData("Authorization: Bearer abcdef0123456789")]
    [InlineData("authorization: Basic dXNlcjpwYXNz")]
    [InlineData("Cookie: session=abc123; theme=dark")]
    public void AuthHeaders_LoseTheirValue(string line)
    {
        var s = Win().Redact(line);
        Assert.Contains("<redacted>", s);
        Assert.DoesNotContain("abcdef0123456789", s);
        Assert.DoesNotContain("dXNlcjpwYXNz", s);
        Assert.DoesNotContain("abc123", s);
    }

    [Theory]
    [InlineData("MOSH CONNECT 60001 4NeCCgvZFe2RnPgrcU1PQw")]
    [InlineData("mosh failed: MOSH CONNECT 60001 4NeCCgvZFe2RnPgrcU1PQw (exit 1)")]
    [InlineData("""{"remote":{"mosh":{"port":60001,"addresses":["10.0.0.7"],"key":"4NeCCgvZFe2RnPgrcU1PQw=="}}}""")]
    [InlineData("MOSH_KEY=4NeCCgvZFe2RnPgrcU1PQw mosh-client 10.0.0.7 60001")]
    public void AMoshSessionsKey_IsRedacted(string line)
    {
        var s = Win().Redact(line);
        Assert.DoesNotContain("4NeCC", s);
        Assert.Contains("60001", s);
    }

    [Theory]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("github_pat_11ABCDEFG0abcdefghijklmnop_qrstuvwxyz")]
    [InlineData("sk-abcdefghijklmnopqrstuvwxyz0123")]
    [InlineData("xoxb-1234567890-abcdefghij")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    [InlineData("eyJhbGciOiJIUzI1.eyJzdWIiOiIxMjM0.SflKxwRJSMeKKF2QT4")]
    public void TokensRecognisedByShape_AreRemoved(string token)
    {
        var s = Win().Redact($"calling with {token} now");
        Assert.DoesNotContain(token, s);
        Assert.Equal("calling with <redacted token> now", s);
    }

    [Theory]
    [InlineData("GITHUB_TOKEN=hunter2hunter2", "hunter2hunter2")]
    [InlineData("password: s3cr3t!", "s3cr3t!")]
    [InlineData("\"api_key\": \"abc-xyz-123\"", "abc-xyz-123")]
    [InlineData("--passphrase=correct-horse", "correct-horse")]
    [InlineData("client_secret='quoted value here'", "quoted value here")]
    public void SecretNamedAssignments_LoseTheValue_KeepTheName(string text, string secret)
    {
        var s = Win().Redact(text);
        Assert.DoesNotContain(secret, s);
        Assert.Contains("<redacted>", s);
    }

    [Fact]
    public void PrivateKeyBlock_IsRemovedWhole_EvenWhenTruncated()
    {
        var key = "before\n-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXk\nAAAA\n-----END OPENSSH PRIVATE KEY-----\nafter";
        var s = Win().Redact(key);
        Assert.Equal("before\n<redacted private key>\nafter", s);

        // A log tail can cut the block off before its END line; nothing after BEGIN may survive.
        var cut = Win().Redact("x\n-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEA");
        Assert.DoesNotContain("MIIE", cut);
    }

    [Fact]
    public void UrlCredentials_AreRemoved_HostKept()
    {
        var s = Win().Redact("cloning https://user:p4ss@github.com/standardbeagle/x.git");
        Assert.DoesNotContain("p4ss", s);
        Assert.Contains("github.com/standardbeagle/x.git", s);
    }

    [Fact]
    public void Emails_AndRemoteIps_AreScrubbed_LoopbackIsNot()
    {
        var s = Win().Redact("from a@b.com to 10.0.0.12 via 127.0.0.1 and 0.0.0.0 and 203.0.113.9");
        Assert.Equal("from <email> to <ip> via 127.0.0.1 and 0.0.0.0 and <ip>", s);
    }

    [Fact]
    public void OrdinaryText_PassesThroughUntouched()
    {
        const string text = "[12:00:01] Connect ok, 3 sessions, 2 desktops (version 1.4.2, 4.5 MB)";
        Assert.Equal(text, Win().Redact(text));
        Assert.Equal("", Win().Redact(null));
        Assert.Equal("", Win().Redact(""));
    }

    [Fact]
    public void BlankProfile_DoesNotBlankEverything()
    {
        // An empty or unknown home must not turn the replace into "insert ~ between every character".
        var r = new Redactor("", null, "");
        Assert.Equal("plain text", r.Redact("plain text"));
    }
}
