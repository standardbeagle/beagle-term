using System.Text.Json;
using BeagleTerm.Layout;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Projects a <see cref="LayoutSnapshot"/> into the camelCase wire shapes the
/// frontend renders, for <see cref="LayoutHandler"/>'s replies (desktop:restored,
/// desktop:reattached), so both speak an identical payload contract.
/// </summary>
internal static class LayoutWire
{
    /// <summary>
    /// Envelope for the boot-time desktop:restored reply. Same desktop shape;
    /// the frontend derives the active desktop from each desktop's isActive flag.
    /// </summary>
    /// <remarks>
    /// A dictionary rather than an anonymous object for the same reason
    /// <see cref="ToReattachedPayload"/> is one: the handler sends it through <c>ReplyAs</c>,
    /// which stamps the request's ids on top. desktop:restore is a correlated request — a lost
    /// or failed restore used to leave an empty window with no error and no retry.
    /// </remarks>
    public static Dictionary<string, object?> ToRestoredPayload(LayoutSnapshot snapshot)
        => new(StringComparer.Ordinal)
        {
            ["desktops"] = snapshot.Desktops.Select(d => ToDesktop(d, null)).ToArray(),
        };

    /// <summary>
    /// Envelope for the desktop:reattached reply: the one desktop that was just brought back,
    /// in the restored shape, so the frontend can render it through the same path a reload
    /// uses. Nothing consumes the desktop:layout broadcast for this — a reattached desktop's
    /// processes, attachments and transcript have to be re-bootstrapped, which is restore's
    /// job, not a structural reconcile's.
    /// </summary>
    /// <remarks>
    /// Returned as a dictionary rather than an anonymous object so the handler can send it
    /// through <c>ReplyAs</c>, which stamps the request's ids on top — the reply to a
    /// <c>desktop:reattach</c> has to echo its correlation id like every other reply.
    /// </remarks>
    public static Dictionary<string, object?> ToReattachedPayload(string id, LayoutSnapshot snapshot)
        => new(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["desktops"] = snapshot.Desktops.Where(d => d.Id == id).Select(d => ToDesktop(d, null)).ToArray(),
        };

    /// <summary>The desktops of one remote host, each stamped with the host that owns it.</summary>
    public static IEnumerable<object> ToRestoredPayloadFor(LayoutSnapshot snapshot, string host)
        => snapshot.Desktops.Select(d => ToDesktop(d, host));

    internal static object ToDesktop(DesktopSnapshot d, string? host) => new
    {
        host,
        id = d.Id,
        name = d.Name,
        sortOrder = d.SortOrder,
        isActive = d.IsActive,
        foregroundProcessId = d.ForegroundProcessId,
        createdAt = d.CreatedAt.ToString("O"),
        // Null while the desktop is a tab. The GUI splits on this: attached desktops are tabs,
        // detached ones are the reconnect list.
        detachedAt = d.DetachedAt?.ToString("O"),
        // What was live and blocked in it when it was closed: { live: { kind: n }, blocked: { kind: n } }.
        // Null while it is a tab, and for a desktop detached before this was recorded.
        closeSummary = d.CloseSummary is { } summary ? new { live = summary.Live, blocked = summary.Blocked } : null,
        // The desktop's home machine (DesktopHomeHost): `local` or its first terminal's source URI. Null for a desktop
        // that never held a terminal, and from a daemon that predates it.
        homeHostKey = d.HomeHostKey,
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
            // A desktop-level PTY's daemon linkage; null for PowerShell processes and for PTY
            // rows recorded before it existed. Restore verifies the PTY with these.
            daemonProcessId = p.DaemonProcessId,
            daemonInstanceId = p.DaemonInstanceId,
            sessionKey = p.SessionKey,
            // The argv a desktop-level PTY was started with; a restart relaunches exactly this.
            args = p.Args,
            // A layout's command that waits for the user's Start; args is null until then.
            waiting = p.Waiting,
            // The tags the daemon mirrored onto the row. Restore reads `beagle:readonly` from them: a
            // read-only terminal lost to a restart offers no Restart (there is nothing to re-run).
            tags = p.Tags,
            // Where the name came from ("user" | "auto"; null for an older row): the rail and the
            // dock lead with a chosen name, and with the project for an automatic one.
            nameSource = p.NameSource,
            // Where it was last seen working (JSON the window recorded): the Projects lens keeps a
            // terminal under its project while its host cannot be reached. Null = never reported.
            place = p.Place,
            // What the row is to the desktop's console ("cli" | "machine-shell"; CliRoles). A machine
            // shell is never a tab: without this the window drew one for it, and the console never connected it.
            role = p.Role,
            // The console's machines, target and shell; on its own row only.
            console = p.Console is { } c
                ? new
                {
                    hosts = c.Hosts.Select(h => new { hostKey = h.HostKey, number = h.Number, processId = h.ProcessId, closed = h.Closed }).ToArray(),
                    target = c.Target,
                    shell = c.Shell,
                }
                : null,
            // Pane or drawer, a pinned size, and the dock column: the daemon's, applied by restore
            // exactly as desktop.changed rows are. Null = never placed = a pane.
            placement = p.Placement is { } pl
                ? new { kind = pl.Kind, size = pl.Size, pinned = pl.Pinned, column = pl.Column }
                : null,
        }).ToArray(),
        // The dock's columns in order, [{id, type}]. A process's placement.column names one; none, or
        // one not listed, is the first. Null from a daemon that predates columns: one preview column.
        dockColumns = d.DockColumns?.Select(c => new { id = c.Id, type = c.Type }).ToArray(),
        // One array for every attachment kind. It replaced `ptySessions` + `agentSessions`, which
        // were the same rows split by kind here and re-joined by the frontend — a split that cost
        // a parallel type, array, message pair and store call per kind, and would have cost a
        // third set for widget panels.
        attachments = (d.Attachments ?? []).Select(a => new
        {
            id = a.Id,
            kind = a.Kind,
            ownerProcessId = a.OwnerProcessId,
            command = a.Command,
            sourceKind = a.SourceKind,
            sourceUri = a.SourceUri,
            daemonInstanceId = a.DaemonInstanceId,
            // Forwarded as parsed JSON rather than a string, so the frontend reads
            // `attachment.payload.repoPath` instead of parsing at every call site. Malformed
            // payloads are dropped rather than failing the whole layout: one bad attachment must
            // not cost the user every desktop.
            payload = ParsePayload(a.Payload),
        }).ToArray(),
    };

    private static JsonElement? ParsePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
