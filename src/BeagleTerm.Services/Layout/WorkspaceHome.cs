using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// The portable half of the desktop catalog: what another computer needs to find the same desktops
/// and reattach the same remote sessions. Kept on one user-chosen host as a "home" row
/// (<c>workspace.slice.*</c>), written by <see cref="Export"/> and read back by <see cref="Import"/>.
///
/// <para>
/// What is portable is whatever names a resource on a REMOTE daemon: its host URI, the daemon's
/// process id, the instance that owned it. What is not is anything of this install — the
/// connection-profile GUID (profiles are per install; the second computer resolves the host by its
/// URI and its own credentials, which never travel), and anything that lives only on this
/// computer's local daemon. Those are counted and reported as skipped, never silently dropped.
/// </para>
/// <para>
/// Import never reruns anything. It writes desktop, process and attachment rows exactly as restore
/// reads them and leaves the desktop DETACHED: the user reattaches it, and the existing restore
/// pipeline (verify against the daemon, reattach by id, replay) does the rest.
/// </para>
/// </summary>
public static class WorkspaceHome
{
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web);

    public sealed record ImportResult(IReadOnlyList<string> Imported, IReadOnlyList<string> AlreadyPresent);

    /// <summary>A resource is portable when it lives on a daemon another computer can reach.</summary>
    internal static bool IsRemote(string? sourceKind, string? sourceUri) =>
        !string.IsNullOrWhiteSpace(sourceUri)
        && !string.IsNullOrWhiteSpace(sourceKind)
        && !string.Equals(sourceKind, "local", StringComparison.OrdinalIgnoreCase);

    public static JsonElement Export(LayoutSnapshot snapshot, string name, string? exportedFromHostId, DateTimeOffset now)
    {
        var skippedProcesses = 0;
        var skippedAttachments = 0;
        var desktops = new List<object>();

        foreach (var d in snapshot.Desktops)
        {
            var processes = d.Processes.Where(p => IsRemote(p.SourceKind, p.SourceUri)).ToList();
            skippedProcesses += d.Processes.Count - processes.Count;
            var kept = processes.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

            // An attachment travels when its own host is remote, or when it hangs off a process that
            // travels (a widget panel has no host of its own; its owner supplies it).
            var attachments = (d.Attachments ?? [])
                .Where(a => IsRemote(a.SourceKind, a.SourceUri) || (a.OwnerProcessId is not null && kept.Contains(a.OwnerProcessId)))
                .ToList();
            skippedAttachments += (d.Attachments?.Count ?? 0) - attachments.Count;

            desktops.Add(new
            {
                id = d.Id,
                name = d.Name,
                sortOrder = d.SortOrder,
                processes = processes.Select(p => new
                {
                    id = p.Id, name = p.Name, type = p.Type, command = p.Command,
                    sourceKind = p.SourceKind, sourceUri = p.SourceUri, cwd = p.Cwd,
                    sortOrder = p.SortOrder, isForeground = p.IsForeground,
                    daemonProcessId = p.DaemonProcessId, daemonInstanceId = p.DaemonInstanceId,
                    sessionKey = p.SessionKey, args = p.Args,
                }),
                attachments = attachments.Select(a => new
                {
                    id = a.Id, kind = a.Kind, ownerProcessId = a.OwnerProcessId, command = a.Command,
                    sourceKind = a.SourceKind, sourceUri = a.SourceUri, daemonInstanceId = a.DaemonInstanceId,
                    payload = ParseObject(a.Payload),
                }),
            });
        }

        return JsonSerializer.SerializeToElement(new
        {
            version = FormatVersion,
            name,
            exportedFrom = exportedFromHostId,
            exportedAt = now,
            desktops,
            skipped = new { localProcesses = skippedProcesses, localAttachments = skippedAttachments },
        }, Json);
    }

    /// <summary>
    /// Writes the record's desktops into the local catalog as detached desktops. A desktop whose id is
    /// already here is left exactly as it is (importing twice, or onto the computer that wrote it,
    /// changes nothing). A record from a newer format is refused rather than half-read.
    /// </summary>
    public static ImportResult Import(LayoutService layout, JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object
            || !record.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number
            || v.GetInt32() > FormatVersion)
            throw new ArgumentException("Unsupported workspace record");

        var imported = new List<string>();
        var present = new List<string>();
        if (!record.TryGetProperty("desktops", out var desktops) || desktops.ValueKind != JsonValueKind.Array)
            return new ImportResult(imported, present);

        // Creating a desktop makes it active; the user's current tab stays where they left it.
        var previousActive = layout.GetLayout().ActiveDesktopId;

        foreach (var d in desktops.EnumerateArray())
        {
            var id = Str(d, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (layout.IsKnownDesktop(id)) { present.Add(id); continue; }

            layout.CreateDesktop(Str(d, "name"), id);
            if (d.TryGetProperty("processes", out var ps) && ps.ValueKind == JsonValueKind.Array)
                foreach (var p in ps.EnumerateArray())
                {
                    var pid = Str(p, "id");
                    if (string.IsNullOrWhiteSpace(pid)) continue;
                    layout.AddProcess(id, new DesktopProcess
                    {
                        Id = pid, DesktopId = id, Name = Str(p, "name") ?? pid, Type = Str(p, "type") ?? "pty",
                        Command = Str(p, "command"), SourceKind = Str(p, "sourceKind"), SourceUri = Str(p, "sourceUri"),
                        Cwd = Str(p, "cwd"), IsForeground = p.TryGetProperty("isForeground", out var f) && f.ValueKind == JsonValueKind.True,
                        SortOrder = p.TryGetProperty("sortOrder", out var so) && so.TryGetInt32(out var n) ? n : 0,
                        CreatedAt = DateTime.UtcNow,
                        DaemonProcessId = Str(p, "daemonProcessId"), DaemonInstanceId = Str(p, "daemonInstanceId"),
                        SessionKey = Str(p, "sessionKey"), Args = StrList(p, "args"),
                    });
                }
            if (d.TryGetProperty("attachments", out var atts) && atts.ValueKind == JsonValueKind.Array)
                foreach (var a in atts.EnumerateArray())
                {
                    var aid = Str(a, "id");
                    if (string.IsNullOrWhiteSpace(aid)) continue;
                    layout.RecordAttachment(id, aid, Str(a, "kind") ?? DesktopAttachmentKinds.Pty,
                        Str(a, "command"), Str(a, "ownerProcessId"), Str(a, "sourceKind"), Str(a, "sourceUri"),
                        Str(a, "daemonInstanceId"),
                        a.TryGetProperty("payload", out var pl) && pl.ValueKind == JsonValueKind.Object ? pl.GetRawText() : null);
                }
            layout.DetachDesktop(id);
            imported.Add(id);
        }

        if (previousActive is not null && layout.IsKnownDesktop(previousActive))
            layout.SetActiveDesktop(previousActive);
        return new ImportResult(imported, present);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyList<string>? StrList(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : null;

    private static JsonNode? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); } catch (JsonException) { return null; }
    }
}
