using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The owner's leases on disk, so they survive its restart (<see cref="FleetLeaseTable.Restore"/>):
/// <c>fleet-leases.json</c> beside the resource list. Written whole to a temp file, flushed, and renamed
/// over the old one, so a crash leaves the previous set or the new one. Bounded by the table's own
/// limits (<see cref="FleetLeaseTable.MaxLeases"/>); a file over <see cref="MaxBytes"/> is not ours and is
/// ignored. A file that cannot be read is logged and read as empty — the leases are then asked for
/// again by their holders, which is what happened on every restart before this file existed.
/// </summary>
internal sealed class FleetLeaseFile(string path)
{
    internal const long MaxBytes = 1024 * 1024;

    private sealed record Doc(int Version, List<Entry>? Leases);

    private sealed record Entry(string? Id, string? Host, string? ProcessId, string? Name, string? Target, string? Reason,
        string? State, string? Resource, long? RequestedAt, long? GrantedAt, long? LastSeenAt, long? TtlMs,
        long? ActiveAt = null);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _gate = new();

    public string Path => path;

    /// <summary>The file beside a resource list.</summary>
    public static FleetLeaseFile Beside(FleetResourceFile resources) =>
        new(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(resources.Path) ?? ".", "fleet-leases.json"));

    public IReadOnlyList<FleetLeaseRecord> Load()
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"fleet: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(File.ReadAllText(path), Json);
            var list = new List<FleetLeaseRecord>();
            foreach (var e in (doc?.Leases ?? []).Take(FleetLeaseTable.MaxLeases))
            {
                if (e.Id is null || e.Host is null || e.ProcessId is null || e.Target is null || e.RequestedAt is null || e.LastSeenAt is null) continue;
                list.Add(new FleetLeaseRecord(e.Id, e.Host, e.ProcessId, e.Name, e.Target, e.Reason, e.State ?? "queued", e.Resource,
                    DateTimeOffset.FromUnixTimeMilliseconds(e.RequestedAt.Value),
                    e.GrantedAt is { } g ? DateTimeOffset.FromUnixTimeMilliseconds(g) : null,
                    DateTimeOffset.FromUnixTimeMilliseconds(e.LastSeenAt.Value),
                    e.TtlMs is > 0 ? TimeSpan.FromMilliseconds(e.TtlMs.Value) : null,
                    e.ActiveAt is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : null));
            }
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentOutOfRangeException)
        {
            ServerLog.Log($"fleet: {path} could not be read: {ex.GetType().Name}");
            return [];
        }
    }

    /// <summary>Replaces the file with <paramref name="leases"/>. False (logged) when it could not be written.</summary>
    public bool Save(IReadOnlyList<FleetLeaseRecord> leases)
    {
        lock (_gate)
        {
            var tmp = FleetFiles.StagePath(path);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var doc = new Doc(1, leases.Select(l => new Entry(l.Id, l.Host, l.ProcessId, l.Name, l.Target, l.Reason, l.State, l.Resource,
                    l.RequestedAt.ToUnixTimeMilliseconds(), l.GrantedAt?.ToUnixTimeMilliseconds(), l.LastSeenAt.ToUnixTimeMilliseconds(),
                    l.Ttl is { } t ? (long)t.TotalMilliseconds : null, l.ActiveAt?.ToUnixTimeMilliseconds())).ToList());
                var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, Json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
#if STATEWALK_SEAMS
                    StatewalkSeams.At("fleet.file.stage-open");
#endif
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.file.staged");
#endif
                SharedFile.Replace(tmp, path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"fleet: {path} could not be written: {ex.GetType().Name}");
                try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
                return false;
            }
        }
    }
}
