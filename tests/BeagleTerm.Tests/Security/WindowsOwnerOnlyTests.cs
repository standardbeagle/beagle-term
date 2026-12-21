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

    // ---- the daemon's peer rule: one rule, LocalDaemonProof's, on both ends ----

    [Fact]
    public void APeerProvenToBeAnotherUser_IsRefused()
    {
        var why = LocalDaemonProof.WhyRefuseClient(new LocalDaemonProof.Peer(4242, SameUser: false));

        Assert.NotNull(why);
        Assert.Contains("4242", why);
        Assert.Contains("another user", why);
    }

    /// <summary>
    /// The kernel could not say who connected (no SIO_AF_UNIX_GETPEERPID; an elevated client's token closed to a
    /// non-elevated daemon, or the reverse). That is an ordinary Windows case, so it is let through, as the client's
    /// own check (WhyNotSamePeer) lets an unknown daemon through; refusing it failed every local session.
    /// </summary>
    [Fact]
    public void APeerWhoseUserIsUnknown_IsAllowed()
    {
        Assert.Null(LocalDaemonProof.WhyRefuseClient((LocalDaemonProof.Peer?)null));
    }

    [Fact]
    public void APeerOfThisUser_IsAllowed()
    {
        Assert.Null(LocalDaemonProof.WhyRefuseClient(new LocalDaemonProof.Peer(4242, SameUser: true)));
    }

    /// <summary>A real connection from this process is this user's on every platform, by the same PeerOf the client uses.</summary>
    [SkippableFact]
    public async Task AConnectionFromThisProcess_IsAccepted()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "p.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { listener.Bind(new UnixDomainSocketEndPoint(path)); }
        catch (SocketException ex) { Skip.If(true, $"AF_UNIX unavailable: {ex.SocketErrorCode}"); }
        listener.Listen(1);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var accept = listener.AcceptAsync();
        await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
        using var peer = await accept.WaitAsync(TestTimeouts.Hang);

        Assert.Null(LocalDaemonProof.WhyRefuseClient(peer));
        if (LocalDaemonProof.PeerOf(peer) is { } p) Assert.True(p.SameUser, $"pid {p.Pid}");
    }

    // ---- a user-chosen runtime root: which grants count ----

    private const string Me = "S-1-5-21-1-2-3-1001";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string Users = "S-1-5-32-545";
    private const string CreatorOwner = "S-1-3-0";

    /// <summary>CREATOR OWNER on C:\ and its subfolders is inherit-only: it grants nothing on the folder itself.</summary>
    [Fact]
    public void AnInheritOnlyGrant_IsNotAWriterOfTheDirectory()
    {
        var aces = new[]
        {
            new RuntimeRootAcl.Ace(Me, true, FileSystemRights.FullControl, InheritOnly: false),
            new RuntimeRootAcl.Ace(CreatorOwner, true, FileSystemRights.FullControl, InheritOnly: true),
            new RuntimeRootAcl.Ace(Users, true, FileSystemRights.Modify, InheritOnly: true),
            new RuntimeRootAcl.Ace(RuntimeRootAcl.LocalSystemSid, true, FileSystemRights.FullControl, InheritOnly: false),
            new RuntimeRootAcl.Ace(RuntimeRootAcl.AdministratorsSid, true, FileSystemRights.FullControl, InheritOnly: false),
            new RuntimeRootAcl.Ace(Users, true, FileSystemRights.ReadAndExecute, InheritOnly: false),
            new RuntimeRootAcl.Ace(AuthenticatedUsers, false, FileSystemRights.Modify, InheritOnly: false),
        };

        Assert.Null(RuntimeRootAcl.OtherWriter(aces, Me));
    }

    /// <summary>A second drive's root grants Authenticated Users Modify; a folder under C:\ inherits Users AppendData.</summary>
    [Theory]
    [InlineData(AuthenticatedUsers, FileSystemRights.Modify)]
    [InlineData(Users, FileSystemRights.AppendData)]
    public void AGrantOnTheDirectoryItself_NamesTheOtherWriter(string sid, FileSystemRights rights)
    {
        var aces = new[]
        {
            new RuntimeRootAcl.Ace(Me, true, FileSystemRights.FullControl, InheritOnly: false),
            new RuntimeRootAcl.Ace(sid, true, rights, InheritOnly: false),
        };

        Assert.Equal(sid, RuntimeRootAcl.OtherWriter(aces, Me));
    }

    /// <summary>
    /// A runtime folder the user chose that inherits what an ordinary folder outside the profile inherits: the daemon
    /// starts in it (a warning, not a refusal), and the folder's ACL is left exactly as the user had it.
    /// </summary>
    [SkippableFact]
    public void AUserChosenRootWithInheritedGrants_IsUsedWithAWarning_AndLeftAsItIs()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows ACLs");
        Directory.CreateDirectory(_root);
        GrantOnParent(_root);
        var dir = Path.Combine(_root, "chosen");
        Directory.CreateDirectory(dir); // plain: inherits the parent's grants, as a user's folder does
        var before = new DirectoryInfo(dir).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var check = WindowsOwnerOnly.CheckUserChosen(dir);
        PrivateDirectory.EnsureUserChosen(dir); // does not throw

        Assert.Null(check.Refusal);
        Assert.NotNull(check.Warning);
        Assert.Contains("write in it", check.Warning);
        Assert.Equal(before, new DirectoryInfo(dir).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    /// <summary>Only inherit-only grants to others (CREATOR OWNER): nothing to warn about, nothing refused.</summary>
    [SkippableFact]
    public void AUserChosenRootWithOnlyInheritOnlyGrants_IsQuiet()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows ACLs");
        var dir = Path.Combine(_root, "quiet");
        Assert.True(PrivateDirectory.TryEnsure(dir));
        AddRule(dir, new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null), FileSystemRights.FullControl,
            PropagationFlags.InheritOnly);

        var check = WindowsOwnerOnly.CheckUserChosen(dir);

        Assert.Null(check.Refusal);
        Assert.Null(check.Warning);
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

    [SupportedOSPlatform("windows")]
    private static void GrantOnParent(string dir) =>
        AddRule(dir, new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Modify, PropagationFlags.None);

    [SupportedOSPlatform("windows")]
    private static void AddRule(string dir, SecurityIdentifier who, FileSystemRights rights, PropagationFlags propagation)
    {
        var info = new DirectoryInfo(dir);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(who, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            propagation, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }
}
