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
    /// A directory the user chose: created owner-only when absent, otherwise checked, never changed. Null when this
    /// user owns it and no one else may write in it (SYSTEM and Administrators, who can anyway, are not "anyone
    /// else"); otherwise the reason.
    /// </summary>
    internal static string? CheckUserChosen(string path)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        if (!Directory.Exists(path)) return TryEnsure(path) ? null : $"{path} could not be created owner-only";
        var acl = new DirectoryInfo(path).GetAccessControl();
        if (!IsTrustedOwner(acl.GetOwner(typeof(SecurityIdentifier)), me)) return $"{path} is owned by another account";
        const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData
            | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & writes) == 0) continue;
            var who = (SecurityIdentifier)r.IdentityReference;
            if (who.Equals(me) || who.Equals(LocalSystem) || who.Equals(Admins)) continue;
            return $"{path} lets {Name(who)} write in it";
        }
        return null;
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

    private static string Name(SecurityIdentifier sid)
    {
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { return sid.Value; }
    }
}
