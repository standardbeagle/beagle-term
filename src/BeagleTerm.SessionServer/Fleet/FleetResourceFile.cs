using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The fleet's resource list on disk (<c>BeagleTermPaths.FleetResourcesPath</c>): a small JSON file,
/// <c>{"resources":[{"name","kind","capacity"}]}</c>. Written to a temp file beside it and renamed over
/// it, so a crash leaves the old list or the new one, never half of either. A file that cannot be read
/// is reported and treated as empty — and is NOT overwritten until the user changes the list, so a
/// hand edit with a typo is not silently erased by a daemon start.
/// </summary>
internal sealed class FleetResourceFile(string path)
{
    /// <summary>Far above any real fleet; a file larger than this is not ours.</summary>
    internal const long MaxBytes = 256 * 1024;

    private sealed record Doc(List<Entry>? Resources);
    private sealed record Entry(string? Name, string? Kind, int? Capacity);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public string Path => path;

    public IReadOnlyList<FleetResource> Load()
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"fleet: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(File.ReadAllText(path), Json);
            var list = new List<FleetResource>();
            foreach (var e in doc?.Resources ?? [])
            {
                var r = new FleetResource(e.Name ?? "", e.Kind ?? "", e.Capacity ?? 1);
                if (FleetLeaseTable.Validate(r) is { } problem) { ServerLog.Log($"fleet: resource skipped: {problem}"); continue; }
                list.Add(r);
            }
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"fleet: {path} could not be read: {ex.GetType().Name}");
            return [];
        }
    }

    /// <summary>Replaces the file with <paramref name="resources"/>. False (logged) when it could not be written.</summary>
    public bool Save(IReadOnlyList<FleetResource> resources)
    {
        lock (_gate) return SaveLocked(resources);
    }

    private readonly object _gate = new();

    private bool SaveLocked(IReadOnlyList<FleetResource> resources)
    {
        var tmp = FleetFiles.StagePath(path);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var text = JsonSerializer.Serialize(new Doc(resources.Select(r => new Entry(r.Name, r.Kind, r.Capacity)).ToList()), Json);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs))
            {
                w.Write(text);
                w.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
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
