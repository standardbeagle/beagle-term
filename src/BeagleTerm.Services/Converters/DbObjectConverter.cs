using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class DbObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject, kind.Value);
        var (columns, columnValues) = GetTableColumns(psObject, kind.Value);

        // A query result is ONE object whose widget reads its structure: Columns are objects and Rows
        // are dictionaries. The cell conversion sent at most ten of each, as "@{Name=...}" text and
        // "System.Collections.DictionaryEntry" strings. Sessions and tables are plain rows.
        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues,
            structuredPayload: kind == ObjectKind.DbQueryResult);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleDbSession"))
            return (ObjectKind.DbSession, null);
        if (psObject.TypeNames.Contains("BeagleDbQueryResult"))
            return (ObjectKind.DbQueryResult, "dbResultGrid");
        if (psObject.TypeNames.Contains("BeagleDbTable"))
            return (ObjectKind.DbTable, null);

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.DbSession => $"DB: {GetPsProperty(psObject, "Name") ?? "unknown"} ({GetPsProperty(psObject, "Provider") ?? ""}: {GetPsProperty(psObject, "Database") ?? ""})",
            ObjectKind.DbQueryResult => $"{GetPsProperty(psObject, "RowCount") ?? "0"} rows ({GetPsProperty(psObject, "ExecutionTime") ?? "?"}ms)",
            ObjectKind.DbTable => $"{GetPsProperty(psObject, "Schema") ?? ""}.{GetPsProperty(psObject, "Name") ?? "unknown"} ({GetPsProperty(psObject, "ColumnCount") ?? "0"} cols)",
            _ => psObject.ToString() ?? "DbObject"
        };
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(
        PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.DbSession => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "Provider", Label = "Provider", Width = 12 },
                    new ColumnDef { Name = "Database", Label = "Database" },
                    new ColumnDef { Name = "Server", Label = "Server" },
                    new ColumnDef { Name = "IsConnected", Label = "Connected", Width = 10 },
                    new ColumnDef { Name = "ServerVersion", Label = "Version", Width = 12 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Provider") ?? "",
                    GetPsProperty(psObject, "Database") ?? "",
                    GetPsProperty(psObject, "Server") ?? "",
                    GetPsProperty(psObject, "IsConnected") ?? "",
                    GetPsProperty(psObject, "ServerVersion") ?? ""
                ]
            ),
            ObjectKind.DbQueryResult => (
                [
                    new ColumnDef { Name = "RowCount", Label = "Rows", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "AffectedRows", Label = "Affected", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "ExecutionTime", Label = "Time (ms)", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Query", Label = "Query" }
                ],
                [
                    GetPsProperty(psObject, "RowCount") ?? "0",
                    GetPsProperty(psObject, "AffectedRows") ?? "0",
                    GetPsProperty(psObject, "ExecutionTime") ?? "",
                    GetPsProperty(psObject, "Query") ?? ""
                ]
            ),
            ObjectKind.DbTable => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "Schema", Label = "Schema", Width = 12 },
                    new ColumnDef { Name = "TableType", Label = "Type", Width = 8 },
                    new ColumnDef { Name = "ColumnCount", Label = "Columns", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "RowCount", Label = "Rows", Align = ColumnAlign.Right, Width = 10 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Schema") ?? "",
                    GetPsProperty(psObject, "TableType") ?? "",
                    GetPsProperty(psObject, "ColumnCount") ?? "0",
                    GetPsProperty(psObject, "RowCount") ?? ""
                ]
            ),
            _ => ([], [])
        };
    }
}
