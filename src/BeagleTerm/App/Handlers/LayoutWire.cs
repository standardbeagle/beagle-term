using BeagleTerm.Layout;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Projects a <see cref="LayoutSnapshot"/> into the camelCase wire shapes the
/// frontend renders. Shared by <see cref="LayoutHandler"/> (inbound replies)
/// and <see cref="EventBridge"/> (the desktop:layout broadcast) so both speak an
/// identical payload contract.
/// </summary>
internal static class LayoutWire
{
    /// <summary>Envelope for the authoritative desktop:layout broadcast.</summary>
    public static object ToLayoutPayload(LayoutSnapshot snapshot) => new
    {
        desktops = snapshot.Desktops.Select(ToDesktop).ToArray(),
        activeDesktopId = snapshot.ActiveDesktopId,
    };

    /// <summary>
    /// Envelope for the boot-time desktop:restored reply. Same desktop shape;
    /// the frontend derives the active desktop from each desktop's isActive flag.
    /// </summary>
    public static object ToRestoredPayload(LayoutSnapshot snapshot) => new
    {
        desktops = snapshot.Desktops.Select(ToDesktop).ToArray(),
    };

    private static object ToDesktop(DesktopSnapshot d) => new
    {
        id = d.Id,
        name = d.Name,
        sortOrder = d.SortOrder,
        isActive = d.IsActive,
        foregroundProcessId = d.ForegroundProcessId,
        createdAt = d.CreatedAt.ToString("O"),
        processes = d.Processes.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            type = p.Type,
            command = p.Command,
            connectionProfileId = p.ConnectionProfileId,
            sourceKind = p.SourceKind,
            sourceUri = p.SourceUri,
            cwd = p.Cwd,
            state = p.State,
            isForeground = p.IsForeground,
            sortOrder = p.SortOrder,
        }).ToArray(),
        ptySessions = (d.PtySessions ?? []).Select(a => new
        {
            sessionId = a.SessionId,
            ownerProcessId = a.OwnerProcessId,
            command = a.Command,
            sourceKind = a.SourceKind,
            sourceUri = a.SourceUri,
            daemonInstanceId = a.DaemonInstanceId,
        }).ToArray(),
        agentSessions = (d.AgentSessions ?? []).Select(a => new
        {
            sessionId = a.SessionId,
            kind = a.Kind,
            ownerProcessId = a.OwnerProcessId,
            command = a.Command,
            sourceKind = a.SourceKind,
            sourceUri = a.SourceUri,
            daemonInstanceId = a.DaemonInstanceId,
        }).ToArray(),
    };
}
