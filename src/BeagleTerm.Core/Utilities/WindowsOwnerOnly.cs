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

    /// <summary>
    /// Creates <paramref name="path"/> or adopts the one there, leaving it with one grant: full control for this
    /// user, inherited by what is made inside, nothing inherited from above. False, and nothing changed, for a link
    /// or junction, or for a directory another user owns (<see cref="IsTrustedOwner"/>).
    /// </summary>
    internal static bool TryEnsure(string path)
    {
        try
        {
            var me = WindowsIdentity.GetCurrent().User!;
            var info = new DirectoryInfo(path);
            if (IsLink(info)) return false;
            if (!info.Exists)
            {
                var made = new DirectorySecurity();
                Narrow(made, me);
                info.Create(made);
            }

            info = new DirectoryInfo(path);
            if (!info.Exists || IsLink(info)) return false;
            var acl = info.GetAccessControl();
            if (!IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me)) return false;
            if (!IsOwnerOnly(acl, me))
            {
                Narrow(acl, me);
                info.SetAccessControl(acl);
            }
            return IsOwnerOnly(new DirectoryInfo(path).GetAccessControl(), me);
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// A directory the user chose (<c>runtime=</c>): created owner-only when absent, otherwise checked, never changed.
    /// <see cref="UserChosenCheck.Refusal"/> only when another account owns it, the one thing that lets someone else
    /// decide who may replace the socket. Grants that let other accounts write in it are a
    /// <see cref="UserChosenCheck.Warning"/>, not a refusal: almost every folder outside the profile inherits one
    /// (<c>Authenticated Users: Modify</c> on a second drive, <c>Users: CreateDirectories</c> under <c>C:\</c>), so
    /// refusing would make the setting unusable on Windows, and the user chose the folder. The daemon still refuses a
    /// client proven to be another user (<see cref="LocalDaemonProof.WhyRefuseClient(System.Net.Sockets.Socket)"/>),
    /// and every directory BeagleTerm makes beneath the root is owner-only (<see cref="TryEnsure"/>).
    /// </summary>
    internal static UserChosenCheck CheckUserChosen(string path)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        if (!Directory.Exists(path))
            return TryEnsure(path) ? default : new UserChosenCheck($"{path} could not be created owner-only", null);
        var acl = new DirectoryInfo(path).GetAccessControl();
        if (!IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me))
            return new UserChosenCheck($"{path} is owned by another account", null);
        var aces = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => new RuntimeRootAcl.Ace(r.IdentityReference.Value, r.AccessControlType == AccessControlType.Allow,
                r.FileSystemRights, r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)));
        return RuntimeRootAcl.OtherWriter(aces, me.Value) is { } sid
            ? new UserChosenCheck(null, $"{path} lets {Name(new SecurityIdentifier(sid))} write in it")
            : default;
    }

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// This user, or an account that can open anything anyway: an elevated process's default owner is
    /// Administrators, so a directory BeagleTerm made while elevated is owned by it, and that is no stranger.
    /// </summary>
    internal static bool IsTrustedOwner(IdentityReference? owner, SecurityIdentifier me) =>
        owner is not null && (owner.Equals(me) || owner.Equals(Admins) || owner.Equals(LocalSystem));

    /// <summary>One grant, this user's, inherited by children; nothing from above. The owner is left as it is.</summary>
    private static void Narrow(DirectorySecurity acl, SecurityIdentifier me)
    {
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule r in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            acl.RemoveAccessRuleSpecific(r);
        acl.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, ToChildren,
            PropagationFlags.None, AccessControlType.Allow));
    }

    private static bool IsOwnerOnly(DirectorySecurity acl, SecurityIdentifier me)
    {
        if (!acl.AreAccessRulesProtected) return false;
        var any = false;
        foreach (FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (!me.Equals(r.IdentityReference)) return false;
            any = true;
        }
        return any;
    }

    private static bool IsLink(DirectoryInfo info) =>
        info.Exists && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint));

    internal static string Name(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { return sid.Value; }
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
    /// <summary>One access rule: who, allow or deny, which rights, and whether it applies only to what is made inside.</summary>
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

    internal static string? OtherOnTheSocket(IEnumerable<Ace> aces, string mySid) => OtherWriter(aces, mySid);
}
