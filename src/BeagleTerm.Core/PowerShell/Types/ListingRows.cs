namespace BeagleTerm.PowerShell.Types;

/// <summary>
/// The rows a file tree asks for (<c>sm.getChildren {rows: "listing"}</c>): a FileInfo / DirectoryInfo row without
/// the members that repeat another or that no listing view reads. A full row is ~2 KB and these are over half of it:
/// every timestamp twice (local and UTC), the path four more times (ResolvedTarget, Parent, Directory, DirectoryName),
/// and stat bookkeeping (UnixStat, UnixFileMode, VersionInfo). What the file listing reads stays: Name, FullName,
/// Mode, UnixMode, LinkType, LinkTarget, Attributes, Length, LastWriteTime, User, Group, and every member a row
/// action names. The <c>Get-ChildItem</c> widget's own rows (<c>sm.object</c>) are never trimmed: its info panel
/// shows every member.
/// </summary>
public static class ListingRows
{
    /// <summary>The <c>rows</c> value that asks for trimmed rows.</summary>
    public const string Listing = "listing";

    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "CreationTime", "CreationTimeUtc", "LastAccessTime", "LastAccessTimeUtc", "LastWriteTimeUtc",
        "ResolvedTarget", "Parent", "Directory", "DirectoryName", "Root",
        "UnixStat", "UnixFileMode", "VersionInfo", "ModeWithoutHardLink",
        "BaseName", "Extension", "Exists", "IsReadOnly",
    };

    /// <summary>The members a listing row leaves out; for tests and the design note.</summary>
    public static IReadOnlyCollection<string> DroppedMembers => Dropped;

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
        if (row.Kind is not (ObjectKind.FileInfo or ObjectKind.DirectoryInfo)) return row;
        var kept = new Dictionary<string, object?>(row.Properties.Count);
        foreach (var (name, value) in row.Properties)
            if (!Dropped.Contains(name) || ActionsName(row, name)) kept[name] = value;
        return row with { Properties = kept };
    }

    /// <summary>A member a row action reads (<c>{FullName}</c>, <c>Arguments = ["FullName"]</c>) is never dropped.</summary>
    private static bool ActionsName(ObjectData row, string name)
    {
        if (row.Actions is not { Count: > 0 } actions) return false;
        foreach (var a in actions)
        {
            if (a.Value is { } v && v.Contains("{" + name + "}", StringComparison.Ordinal)) return true;
            if (a.Arguments is { } args && args.Contains(name)) return true;
        }
        return false;
    }
}
