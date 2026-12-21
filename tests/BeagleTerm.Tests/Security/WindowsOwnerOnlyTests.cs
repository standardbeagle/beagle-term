using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Security;

/// <summary>
/// On Windows the daemon's socket directory is what keeps other users out: an AF_UNIX socket file takes its ACL
/// from it, and connecting needs write access to the file. The directory used to be a plain CreateDirectory, which
/// inherits whatever its parent grants, and the daemon accepted any peer. These run on the Windows CI leg.
/// </summary>
public class WindowsOwnerOnlyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "btoo-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public void TheSocketDirectory_IsMadeOwnerOnly_WithNoInheritedGrants()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows ACLs");
        var dir = Path.Combine(_root, "sock");

        Assert.True(PrivateDirectory.TryEnsure(dir));

        AssertOwnerOnly(dir);
    }

    [SkippableFact]
    public void AnExistingDirectoryThatGrantsOthers_IsNarrowedToTheOwner()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows ACLs");
        var dir = Path.Combine(_root, "wide");
        Directory.CreateDirectory(dir);
        GrantEveryone(dir);

        Assert.True(PrivateDirectory.TryEnsure(dir));

        AssertOwnerOnly(dir);
    }

    [SkippableFact]
    public void ADirectoryLink_IsRefused_NotFollowed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows ACLs");
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(_root, "link");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (IOException) { Skip.If(true, "this account cannot make symbolic links"); }
        catch (UnauthorizedAccessException) { Skip.If(true, "this account cannot make symbolic links"); }

        Assert.False(PrivateDirectory.TryEnsure(link));
    }

    /// <summary>A peer on a socket is this user's own process: the check that refuses any other user's.</summary>
    [SkippableFact]
    public async Task APeerOfThisUser_IsAccepted_ByItsToken()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows AF_UNIX peer pid");
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "p.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var accept = listener.AcceptAsync();
        await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
        using var peer = await accept.WaitAsync(TestTimeouts.Hang);

        Assert.True(PeerIdentity.IsThisUser(peer, out var why), why);
        Assert.Null(why);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOwnerOnly(string dir)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var acl = new DirectoryInfo(dir).GetAccessControl();
        // This user, or Administrators when the test runs elevated (its default owner).
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        Assert.True(me.Equals(owner) || new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Equals(owner),
            $"owner {owner}");
        Assert.True(acl.AreAccessRulesProtected, "inherited grants are cut");
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.Equal(me, r.IdentityReference));
    }

    [SupportedOSPlatform("windows")]
    private static void GrantEveryone(string dir)
    {
        var info = new DirectoryInfo(dir);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }
}
