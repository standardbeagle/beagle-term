using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class GitObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject, kind.Value);
        var (columns, columnValues) = GetTableColumns(psObject, kind.Value);
        var actions = GetActions(kind.Value);

        // The five panel kinds carry nested data (a graph's nodes, a blame's lines, a status's files),
        // which the table conversion flattens to strings.
        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues, actions: actions,
            structuredPayload: widget != null);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleGitCommit"))
            return (ObjectKind.GitCommit, null);
        if (psObject.TypeNames.Contains("BeagleGitBranch"))
            return (ObjectKind.GitBranch, null);
        if (psObject.TypeNames.Contains("BeagleGitRemote"))
            return (ObjectKind.GitRemote, null);
        if (psObject.TypeNames.Contains("BeagleGitStatus"))
            return (ObjectKind.GitStatus, "gitStatus");
        if (psObject.TypeNames.Contains("BeagleGitDiff"))
            return (ObjectKind.GitDiff, null);
        if (psObject.TypeNames.Contains("BeagleGitStash"))
            return (ObjectKind.GitStash, null);
        if (psObject.TypeNames.Contains("BeagleGitReflog"))
            return (ObjectKind.GitReflog, null);
        if (psObject.TypeNames.Contains("BeagleGitBlame"))
            return (ObjectKind.GitBlame, "gitBlame");
        if (psObject.TypeNames.Contains("BeagleGitTag"))
            return (ObjectKind.GitTag, null);
        if (psObject.TypeNames.Contains("BeagleGitDag"))
            return (ObjectKind.GitDag, "gitDag");
        if (psObject.TypeNames.Contains("BeagleGitBisect"))
            return (ObjectKind.GitBisect, "gitBisect");
        if (psObject.TypeNames.Contains("BeagleGitConflict"))
            return (ObjectKind.GitConflict, "gitConflict");
        if (psObject.TypeNames.Contains("BeagleGitHistory"))
            return (ObjectKind.GitHistory, "gitHistory");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.GitCommit => GetPsProperty(psObject, "ShortHash") is string hash && hash.Length > 0
                ? $"{hash} {GetPsProperty(psObject, "Subject") ?? ""}"
                : "Commit",
            ObjectKind.GitBranch => GetPsProperty(psObject, "Name") ?? "Branch",
            ObjectKind.GitRemote => GetPsProperty(psObject, "Name") ?? "Remote",
            ObjectKind.GitStatus => $"Status: {GetPsProperty(psObject, "Branch") ?? "unknown"}",
            ObjectKind.GitDiff => GetPsProperty(psObject, "Path") ?? "Diff",
            ObjectKind.GitStash => GetPsProperty(psObject, "Message") ?? "Stash",
            ObjectKind.GitReflog => GetPsProperty(psObject, "Message") ?? "Reflog",
            ObjectKind.GitBlame => GetPsProperty(psObject, "Line") ?? "Blame",
            ObjectKind.GitTag => GetPsProperty(psObject, "Name") ?? "Tag",
            ObjectKind.GitDag => "Git DAG",
            ObjectKind.GitBisect => $"Bisect: {GetPsProperty(psObject, "Status") ?? "unknown"}",
            ObjectKind.GitConflict => $"Conflicts: {GetPsProperty(psObject, "ConflictCount") ?? "0"}",
            ObjectKind.GitHistory => $"Rebase preview: onto {GetPsProperty(psObject, "requestedOnto") ?? "unknown"}",
            _ => psObject.ToString() ?? "GitObject"
        };
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(
        PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.GitCommit => (
                [
                    new ColumnDef { Name = "ShortHash", Label = "Hash", Width = 8 },
                    new ColumnDef { Name = "Subject", Label = "Subject" },
                    new ColumnDef { Name = "Author", Label = "Author", Width = 20 },
                    new ColumnDef { Name = "AuthorDate", Label = "Date", Width = 20 }
                ],
                [
                    GetPsProperty(psObject, "ShortHash") ?? "",
                    GetPsProperty(psObject, "Subject") ?? "",
                    GetPsProperty(psObject, "Author") ?? "",
                    GetPsProperty(psObject, "AuthorDate") ?? ""
                ]
            ),
            ObjectKind.GitBranch => (
                [
                    new ColumnDef { Name = "Indicator", Label = " ", Width = 2 },
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "TrackingBranch", Label = "Tracking" },
                    new ColumnDef { Name = "Ahead", Label = "Ahead", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "Behind", Label = "Behind", Align = ColumnAlign.Right, Width = 6 }
                ],
                [
                    GetPsProperty(psObject, "IsCurrent") == "True" ? "*" : " ",
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "TrackingBranch") ?? "",
                    GetPsProperty(psObject, "Ahead") ?? "",
                    GetPsProperty(psObject, "Behind") ?? ""
                ]
            ),
            ObjectKind.GitRemote => (
                [
                    new ColumnDef { Name = "Name", Label = "Name", Width = 15 },
                    new ColumnDef { Name = "FetchUrl", Label = "Fetch URL" },
                    new ColumnDef { Name = "PushUrl", Label = "Push URL" }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "FetchUrl") ?? "",
                    GetPsProperty(psObject, "PushUrl") ?? ""
                ]
            ),
            ObjectKind.GitStatus => (
                [
                    new ColumnDef { Name = "Branch", Label = "Branch" },
                    new ColumnDef { Name = "TrackingBranch", Label = "Tracking" },
                    new ColumnDef { Name = "Ahead", Label = "Ahead", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "Behind", Label = "Behind", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "StagedCount", Label = "Staged", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "UnstagedCount", Label = "Unstaged", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "UntrackedCount", Label = "Untracked", Align = ColumnAlign.Right, Width = 9 }
                ],
                [
                    GetPsProperty(psObject, "Branch") ?? "",
                    GetPsProperty(psObject, "TrackingBranch") ?? "",
                    GetPsProperty(psObject, "Ahead") ?? "",
                    GetPsProperty(psObject, "Behind") ?? "",
                    GetPsProperty(psObject, "StagedCount") ?? "",
                    GetPsProperty(psObject, "UnstagedCount") ?? "",
                    GetPsProperty(psObject, "UntrackedCount") ?? ""
                ]
            ),
            ObjectKind.GitDiff => (
                [
                    new ColumnDef { Name = "Path", Label = "Path" },
                    new ColumnDef { Name = "Insertions", Label = "Insertions", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "Deletions", Label = "Deletions", Align = ColumnAlign.Right, Width = 8 }
                ],
                [
                    GetPsProperty(psObject, "Path") ?? "",
                    GetPsProperty(psObject, "Insertions") ?? "",
                    GetPsProperty(psObject, "Deletions") ?? ""
                ]
            ),
            ObjectKind.GitStash => (
                [
                    new ColumnDef { Name = "Index", Label = "Index", Align = ColumnAlign.Right, Width = 5 },
                    new ColumnDef { Name = "Message", Label = "Message" },
                    new ColumnDef { Name = "Branch", Label = "Branch", Width = 12 },
                    new ColumnDef { Name = "Date", Label = "Date", Width = 14 }
                ],
                [
                    GetPsProperty(psObject, "Index") ?? "",
                    GetPsProperty(psObject, "Message") ?? "",
                    GetPsProperty(psObject, "Branch") ?? "",
                    GetPsProperty(psObject, "Date") ?? ""
                ]
            ),
            ObjectKind.GitReflog => (
                [
                    new ColumnDef { Name = "Hash", Label = "Hash", Width = 8 },
                    new ColumnDef { Name = "Action", Label = "Action", Width = 10 },
                    new ColumnDef { Name = "Message", Label = "Message" },
                    new ColumnDef { Name = "Date", Label = "Date", Width = 14 }
                ],
                [
                    GetPsProperty(psObject, "Hash") ?? "",
                    GetPsProperty(psObject, "Action") ?? "",
                    GetPsProperty(psObject, "Message") ?? "",
                    GetPsProperty(psObject, "Date") ?? ""
                ]
            ),
            ObjectKind.GitTag => (
                [
                    new ColumnDef { Name = "Name", Label = "Name", Width = 15 },
                    new ColumnDef { Name = "Hash", Label = "Hash", Width = 8 },
                    new ColumnDef { Name = "Tagger", Label = "Tagger", Width = 12 },
                    new ColumnDef { Name = "Date", Label = "Date", Width = 14 },
                    new ColumnDef { Name = "IsAnnotated", Label = "Annotated", Align = ColumnAlign.Center, Width = 8 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Hash") ?? "",
                    GetPsProperty(psObject, "Tagger") ?? "",
                    GetPsProperty(psObject, "Date") ?? "",
                    GetPsProperty(psObject, "IsAnnotated") ?? ""
                ]
            ),
            ObjectKind.GitBisect => (
                [
                    new ColumnDef { Name = "Status", Label = "Status", Width = 12 },
                    new ColumnDef { Name = "Current", Label = "Current", Width = 10 },
                    new ColumnDef { Name = "StepsRemaining", Label = "Steps Left", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Good", Label = "Good", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "Bad", Label = "Bad", Width = 10 }
                ],
                [
                    GetPsProperty(psObject, "Status") ?? "",
                    GetPsProperty(psObject, "Current") ?? "",
                    GetPsProperty(psObject, "StepsRemaining") ?? "",
                    GetPsProperty(psObject, "Good") ?? "",
                    GetPsProperty(psObject, "Bad") ?? ""
                ]
            ),
            _ => ([], [])
        };
    }

    private static List<ObjectAction> GetActions(ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.GitCommit => [
                new() { Icon = "📋", Label = "Copy Hash", Title = "Copy commit hash",
                    ActionType = "copy", Value = "{Hash}" },
            ],
            ObjectKind.GitBranch => [
                new() { Icon = "↵", Label = "Switch", Title = "Switch to this branch",
                    ActionType = "execute", Value = "git checkout", Arguments = ["Name"] },
                new() { Icon = "✕", Label = "Delete", Title = "Delete this branch",
                    ActionType = "execute", Value = "git branch -d", Arguments = ["Name"] },
            ],
            ObjectKind.GitDiff => [
                new() { Icon = "📋", Label = "Copy Path", Title = "Copy file path",
                    ActionType = "copy", Value = "{Path}" },
            ],
            ObjectKind.GitTag => [
                new() { Icon = "📋", Label = "Copy", Title = "Copy tag name",
                    ActionType = "copy", Value = "{Name}" },
            ],
            _ => []
        };
    }
}
