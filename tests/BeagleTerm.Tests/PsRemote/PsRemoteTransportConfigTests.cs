using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// <c>psremote://</c>: what the URI says, that it says it back the same way, which options apply to
/// which transport, and that a saved profile reaches the same config through the same parser.
/// </summary>
public class PsRemoteTransportConfigTests
{
    private static PsRemoteTransportConfig Parse(string uri) =>
        Assert.IsType<PsRemoteTransportConfig>(TransportConfig.Parse(uri));

    [Fact]
    public void Parse_HostOnly_TakesThePlatformDefaultTransport()
    {
        var c = Parse("psremote://server01");
        Assert.Equal("server01", c.Hostname);
        Assert.Null(c.Port);
        Assert.Null(c.Username);
        Assert.Null(c.Transport);
        // WSMan is the default where WinRM's client exists — a Windows daemon — and SSH elsewhere.
        Assert.Equal(OperatingSystem.IsWindows() ? PsRemoteTransport.WSMan : PsRemoteTransport.Ssh, c.EffectiveTransport);
        Assert.Equal(PsRemoteCredentialKind.Default, c.Credential);
        Assert.False(c.UseSsl);
        Assert.False(c.SkipsCertificateChecks);
    }

    [Fact]
    public void Parse_WsmanDefaults_PortFollowsSsl()
    {
        Assert.Equal(5985, Parse("psremote://srv?transport=wsman").EffectivePort);
        Assert.Equal(5986, Parse("psremote://srv?transport=wsman&ssl=1").EffectivePort);
        Assert.Equal(22, Parse("psremote://srv?transport=ssh").EffectivePort);
        Assert.Equal(6000, Parse("psremote://srv:6000?transport=wsman&ssl=1").EffectivePort);
    }

    [Fact]
    public void Parse_EveryWsmanOption()
    {
        var c = Parse("psremote://CORP%5Cadmin@srv.corp.example:5986?transport=wsman&ssl=1&configuration=JEA.Maintenance" +
                      "&auth=kerberos&credential=secret:SRV_ADMIN&opentimeout=30&operationtimeout=600&idletimeout=259200&proxy=winhttp");
        Assert.Equal(@"CORP\admin", c.Username);
        Assert.Equal(PsRemoteTransport.WSMan, c.Transport);
        Assert.True(c.UseSsl);
        Assert.Equal("JEA.Maintenance", c.ConfigurationName);
        Assert.Equal(PsRemoteAuthentication.Kerberos, c.Authentication);
        Assert.Equal(PsRemoteCredentialKind.Secret, c.Credential);
        Assert.Equal("SRV_ADMIN", c.CredentialSecret);
        Assert.Equal(30, c.OpenTimeoutSeconds);
        Assert.Equal(600, c.OperationTimeoutSeconds);
        Assert.Equal(259_200, c.IdleTimeoutSeconds);
        Assert.Equal(PsRemoteProxy.WinHttp, c.Proxy);
    }

    [Theory]
    [InlineData("psremote://srv")]
    [InlineData("psremote://alice@srv:2222?transport=ssh&keyfile=%2Fhome%2Falice%2F.ssh%2Fid_ed25519")]
    [InlineData("psremote://srv?transport=wsman&ssl=1&skipca=1&skipcn=1&configuration=JEA.Ops&credential=prompt")]
    [InlineData("psremote://bob@srv:5985?transport=wsman&auth=negotiate&opentimeout=10&idletimeout=7200&proxy=none")]
    [InlineData("psremote://srv?transport=wsman&session=7b0b4f3e-3c3a-4f0e-9a52-0c1a6c1f2e11")]
    public void Uri_RoundTrips(string uri)
    {
        var first = Parse(uri);
        var again = Parse(first.Uri!);
        Assert.Equal(first, again);
        Assert.Equal(first.Uri, again.Uri);
    }

    [Fact]
    public void ConnectionKey_NamesTransportUserHostPortAndEndpoint()
    {
        var c = Parse("psremote://bob@srv?transport=wsman&ssl=1&configuration=JEA.Ops");
        Assert.Equal("psremote:wsman:bob@srv:5986/JEA.Ops", c.ConnectionKey);
        Assert.Equal("srv", c.HostLabel);
        Assert.Equal("psremote", c.Kind);
        // The local daemon opens and owns the remote runspace: it rides the local bridge.
        Assert.True(c.ServedByLocalDaemon);
    }

    [Fact]
    public void ConnectionKey_IgnoresTheReattachTarget()
    {
        // Attaching to a disconnected session is the same channel to the same endpoint.
        Assert.Equal(Parse("psremote://srv?transport=wsman").ConnectionKey,
            Parse("psremote://srv?transport=wsman&session=7b0b4f3e-3c3a-4f0e-9a52-0c1a6c1f2e11").ConnectionKey);
    }

    [Theory]
    [InlineData("psremote://srv?auth=credssp", "CredSSP")]
    [InlineData("psremote://srv?auth=basic", "Basic")]
    [InlineData("psremote://srv?transport=telnet", "transport")]
    [InlineData("psremote://srv?colour=blue", "colour")]
    [InlineData("psremote://srv?ssl=1&ssl=0", "more than once")]
    [InlineData("psremote://srv?transport=ssh&credential=prompt", "SSH keys")]
    [InlineData("psremote://srv?transport=ssh&ssl=1", "wsman only")]
    [InlineData("psremote://srv?transport=ssh&configuration=JEA", "wsman only")]
    [InlineData("psremote://srv?transport=wsman&keyfile=k", "ssh only")]
    [InlineData("psremote://srv?transport=wsman&skipca=1", "ssl=1")]
    [InlineData("psremote://srv?credential=secret:bad-name", "secret name")]
    [InlineData("psremote://srv?opentimeout=0", "seconds")]
    [InlineData("psremote://srv?opentimeout=abc", "seconds")]
    [InlineData("psremote://srv?session=nope", "instance id")]
    [InlineData("psremote://srv?configuration=..%2Fx", "configuration")]
    [InlineData("psremote://", "needs a host")]
    public void Parse_Refuses_NamingWhy(string uri, string because)
    {
        var ex = Assert.Throws<ArgumentException>(() => TransportConfig.Parse(uri));
        Assert.Contains(because, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InsecureCertificateOptIns_AreExplicitAndReported()
    {
        var secure = Parse("psremote://srv?transport=wsman&ssl=1");
        Assert.False(secure.SkipCaCheck || secure.SkipCnCheck || secure.SkipRevocationCheck);
        Assert.False(secure.SkipsCertificateChecks);

        var insecure = Parse("psremote://srv?transport=wsman&ssl=1&skipca=1");
        Assert.True(insecure.SkipCaCheck);
        Assert.False(insecure.SkipCnCheck);
        Assert.True(insecure.SkipsCertificateChecks);
    }

    [Fact]
    public void Credential_IsOnlyASource_NeverAValue()
    {
        // There is no spelling that carries a password: the URI and a profile are safe to persist.
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse("psremote://srv?password=hunter2"));
        var c = Parse("psremote://srv?transport=wsman&credential=prompt");
        Assert.DoesNotContain("hunter2", c.Uri);
        Assert.Equal(PsRemoteCredentialKind.Prompt, c.Credential);
    }

    [Fact]
    public void Profile_MapsThroughTheSameParser()
    {
        var profile = new ConnectionProfile
        {
            Id = "p1",
            Name = "Jump box",
            TransportKind = "psremote",
            Hostname = "srv.corp.example",
            Port = 0,
            Username = "ops",
            AuthMethod = "transport=wsman&ssl=1&configuration=JEA.Ops&credential=secret:OPS_PW&opentimeout=20",
        };

        var config = Assert.IsType<PsRemoteTransportConfig>(TransportConfigProfileFactory.FromProfile(profile));
        Assert.Equal("srv.corp.example", config.Hostname);
        Assert.Null(config.Port);
        Assert.Equal(5986, config.EffectivePort);
        Assert.Equal("ops", config.Username);
        Assert.Equal("JEA.Ops", config.ConfigurationName);
        Assert.Equal("OPS_PW", config.CredentialSecret);
        Assert.Equal(20, config.OpenTimeoutSeconds);
        // The profile's URI is the config's own, and parses back to the same config.
        Assert.Equal(config, Parse(config.Uri!));
        Assert.Equal(config.QueryString(), Parse(config.Uri!).QueryString());
    }

    [Fact]
    public void Profile_WithCredSsp_IsRefused()
    {
        var profile = new ConnectionProfile
        {
            Id = "p2", Name = "x", TransportKind = "psremote", Hostname = "srv", Port = 0,
            AuthMethod = "transport=wsman&auth=credssp",
        };
        Assert.Throws<ArgumentException>(() => TransportConfigProfileFactory.FromProfile(profile));
    }

    [Fact]
    public void ProfileService_AcceptsAPsRemoteProfile_AndRefusesABadOne()
    {
        using var store = TempStore.Create();
        var service = new ConnectionProfileService(store);
        var saved = service.Create(new ConnectionProfile
        {
            Id = "", Name = "WinRM box", TransportKind = "psremote", Hostname = "srv", Port = 0,
            AuthMethod = "transport=wsman&ssl=1",
        });
        Assert.Equal("psremote", saved.TransportKind);

        Assert.Throws<ArgumentException>(() => service.Create(new ConnectionProfile
        {
            Id = "", Name = "Bad", TransportKind = "psremote", Hostname = "srv", Port = 0,
            AuthMethod = "transport=wsman&auth=credssp",
        }));
    }
}
