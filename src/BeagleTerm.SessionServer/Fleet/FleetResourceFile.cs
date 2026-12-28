using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The fleet's resource list on disk (<c>BeagleTermPaths.FleetResourcesPath</c>): a small JSON file,
/// <c>{"resources":[{"name","kind","capacity"}]}</c> (<see cref="ChoiceFile"/>). A file that cannot be read
/// is reported and treated as empty — and is NOT overwritten until the user changes the list, so a
/// hand edit with a typo is not silently erased by a daemon start.
/// </summary>
internal sealed class FleetResourceFile
{
    /// <summary>Far above any real fleet; a file larger than this is not ours.</summary>
    internal const long MaxBytes = 256 * 1024;

    private sealed record Doc(List<Entry>? Resources);
    private sealed record Entry(string? Name, string? Kind, int? Capacity);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private readonly string path;
    private readonly ChoiceFile _file;
    private volatile IReadOnlyList<FleetResource> _resources = [];

    public FleetResourceFile(string path, UnsavedChoices? unsaved = null)
    {
        this.path = path;
        _file = new ChoiceFile(path, "the fleet's list of machines", Content, unsaved);
    }

    public string Path => path;

    public IReadOnlyList<FleetResource> Load()
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"fleet: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json); // read as empty, the next change would write the list away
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

    /// <summary>Replaces the file with <paramref name="resources"/>. False when they are not on disk yet: it is tried again until they are.</summary>
    public bool Save(IReadOnlyList<FleetResource> resources)
    {
        _resources = resources;
        return _file.Save();
    }

    private byte[] Content() => JsonSerializer.SerializeToUtf8Bytes(
        new Doc(_resources.Select(r => new Entry(r.Name, r.Kind, r.Capacity)).ToList()), Json);
}
