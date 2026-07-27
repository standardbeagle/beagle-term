using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class NetworkObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject);
        var (columns, columnValues) = GetTableColumns(psObject);

        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleConnectionEntry"))
            return (ObjectKind.ConnectionEntry, "networkGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleListenerEntry"))
            return (ObjectKind.ListenerEntry, "networkGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleInterfaceEntry"))
            return (ObjectKind.InterfaceEntry, "networkGrid");
        if (psObject.TypeNames.Any(t => t == "BeaglePingResult"))
            return (ObjectKind.PingResult, "networkGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleTraceHop"))
            return (ObjectKind.TraceHop, "networkGrid");
        if (psObject.TypeNames.Any(t => t == "BeaglePortTestResult"))
            return (ObjectKind.PortTestResult, "networkGrid");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleConnectionEntry"))
        {
            var proto = GetPsProperty(psObject, "Protocol") ?? "?";
            var localAddr = GetPsProperty(psObject, "LocalAddress") ?? "?";
            var localPort = GetPsProperty(psObject, "LocalPort") ?? "?";
            var remoteAddr = GetPsProperty(psObject, "RemoteAddress") ?? "*";
            var remotePort = GetPsProperty(psObject, "RemotePort") ?? "*";
            return $"{proto} {localAddr}:{localPort} -> {remoteAddr}:{remotePort}";
        }

        if (psObject.TypeNames.Any(t => t == "BeagleListenerEntry"))
        {
            var proto = GetPsProperty(psObject, "Protocol") ?? "?";
            var addr = GetPsProperty(psObject, "Address") ?? "*";
            var port = GetPsProperty(psObject, "Port") ?? "?";
            var procName = GetPsProperty(psObject, "ProcessName");
            return procName != null ? $"{proto} {addr}:{port} ({procName})" : $"{proto} {addr}:{port}";
        }

        if (psObject.TypeNames.Any(t => t == "BeagleInterfaceEntry"))
        {
            var name = GetPsProperty(psObject, "Name") ?? "unknown";
            var ipv4 = GetPsProperty(psObject, "IPv4Address");
            return ipv4 != null ? $"{name} ({ipv4})" : name;
        }

        if (psObject.TypeNames.Any(t => t == "BeaglePingResult"))
        {
            var target = GetPsProperty(psObject, "Target") ?? "?";
            var seq = GetPsProperty(psObject, "Sequence") ?? "?";
            var ms = GetPsProperty(psObject, "RoundtripMs");
            return ms != null ? $"ping {target} seq={seq} {ms}ms" : $"ping {target} seq={seq} timeout";
        }

        if (psObject.TypeNames.Any(t => t == "BeagleTraceHop"))
        {
            var hop = GetPsProperty(psObject, "HopNumber") ?? "?";
            var addr = GetPsProperty(psObject, "Address") ?? "*";
            var hostname = GetPsProperty(psObject, "Hostname");
            var ms = GetPsProperty(psObject, "RoundtripMs");
            var display = hostname != null ? $"{addr} ({hostname})" : addr;
            return ms != null ? $"hop {hop}: {display} {ms}ms" : $"hop {hop}: {display} *";
        }

        if (psObject.TypeNames.Any(t => t == "BeaglePortTestResult"))
        {
            var host = GetPsProperty(psObject, "Host") ?? "?";
            var port = GetPsProperty(psObject, "Port") ?? "?";
            var isOpen = GetPsProperty(psObject, "IsOpen") == "True" ? "OPEN" : "CLOSED";
            var svcName = GetPsProperty(psObject, "ServiceName");
            return svcName != null ? $"{host}:{port} {isOpen} ({svcName})" : $"{host}:{port} {isOpen}";
        }

        return "network object";
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleConnectionEntry"))
            return (
                [
                    new ColumnDef { Name = "Protocol", Label = "Proto", Width = 6 },
                    new ColumnDef { Name = "LocalAddress", Label = "Local Address" },
                    new ColumnDef { Name = "LocalPort", Label = "LPort", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "RemoteAddress", Label = "Remote Address" },
                    new ColumnDef { Name = "RemotePort", Label = "RPort", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "State", Label = "State", Width = 12 },
                    new ColumnDef { Name = "ProcessName", Label = "Process" },
                ],
                [
                    GetPsProperty(psObject, "Protocol") ?? "",
                    GetPsProperty(psObject, "LocalAddress") ?? "",
                    GetPsProperty(psObject, "LocalPort") ?? "",
                    GetPsProperty(psObject, "RemoteAddress") ?? "",
                    GetPsProperty(psObject, "RemotePort") ?? "",
                    GetPsProperty(psObject, "State") ?? "",
                    GetPsProperty(psObject, "ProcessName") ?? "",
                ]
            );

        if (psObject.TypeNames.Any(t => t == "BeagleListenerEntry"))
            return (
                [
                    new ColumnDef { Name = "Protocol", Label = "Proto", Width = 6 },
                    new ColumnDef { Name = "Address", Label = "Address" },
                    new ColumnDef { Name = "Port", Label = "Port", Align = ColumnAlign.Right, Width = 6 },
                    new ColumnDef { Name = "ProcessName", Label = "Process" },
                    new ColumnDef { Name = "ServiceName", Label = "Service" },
                ],
                [
                    GetPsProperty(psObject, "Protocol") ?? "",
                    GetPsProperty(psObject, "Address") ?? "",
                    GetPsProperty(psObject, "Port") ?? "",
                    GetPsProperty(psObject, "ProcessName") ?? "",
                    GetPsProperty(psObject, "ServiceName") ?? "",
                ]
            );

        if (psObject.TypeNames.Any(t => t == "BeagleInterfaceEntry"))
            return (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "IPv4Address", Label = "IPv4" },
                    new ColumnDef { Name = "MacAddress", Label = "MAC", Width = 18 },
                    new ColumnDef { Name = "Speed", Label = "Speed", Align = ColumnAlign.Right, Width = 12 },
                    new ColumnDef { Name = "BytesSent", Label = "TX", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "BytesReceived", Label = "RX", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "IsUp", Label = "Up", Width = 4 },
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "IPv4Address") ?? "",
                    GetPsProperty(psObject, "MacAddress") ?? "",
                    GetPsProperty(psObject, "Speed") ?? "",
                    GetPsProperty(psObject, "BytesSent") ?? "0",
                    GetPsProperty(psObject, "BytesReceived") ?? "0",
                    GetPsProperty(psObject, "IsUp") ?? "",
                ]
            );

        if (psObject.TypeNames.Any(t => t == "BeaglePingResult"))
            return (
                [
                    new ColumnDef { Name = "Sequence", Label = "Seq", Align = ColumnAlign.Right, Width = 4 },
                    new ColumnDef { Name = "Target", Label = "Target" },
                    new ColumnDef { Name = "RoundtripMs", Label = "RTT (ms)", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Ttl", Label = "TTL", Align = ColumnAlign.Right, Width = 5 },
                    new ColumnDef { Name = "Success", Label = "OK", Width = 5 },
                ],
                [
                    GetPsProperty(psObject, "Sequence") ?? "",
                    GetPsProperty(psObject, "Target") ?? "",
                    GetPsProperty(psObject, "RoundtripMs") ?? "",
                    GetPsProperty(psObject, "Ttl") ?? "",
                    GetPsProperty(psObject, "Success") ?? "",
                ]
            );

        if (psObject.TypeNames.Any(t => t == "BeagleTraceHop"))
            return (
                [
                    new ColumnDef { Name = "HopNumber", Label = "Hop", Align = ColumnAlign.Right, Width = 4 },
                    new ColumnDef { Name = "Address", Label = "Address" },
                    new ColumnDef { Name = "Hostname", Label = "Hostname" },
                    new ColumnDef { Name = "RoundtripMs", Label = "RTT (ms)", Align = ColumnAlign.Right, Width = 10 },
                ],
                [
                    GetPsProperty(psObject, "HopNumber") ?? "",
                    GetPsProperty(psObject, "Address") ?? "*",
                    GetPsProperty(psObject, "Hostname") ?? "",
                    GetPsProperty(psObject, "RoundtripMs") ?? "*",
                ]
            );

        // PortTestResult (default)
        return (
            [
                new ColumnDef { Name = "Host", Label = "Host" },
                new ColumnDef { Name = "Port", Label = "Port", Align = ColumnAlign.Right, Width = 6 },
                new ColumnDef { Name = "IsOpen", Label = "Open", Width = 5 },
                new ColumnDef { Name = "Protocol", Label = "Proto", Width = 6 },
                new ColumnDef { Name = "ServiceName", Label = "Service" },
                new ColumnDef { Name = "ResponseTimeMs", Label = "RTT (ms)", Align = ColumnAlign.Right, Width = 10 },
            ],
            [
                GetPsProperty(psObject, "Host") ?? "",
                GetPsProperty(psObject, "Port") ?? "",
                GetPsProperty(psObject, "IsOpen") ?? "",
                GetPsProperty(psObject, "Protocol") ?? "",
                GetPsProperty(psObject, "ServiceName") ?? "",
                GetPsProperty(psObject, "ResponseTimeMs") ?? "",
            ]
        );
    }
}
