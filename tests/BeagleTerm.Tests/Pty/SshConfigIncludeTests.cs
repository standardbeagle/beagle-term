using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// <c>Include</c> is textual in OpenSSH. A ProxyJump supplied through one is part of the alias's
/// route; reading only the main file sent the connect straight to the target.
/// </summary>
public class SshConfigIncludeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-ssh-include-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void AProxyJumpInsideAnIncludeInsideAHostBlockBelongsToThatAlias()
    {
        var route = Write("route.conf", "ProxyJump audit-jump\n");
        var main = Write("config", $"""
            Host audit-target
              HostName 127.0.0.1
              Port 2222
              Include "{route}"
            Host audit-jump
              HostName 127.0.0.1
              Port 2223
            """);

        var target = SshConfigReader.Resolve("audit-target", main);

        Assert.NotNull(target);
        Assert.Equal("audit-jump", target.ProxyJump);
        Assert.Null(SshConfigReader.Resolve("audit-jump", main)!.ProxyJump);
    }

    [Fact]
    public void ARelativeIncludeAndAGlobAreReadFromTheConfigDirectory_InLexicalOrder()
    {
        Write("b.conf", "Host box\n  User second\n");
        Write("a.conf", "Host box\n  User first\n  ProxyJump bastion\n");
        var main = Write("config", "Include *.conf\n");

        var box = SshConfigReader.Resolve("box", main);

        Assert.NotNull(box);
        Assert.Equal("first", box.User);
        Assert.Equal("bastion", box.ProxyJump);
    }

    [Fact]
    public void AMissingIncludeIsSkipped_AndARecursiveOneStops()
    {
        var loop = Path.Combine(_dir, "loop.conf");
        File.WriteAllText(loop, $"Include \"{loop}\"\nHost looped\n  HostName loop.example\n");
        var main = Write("config", $"Include missing.conf\nInclude \"{loop}\"\n");

        Assert.Equal("loop.example", SshConfigReader.Resolve("looped", main)!.HostName);
    }

    [Fact]
    public void ARequestThatNamesAPolicyIsNotServedByAConnectionMadeUnderAnother()
    {
        WorkspaceTransportConfig Make(SshAuthMethod method, params string[] keys) => new()
        {
            Hostname = "h", Username = "u", AuthMethod = method,
            IdentityFiles = keys.Length == 0 ? null : keys,
        };

        var keyFile = Make(SshAuthMethod.KeyFile, "k1");

        Assert.NotNull(WorkspaceConnectionManager.AuthPolicyConflict(keyFile, Make(SshAuthMethod.Password)));
        Assert.NotNull(WorkspaceConnectionManager.AuthPolicyConflict(keyFile, Make(SshAuthMethod.KeyFile, "k2")));
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(keyFile, Make(SshAuthMethod.KeyFile, "K1")));
        // A bare URI states no policy and joins what is open.
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(keyFile, Make(SshAuthMethod.Agent)));
    }
}
