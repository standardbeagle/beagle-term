using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BeagleTerm.Utilities;

/// <summary>
/// The Windows half of <see cref="PrivateDirectory"/>. An AF_UNIX socket file takes its ACL from its directory and a
/// connect needs write access to it, so the directory's ACL is what keeps another user out of the daemon. A plain
/// <c>CreateDirectory</c> inherits whatever the parent grants.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsOwnerOnly
{
    private const InheritanceFlags ToChildren = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>How <see cref="Ensure"/> left a directory.</summary>
    internal enum State
    {
        /// <summary>One grant, this user's.</summary>
        Private,
        /// <summary>A link, or another account's: not to be used, and not changed.</summary>
        Refused,
        /// <summary>This user's, but its ACL could not be set (a volume without ACLs, a share that withholds the right).</summary>
        Unprotected,
    }

    /// <summary><see cref="Ensure"/>, true only for a directory that is now private.</summary>
    internal static bool TryEnsure(string path) => Ensure(path).State == State.Private;

    /// <summary>
    /// Creates <paramref name="path"/> or adopts the one there, leaving it owned by this user with one grant: full control
    /// for this user, inherited by what is made inside, nothing inherited from above. A link or junction is refused, and
    /// so is a directory another account owns (<see cref="IsTrustedOwner"/>), unless only this user could have put it
    /// there: a profile moved from another machine or domain keeps its old owner, and that one is taken over.
    /// </summary>
    internal static (State State, string? Why) Ensure(string path)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var me = identity.User!;
            var info = new DirectoryInfo(path);
            if (IsLink(info)) return (State.Refused, "it is a link");
            if (!info.Exists) info.Create(OwnerOnly(me));

            info = new DirectoryInfo(path);
            if (IsLink(info)) return (State.Refused, "it is a link");
            if (!info.Exists) return (State.Unprotected, "it could not be created");
            var acl = info.GetAccessControl();
            var owner = acl.GetOwner(typeof(SecurityIdentifier));
            if (IsExact(acl, me) && me.Equals(owner)) return (State.Private, null);
            if (!IsTrustedOwner(owner, me) && !OnlyThisUserWritesIn(info.Parent, me))
                return (State.Refused, $"it is owned by another account ({owner})");
            try { info.SetAccessControl(OwnerOnly(me)); }
            catch (Exception ex) when (IsRefusal(ex) && IsTrustedOwner(owner, me))
            {
                info.SetAccessControl(OwnerOnly(me, withOwner: false)); // may set the grant, not the owner
            }

            // Read again: what was changed must be what is there now, and still this user's.
            info = new DirectoryInfo(path);
            if (IsLink(info)) return (State.Refused, "it is a link");
            acl = info.GetAccessControl();
            if (!IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me)) return (State.Refused, "it is owned by another account");
            return IsExact(acl, me) ? (State.Private, null) : (State.Unprotected, "this volume keeps no permissions");
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return (State.Unprotected, ex.Message);
        }
    }

    private static bool IsRefusal(Exception ex) => ex is UnauthorizedAccessException or IOException or InvalidOperationException
        or NotSupportedException;

    /// <summary>
    /// A directory the user chose (<c>runtime=</c>): created owner-only when absent, otherwise checked, never changed.
    /// <see cref="UserChosenCheck.Refusal"/> only when another account owns it, the one thing that lets someone else
    /// decide who may replace the socket. Grants that let other accounts write in it are a
    /// <see cref="UserChosenCheck.Warning"/>, not a refusal: almost every folder outside the profile inherits one
    /// (<c>Authenticated Users: Modify</c> on a second drive, <c>Users: CreateDirectories</c> under <c>C:\</c>), so
    /// refusing would make the setting unusable on Windows, and the user chose the folder. The daemon still refuses a
    /// client proven to be another user (<see cref="LocalDaemonProof.WhyRefuseClient(System.Net.Sockets.Socket, Func{bool})"/>),
    /// and every directory BeagleTerm makes beneath the root is owner-only (<see cref="TryEnsure"/>).
    /// </summary>
    internal static UserChosenCheck CheckUserChosen(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var me = identity.User!;
        if (!Directory.Exists(path))
            return TryEnsure(path) ? default : new UserChosenCheck($"{path} could not be created owner-only", null);
        var acl = new DirectoryInfo(path).GetAccessControl();
        if (!IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me))
            return new UserChosenCheck($"{path} is owned by another account", null);
        var aces = Aces(acl);
        return (RuntimeRootAcl.OtherWriter(aces, me.Value) ?? RuntimeRootAcl.OtherOnTheSocket(aces, me.Value)) is { } sid
            ? new UserChosenCheck(null, $"{path} lets {Name(new SecurityIdentifier(sid))} write in it")
            : default;
    }

    /// <summary>
    /// Whether an account other than this user may reach a socket made in <paramref name="directory"/>, or replace it.
    /// Unreadable counts as yes.
    /// </summary>
    internal static bool OthersReachASocketIn(string directory)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var aces = Aces(new DirectoryInfo(directory).GetAccessControl());
            return RuntimeRootAcl.OtherWriter(aces, identity.User!.Value) is not null
                || RuntimeRootAcl.OtherOnTheSocket(aces, identity.User!.Value) is not null;
        }
        catch (Exception ex) when (IsRefusal(ex)) { return true; }
    }

    private static List<RuntimeRootAcl.Ace> Aces(DirectorySecurity acl) =>
        [.. acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => new RuntimeRootAcl.Ace(r.IdentityReference.Value, r.AccessControlType == AccessControlType.Allow,
                r.FileSystemRights, r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly), r.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit)))];

    private static bool OnlyThisUserWritesIn(DirectoryInfo? parent, SecurityIdentifier me)
    {
        if (parent is null || IsLink(parent)) return false;
        var acl = parent.GetAccessControl();
        return IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me) && RuntimeRootAcl.OtherWriter(Aces(acl), me.Value) is null;
    }

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// This user, or an account that can open anything anyway: an elevated process's default owner is
    /// Administrators, so a directory BeagleTerm made while elevated is owned by it, and that is no stranger.
    /// </summary>
    internal static bool IsTrustedOwner(IdentityReference? owner, SecurityIdentifier me) =>
        owner is not null && (owner.Equals(me) || owner.Equals(Admins) || owner.Equals(LocalSystem));

    /// <summary>One grant, this user's, inherited by children; nothing from above.</summary>
    private static DirectorySecurity OwnerOnly(SecurityIdentifier me, bool withOwner = true)
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, ToChildren, PropagationFlags.None, AccessControlType.Allow));
        // An elevated run's directories belong to Administrators otherwise, and the same user's ordinary window then
        // reads them as somebody else's.
        if (withOwner) acl.SetOwner(me);
        return acl;
    }

    /// <summary>Whether the ACL is <see cref="OwnerOnly"/>'s: the grant itself, not merely nobody else's name.</summary>
    private static bool IsExact(DirectorySecurity acl, SecurityIdentifier me)
    {
        if (!acl.AreAccessRulesProtected) return false;
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        return rules.Count == 1 && rules[0] is var r && me.Equals(r.IdentityReference) && r.AccessControlType == AccessControlType.Allow
            && r.FileSystemRights == FileSystemRights.FullControl && r.InheritanceFlags == ToChildren && r.PropagationFlags == PropagationFlags.None;
    }

    /// <summary>
    /// A symbolic link or a junction: what leads somewhere else. Other reparse points (a OneDrive folder, a container's
    /// layer) are the folder itself.
    /// </summary>
    private static bool IsLink(DirectoryInfo info) => info.Exists && info.LinkTarget is not null;

    /// <summary>
    /// A well-known group's name; any other account by its SID. A domain account's name is asked of the domain, and a
    /// machine away from it waits, in the daemon's start.
    /// </summary>
    internal static string Name(SecurityIdentifier sid)
    {
        if (sid.AccountDomainSid is not null) return sid.Value;
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (SystemException) { return sid.Value; }
    }
}

/// <summary>What <see cref="WindowsOwnerOnly.CheckUserChosen"/> found: a reason to refuse, or one to warn, or neither.</summary>
internal readonly record struct UserChosenCheck(string? Refusal, string? Warning);

/// <summary>
/// Which grant on a user-chosen runtime root lets another account write in it. Plain data (SID strings), so the rule
/// is tested on every platform; <see cref="WindowsOwnerOnly"/> reads the ACL into it.
/// </summary>
internal static class RuntimeRootAcl
{
    /// <summary>One access rule: who, allow or deny, which rights, whether it applies only to what is made inside, and whether to files made there.</summary>
    internal readonly record struct Ace(string Sid, bool Allow, FileSystemRights Rights, bool InheritOnly, bool ToFiles = false);

    internal const string LocalSystemSid = "S-1-5-18";
    internal const string AdministratorsSid = "S-1-5-32-544";

    private const FileSystemRights Writes = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership;

    /// <summary>
    /// The SID of the first account other than <paramref name="mySid"/> that may write in the directory itself, or null.
    /// An inherit-only rule (<c>CREATOR OWNER</c>, and the like) grants nothing on the directory, so it is skipped;
    /// SYSTEM and Administrators can write anywhere anyway, so they are not "anyone else".
    /// </summary>
    internal static string? OtherWriter(IEnumerable<Ace> aces, string mySid)
    {
        foreach (var a in aces)
        {
            if (!a.Allow || a.InheritOnly || (a.Rights & Writes) == 0) continue;
            if (a.Sid == mySid || a.Sid == LocalSystemSid || a.Sid == AdministratorsSid) continue;
            return a.Sid;
        }
        return null;
    }

    /// <summary>
    /// The SID of the first account other than <paramref name="mySid"/> that a socket made in the directory lets connect, or
    /// null. The socket takes its ACL from the grants that files inherit, those that say nothing of the folder itself
    /// included; connecting needs write access to it. <c>CREATOR OWNER</c> stands for whoever makes it: this user.
    /// </summary>
    internal static string? OtherOnTheSocket(IEnumerable<Ace> aces, string mySid)
    {
        foreach (var a in aces)
        {
            if (!a.Allow || !a.ToFiles || (a.Rights & Writes) == 0) continue;
            if (a.Sid == mySid || a.Sid == LocalSystemSid || a.Sid == AdministratorsSid || a.Sid is "S-1-3-0" or "S-1-3-4") continue;
            return a.Sid;
        }
        return null;
    }
}
