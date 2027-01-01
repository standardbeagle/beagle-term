using System.Management.Automation;

namespace BeagleTerm.PowerShell.Types;

/// <summary>
/// The rows a listing asks for (<c>sm.exec</c> and <c>sm.getChildren</c> with <c>rows: "listing"</c>): a FileInfo /
/// DirectoryInfo row without the members that repeat another or that no listing view shows. They are over half of a
/// full row's ~2 KB (every timestamp twice, the path four more times, stat bookkeeping), and on Windows most of its
/// time: VersionInfo, ResolvedTarget and Target each open the file. So they are left out BEFORE they are read
/// (<see cref="LeaveOut"/>), and the row says so (<see cref="ObjectData.Partial"/>); the info panel, which shows every
/// member, asks for them when it opens (<c>sm.grid.details</c>). What a listing reads stays: Name, FullName, Mode,
/// UnixMode, LinkType, LinkTarget, Attributes, Length, LastWriteTime, User, Group, every member a row action names,
/// and every member added to the object itself. A caller that does not ask gets whole rows.
/// </summary>
public static class ListingRows
{
    /// <summary>The <c>rows</c> value that asks for trimmed rows.</summary>
    public const string Listing = "listing";

    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "CreationTime", "CreationTimeUtc", "LastAccessTime", "LastAccessTimeUtc", "LastWriteTimeUtc",
        "ResolvedTarget", "Target", "Parent", "Directory", "DirectoryName", "Root",
        "UnixStat", "UnixFileMode", "VersionInfo", "ModeWithoutHardLink",
        "BaseName", "Extension", "Exists", "IsReadOnly",
    };

    /// <summary>The members a listing row leaves out; for tests and the design note.</summary>
    public static IReadOnlyCollection<string> DroppedMembers => Dropped;

    /// <summary>
    /// Takes the members a listing row leaves out of <paramref name="members"/>, which nobody has read yet. True when it
    /// took any. A member added to this object (<c>Add-Member</c>) stays, whatever its name: the user put it there.
    /// </summary>
    internal static bool LeaveOut(List<PSPropertyInfo> members, IReadOnlyList<ObjectAction> actions) =>
        members.RemoveAll(m => Dropped.Contains(m.Name) && !AddedByTheUser(m) && !ActionsName(actions, m.Name)) > 0;

    /// <summary>PowerShell also calls the .NET object's own properties instance members, and its file provider adds
    /// <c>UnixStat</c> to each item as a note.</summary>
    private static bool AddedByTheUser(PSPropertyInfo m) =>
        m.IsInstance && m.MemberType != PSMemberTypes.Property && m.Name != "UnixStat";

    /// <summary>
    /// A trimmed copy of each file-system row; other rows as they are. Idempotent, so the daemon can apply it to a
    /// host's answer whether or not that host already did.
    /// </summary>
    public static List<ObjectData> Trim(List<ObjectData> rows)
    {
        for (var i = 0; i < rows.Count; i++) rows[i] = Trim(rows[i]);
        return rows;
    }

    public static ObjectData Trim(ObjectData row)
    {
        if (row.Partial == true || row.Kind is not (ObjectKind.FileInfo or ObjectKind.DirectoryInfo)) return row;
        var kept = new Dictionary<string, object?>(row.Properties.Count);
        foreach (var (name, value) in row.Properties)
            if (!Dropped.Contains(name) || ActionsName(row.Actions, name)) kept[name] = value;
        return kept.Count == row.Properties.Count ? row : row with { Properties = kept, Partial = true };
    }

    /// <summary>A member a row action reads (<c>{FullName}</c>, <c>Arguments = ["FullName"]</c>) is never dropped.</summary>
    private static bool ActionsName(IReadOnlyList<ObjectAction>? actions, string name)
    {
        if (actions is null) return false;
        foreach (var a in actions)
        {
            if (a.Value is { } v && v.Contains("{" + name + "}", StringComparison.Ordinal)) return true;
            if (a.Arguments is { } args && args.Contains(name)) return true;
        }
        return false;
    }
}
