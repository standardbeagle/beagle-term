using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class ServiceObjectConverter : IObjectTypeConverter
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
            new() { Icon = "▶", Label = "Start", Title = "Start service",
                ActionType = "execute", Value = "Start-Service -Name", Arguments = ["Name"] },
            new() { Icon = "⏹", Label = "Stop", Title = "Stop service",
                ActionType = "execute", Value = "Stop-Service -Name", Arguments = ["Name"] },
            new() { Icon = "↻", Label = "Restart", Title = "Restart service",
                ActionType = "execute", Value = "Restart-Service -Name", Arguments = ["Name"] },
        };

        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues, actions: actions);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleServiceEntry"))
            return (ObjectKind.ServiceEntry, "serviceGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleServiceLog"))
            return (ObjectKind.ServiceLog, "serviceGrid");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject)
    {
        var name = GetPsProperty(psObject, "Name") ?? "unknown";
        var status = GetPsProperty(psObject, "Status") ?? "?";
        return $"{name} ({status})";
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleServiceLog"))
            return (
                [
                    new ColumnDef { Name = "Timestamp", Label = "Time", Width = 20 },
                    new ColumnDef { Name = "Level", Label = "Level", Width = 8 },
                    new ColumnDef { Name = "Message", Label = "Message" },
                    new ColumnDef { Name = "Unit", Label = "Unit", Width = 30 },
                ],
                [
                    GetPsProperty(psObject, "Timestamp") ?? "",
                    GetPsProperty(psObject, "Level") ?? "",
                    GetPsProperty(psObject, "Message") ?? "",
                    GetPsProperty(psObject, "Unit") ?? "",
                ]
            );
        return (
            [
                new ColumnDef { Name = "Name", Label = "Name" },
                new ColumnDef { Name = "Status", Label = "Status", Width = 10 },
                new ColumnDef { Name = "StartType", Label = "Start", Width = 10 },
                new ColumnDef { Name = "CpuPercent", Label = "CPU%", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "MemoryBytes", Label = "Memory", Align = ColumnAlign.Right, Width = 10 },
                new ColumnDef { Name = "Pid", Label = "PID", Align = ColumnAlign.Right, Width = 8 },
                new ColumnDef { Name = "User", Label = "User" },
                new ColumnDef { Name = "Uptime", Label = "Uptime", Width = 12 },
            ],
            [
                GetPsProperty(psObject, "Name") ?? "",
                GetPsProperty(psObject, "Status") ?? "",
                GetPsProperty(psObject, "StartType") ?? "",
                GetPsProperty(psObject, "CpuPercent") ?? "0",
                GetPsProperty(psObject, "MemoryBytes") ?? "0",
                GetPsProperty(psObject, "Pid") ?? "",
                GetPsProperty(psObject, "User") ?? "",
                GetPsProperty(psObject, "Uptime") ?? "",
            ]
        );
    }
}
