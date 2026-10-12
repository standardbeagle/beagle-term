using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class ProcessObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject);
        var (columns, columnValues) = GetTableColumns(psObject);

        var actions = new List<ObjectAction>
        {
            new() { Icon = "⏹", Label = "Stop", Title = "Stop process",
                ActionType = "execute", Value = "Stop-Process -Id", Arguments = ["Id"] }
        };

        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues, actions: actions);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleProcessEntry"))
            return (ObjectKind.ProcessEntry, "processGrid");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject)
    {
        var name = GetPsProperty(psObject, "Name") ?? "unknown";
        var id = GetPsProperty(psObject, "Id") ?? "?";
        return $"{name} (PID: {id})";
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(PSObject psObject)
    {
        return (
            [
                new ColumnDef { Name = "Name", Label = "Name" },
                new ColumnDef { Name = "Id", Label = "Id", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "CpuPercent", Label = "CPU%", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "MemoryResident", Label = "Memory", Align = ColumnAlign.Right, Width = 10 },
                new ColumnDef { Name = "ThreadCount", Label = "Threads", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "HandleCount", Label = "Handles", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "User", Label = "User" },
                new ColumnDef { Name = "Uptime", Label = "Uptime", Width = 12 }
            ],
            [
                GetPsProperty(psObject, "Name") ?? "",
                GetPsProperty(psObject, "Id") ?? "",
                GetPsProperty(psObject, "CpuPercent") ?? "0",
                GetPsProperty(psObject, "MemoryResident") ?? "0",
                GetPsProperty(psObject, "ThreadCount") ?? "0",
                GetPsProperty(psObject, "HandleCount") ?? "0",
                GetPsProperty(psObject, "User") ?? "",
                GetPsProperty(psObject, "Uptime") ?? ""
            ]
        );
    }
}
