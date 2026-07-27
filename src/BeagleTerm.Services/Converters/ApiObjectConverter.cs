using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class ApiObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject, kind.Value);
        var (columns, columnValues) = GetTableColumns(psObject, kind.Value);

        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleApiSession"))
            return (ObjectKind.ApiSession, null);
        if (psObject.TypeNames.Any(t => t == "BeagleApiResponse"))
            return (ObjectKind.ApiResponse, "apiResponse");
        if (psObject.TypeNames.Any(t => t == "BeagleApiHistory"))
            return (ObjectKind.ApiHistoryEntry, null);

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.ApiSession => $"Session: {GetPsProperty(psObject, "Name") ?? "unknown"} ({GetPsProperty(psObject, "BaseUrl") ?? ""})",
            ObjectKind.ApiResponse => $"{GetPsProperty(psObject, "Method") ?? "?"} {GetPsProperty(psObject, "Url") ?? ""} -> {GetPsProperty(psObject, "StatusCode") ?? "?"}",
            ObjectKind.ApiHistoryEntry => $"#{GetPsProperty(psObject, "Id") ?? "?"} {GetPsProperty(psObject, "Method") ?? "?"} {GetPsProperty(psObject, "Url") ?? ""} ({GetPsProperty(psObject, "StatusCode") ?? "?"})",
            _ => psObject.ToString() ?? "ApiObject"
        };
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(
        PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.ApiSession => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "BaseUrl", Label = "Base URL" },
                    new ColumnDef { Name = "Auth", Label = "Auth", Width = 10 },
                    new ColumnDef { Name = "Headers", Label = "Headers", Align = ColumnAlign.Right, Width = 8 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "BaseUrl") ?? "",
                    GetPsProperty(psObject, "Auth") ?? "",
                    GetPsProperty(psObject, "HeaderCount") ?? "0"
                ]
            ),
            ObjectKind.ApiResponse => (
                [
                    new ColumnDef { Name = "StatusCode", Label = "Status", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "Method", Label = "Method", Width = 7 },
                    new ColumnDef { Name = "Url", Label = "URL" },
                    new ColumnDef { Name = "ContentType", Label = "Content-Type", Width = 20 },
                    new ColumnDef { Name = "ContentLength", Label = "Length", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Duration", Label = "Duration", Align = ColumnAlign.Right, Width = 10 }
                ],
                [
                    GetPsProperty(psObject, "StatusCode") ?? "",
                    GetPsProperty(psObject, "Method") ?? "",
                    GetPsProperty(psObject, "Url") ?? "",
                    GetPsProperty(psObject, "ContentType") ?? "",
                    GetPsProperty(psObject, "ContentLength") ?? "",
                    GetPsProperty(psObject, "Duration") ?? ""
                ]
            ),
            ObjectKind.ApiHistoryEntry => (
                [
                    new ColumnDef { Name = "Id", Label = "Id", Align = ColumnAlign.Right, Width = 4 },
                    new ColumnDef { Name = "Timestamp", Label = "Timestamp", Width = 20 },
                    new ColumnDef { Name = "Method", Label = "Method", Width = 7 },
                    new ColumnDef { Name = "Url", Label = "URL" },
                    new ColumnDef { Name = "StatusCode", Label = "Status", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "Duration", Label = "Duration", Align = ColumnAlign.Right, Width = 10 }
                ],
                [
                    GetPsProperty(psObject, "Id") ?? "",
                    GetPsProperty(psObject, "Timestamp") ?? "",
                    GetPsProperty(psObject, "Method") ?? "",
                    GetPsProperty(psObject, "Url") ?? "",
                    GetPsProperty(psObject, "StatusCode") ?? "",
                    GetPsProperty(psObject, "Duration") ?? ""
                ]
            ),
            _ => ([], [])
        };
    }
}
