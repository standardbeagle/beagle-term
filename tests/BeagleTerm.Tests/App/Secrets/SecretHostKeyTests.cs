using BeagleTerm.App.Secrets;
using Xunit;

namespace BeagleTerm.Tests.App.Secrets;

/// <summary>
/// A <c>host:</c> scope must name the connection key exactly, or it lends to nothing and says
/// nothing. The key is answered by the same parse the connect uses, so an SSH config alias, its
/// port and its user land in the key the connection is reported under — none of which the page's
/// own derivation could see.
/// </summary>
public sealed class SecretHostKeyTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("secret-host-key");
    private string _sshConfig => _dir.File("ssh.config");

    public SecretHostKeyTests()
    {
        File.WriteAllText(_sshConfig, """
            Host buildhost3
                HostName buildhost3.lan
                User beagle
                Port 2202

            Host nouser
                HostName nouser.lan
            """);
    }

    public void Dispose() => _dir.Dispose();

    private SecretHostKey.Answer Resolve(string input) => SecretHostKey.Resolve(input, _sshConfig);

    [Theory]
    [InlineData("beagle@box:22", "beagle@box:22")]
    [InlineData("beagle@box", "beagle@box:22")]
    [InlineData("ssh://beagle@box:2222", "beagle@box:2222")]
    [InlineData("workspace://beagle@box:2222", "beagle@box:2222")]
    [InlineData("  beagle@box  ", "beagle@box:22")]
    [InlineData("wsl:Ubuntu-24.04", "Ubuntu-24.04")]
    [InlineData("wsl://Ubuntu", "Ubuntu")]
    [InlineData("wsl://", "default")]
    public void TypedForms_ResolveToTheConnectionKey(string input, string key)
    {
        var answer = Resolve(input);
        Assert.Null(answer.Error);
        Assert.Equal(key, answer.ConnectionKey);
    }

    [Fact]
    public void AnSshAlias_TakesItsConfiguredUserAndPort_UnderTheAlias()
    {
        // The page keyed this "buildhost3" (a WSL distro); the connection is reported as beagle@buildhost3:2202.
        var answer = Resolve("buildhost3");
        Assert.Equal("beagle@buildhost3:2202", answer.ConnectionKey);
        Assert.Contains("SSH host alias", answer.Note);

        Assert.Equal("beagle@buildhost3:2202", Resolve("ssh://buildhost3").ConnectionKey);
    }

    [Fact]
    public void AUserlessHost_TakesTheAccountTheConnectFillsIn()
        => Assert.Equal($"{Environment.UserName}@box:22", Resolve("box:22").ConnectionKey);

    [Fact]
    public void ABareNameNoAliasDefines_IsAWslDistro_AndSaysSo()
    {
        var answer = Resolve("Ubuntu");
        Assert.Equal("Ubuntu", answer.ConnectionKey);
        Assert.Contains("WSL distro", answer.Note);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("beagle@")]
    [InlineData("@host")]
    [InlineData("beagle@host:99999")]
    [InlineData("wsl:has space")]
    [InlineData("user@host/path")]
    public void Malformed_IsRefused(string input)
    {
        var answer = Resolve(input);
        Assert.NotNull(answer.Error);
        Assert.Null(answer.ConnectionKey);
    }
}
