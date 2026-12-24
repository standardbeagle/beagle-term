using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>How long a host keeps a remoting session: what is asked for after a refusal, and what the user is told.</summary>
public class PsRemoteIdleLimitTests
{
    // Windows Server 2025's own sentence, with an endpoint whose maximum is one hour.
    private const string Refusal = "Connecting to remote server 127.0.0.1 failed with the following error message : The WS-Management " +
        "service cannot process the request. The requested IdleTimeout of 86400000 is outside the allowed range. Specify an IdleTimeout " +
        "value between 60000 and 3600000, and retry the operation. For more information, see the about_Remote_Troubleshooting Help topic.";

    [Fact]
    public void ARefusal_IsAskedAgain_WithTheHostsOwnMaximum() =>
        Assert.Equal(3_600_000, PsRemoteIdleLimit.AllowedBelow(86_400_000, Refusal));

    [Theory]
    [InlineData("Zwischen 60000 und 3600000 angeben; 86400000 ist zu gross.", 3_600_000)]
    [InlineData("host srv-70000000 at 10.20000000.0.1 refused 86400000", PsRemoteIdleLimit.HostDefault)]
    [InlineData("no numbers at all", PsRemoteIdleLimit.HostDefault)]
    [InlineData("99999999999999999999 is too much", PsRemoteIdleLimit.HostDefault)]
    public void OnlyANumberThatCanBeTheMaximum_IsTaken(string text, int next) =>
        Assert.Equal(next, PsRemoteIdleLimit.AllowedBelow(86_400_000, text));

    [Fact]
    public void AnotherFailure_IsNotAboutTheLimit() =>
        Assert.Null(PsRemoteIdleLimit.NextRequest(new InvalidOperationException(Refusal), 86_400_000));

    [Fact]
    public void TheUserIsTold_WhatWasGranted_AndWhoseLimitItIs()
    {
        Assert.Equal("srv keeps this session for 24 hours after a lost connection.",
            new PsRemoteIdleLimit(86_400, 86_400, int.MaxValue / 1000).Sentence("srv"));
        var capped = new PsRemoteIdleLimit(3600, 86_400, 3600);
        Assert.True(capped.Capped);
        Assert.Equal("srv keeps this session for 1 hour after a lost connection. It allows no more than 1 hour; " +
            "BeagleTerm asked for 24 hours.", capped.Sentence("srv"));
        // A session picked up from before has its own, shorter limit; the host would have allowed more.
        Assert.False(new PsRemoteIdleLimit(7200, 86_400, int.MaxValue / 1000).Capped);
    }

    [Theory]
    [InlineData(60, "1 minute")]
    [InlineData(5400, "1 hour 30 minutes")]
    [InlineData(86_400, "24 hours")]
    [InlineData(604_800, "7 days")]
    [InlineData(2_147_483, "24 days 20 hours")]
    public void ALengthOfTime_ReadsAsAPersonSaysIt(int seconds, string text) =>
        Assert.Equal(text, PsRemoteIdleLimit.Duration(seconds));

    [Theory]
    [InlineData("psremote://srv?transport=wsman&idletimeout=59")]
    [InlineData("psremote://srv?transport=wsman&idletimeout=2147484")]
    [InlineData("psremote://srv?transport=ssh&idletimeout=7200")]
    public void ALimitNoHostCouldGrant_IsRefusedWhenNamed(string uri) =>
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse(uri));
}
