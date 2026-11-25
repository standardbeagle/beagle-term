using System.Management.Automation;
using BeagleTerm.PowerShell.Api;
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

        if (kind != ObjectKind.ApiResponse)
            return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues);

        // A response is ONE object whose widget reads its structure. The cell conversion sent the
        // header dictionary as at most ten "[key, value]" strings, and the request and timing
        // records as their ToString() text — on which the widget's request line threw.
        var data = BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues,
            structuredPayload: true);
        ShapeResponsePayload(psObject, data.Properties);
        return data;
    }

    /// <summary>
    /// The request and timing are .NET records, which the structured conversion still renders as
    /// text (it walks PSCustomObjects, dictionaries and lists). The widget reads them as objects,
    /// and reads timing in MILLISECONDS — a TimeSpan's text is not a number it can draw.
    /// </summary>
    private static void ShapeResponsePayload(PSObject psObject, Dictionary<string, object?> props)
    {
        if (Unwrap(psObject.Properties["Timing"]?.Value) is ApiTimingInfo t)
        {
            props["Timing"] = new Dictionary<string, object?>
            {
                ["Total"] = t.Total.TotalMilliseconds,
                ["ServerProcessing"] = t.ServerProcessing.TotalMilliseconds,
                ["ContentDownload"] = t.ContentDownload.TotalMilliseconds,
            };
        }
        if (Unwrap(psObject.Properties["Request"]?.Value) is ApiRequest r)
        {
            props["Request"] = new Dictionary<string, object?>
            {
                ["Method"] = r.Method,
                ["Uri"] = r.Uri,
                ["Headers"] = r.Headers.ToDictionary(h => h.Key, h => (object?)h.Value),
                ["Body"] = r.Body,
                ["ContentType"] = r.ContentType,
            };
        }
    }

    private static object? Unwrap(object? value) => value is PSObject ps ? ps.BaseObject : value;

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleApiSession"))
            return (ObjectKind.ApiSession, null);
        if (psObject.TypeNames.Contains("BeagleApiResponse"))
            return (ObjectKind.ApiResponse, "apiResponse");
        if (psObject.TypeNames.Contains("BeagleApiHistory"))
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
