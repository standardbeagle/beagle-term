using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// This host's slice of the user's workspaces: small versioned JSON rows, one file each, keyed by
/// (workspace id, row key). A workspace spans hosts; each daemon keeps the rows whose resources live
/// on it, and one user-chosen host also keeps the workspace's "home" row (names, order, layout).
///
/// <para>
/// Why not <see cref="TranscriptStore"/>: a transcript is an append log that is swept after a week and
/// may drop writes under load. A slice row is the only copy of what a second computer needs, so it is
/// compare-and-set (a writer states the version it read; a stale one is refused with the current
/// version, never merged silently), never swept, and a write either lands whole or fails loudly.
/// </para>
/// <para>
/// File names are hashes of the ids, never the ids (a client-supplied id is not a path component);
/// the real ids live inside the file. A write goes to a temp file and is moved over the row, so a
/// crash leaves the old row or the new one.
/// </para>
/// </summary>
internal sealed class WorkspaceSliceStore
{
    internal const int MaxValueBytes = 256 * 1024;
    internal const int MaxRowsPerWorkspace = 2000;
    internal const int MaxWorkspaces = 256;
    /// <summary>The row that makes a workspace discoverable: its name, desktops and which hosts take part.</summary>
    internal const string HomeKey = "home";

    internal sealed record Row(string WorkspaceId, string Key, int Version, DateTimeOffset UpdatedAt, JsonElement Value, int Bytes);

    internal enum Outcome { Ok, Conflict, Invalid, TooLarge, Full }

    internal sealed record WriteResult(Outcome Outcome, Row? Row, int CurrentVersion);

    private readonly string _root;
    private readonly object _gate = new();

    public string HostId { get; }

    public WorkspaceSliceStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
        HostId = ReadOrCreateHostId(Path.Combine(root, "host-id"));
    }

    /// <summary>Ids are short, printable and path-free; they land in hashes and in logs.</summary>
    internal static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');

    public Row? Get(string workspaceId, string key)
    {
        if (!IsValidId(workspaceId) || !IsValidId(key)) return null;
        lock (_gate) return ReadRow(RowPath(workspaceId, key));
    }

    /// <param name="expectedVersion">0 means "the row must not exist"; otherwise the version the writer read.</param>
    public WriteResult Put(string workspaceId, string key, int expectedVersion, JsonElement value)
    {
        if (!IsValidId(workspaceId) || !IsValidId(key) || expectedVersion < 0)
            return new WriteResult(Outcome.Invalid, null, 0);
        var raw = value.GetRawText();
        var bytes = Encoding.UTF8.GetByteCount(raw);
        if (bytes > MaxValueBytes) return new WriteResult(Outcome.TooLarge, null, 0);

        lock (_gate)
        {
            var path = RowPath(workspaceId, key);
            var current = ReadRow(path);
            var currentVersion = current?.Version ?? 0;
            if (currentVersion != expectedVersion) return new WriteResult(Outcome.Conflict, current, currentVersion);

            if (current is null)
            {
                var dir = WorkspaceDir(workspaceId);
                if (!Directory.Exists(dir) && Directory.EnumerateDirectories(_root).Count() >= MaxWorkspaces)
                    return new WriteResult(Outcome.Full, null, 0);
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.json").Count() >= MaxRowsPerWorkspace)
                    return new WriteResult(Outcome.Full, null, 0);
            }

            var updatedAt = DateTimeOffset.UtcNow;
            var version = currentVersion + 1;
            var json = JsonSerializer.Serialize(new
            {
                workspaceId, key, version, updatedAt, value = JsonSerializer.Deserialize<JsonElement>(raw),
            });
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            return new WriteResult(Outcome.Ok, new Row(workspaceId, key, version, updatedAt, value.Clone(), bytes), version);
        }
    }

    public WriteResult Delete(string workspaceId, string key, int expectedVersion)
    {
        if (!IsValidId(workspaceId) || !IsValidId(key) || expectedVersion < 1)
            return new WriteResult(Outcome.Invalid, null, 0);
        lock (_gate)
        {
            var path = RowPath(workspaceId, key);
            var current = ReadRow(path);
            var currentVersion = current?.Version ?? 0;
            if (current is null || currentVersion != expectedVersion)
                return new WriteResult(Outcome.Conflict, current, currentVersion);
            File.Delete(path);
            return new WriteResult(Outcome.Ok, current, currentVersion);
        }
    }

    public IReadOnlyList<Row> List(string workspaceId)
    {
        if (!IsValidId(workspaceId)) return [];
        lock (_gate)
        {
            var dir = WorkspaceDir(workspaceId);
            if (!Directory.Exists(dir)) return [];
            return Directory.EnumerateFiles(dir, "*.json")
                .Select(ReadRow).OfType<Row>().OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Workspaces that have a home row on this host — what a clean computer can discover.</summary>
    public IReadOnlyList<Row> Homes()
    {
        lock (_gate)
        {
            var homes = new List<Row>();
            foreach (var dir in Directory.EnumerateDirectories(_root))
                foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                    if (ReadRow(file) is { Key: HomeKey } row) homes.Add(row);
            return homes.OrderBy(r => r.WorkspaceId, StringComparer.Ordinal).ToList();
        }
    }

    private string WorkspaceDir(string workspaceId) => Path.Combine(_root, Hash(workspaceId));
    private string RowPath(string workspaceId, string key) => Path.Combine(WorkspaceDir(workspaceId), Hash(key) + ".json");

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();

    /// <summary>A row that cannot be read is treated as absent here and left on disk for inspection.</summary>
    private static Row? ReadRow(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var r = doc.RootElement;
            return new Row(
                r.GetProperty("workspaceId").GetString()!, r.GetProperty("key").GetString()!,
                r.GetProperty("version").GetInt32(), r.GetProperty("updatedAt").GetDateTimeOffset(),
                r.GetProperty("value").Clone(), (int)new FileInfo(path).Length);
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// One id per install, written once. A second computer tells hosts apart by it; the daemon's own
    /// <c>InstanceId</c> is a fresh GUID per process and cannot do that job.
    /// </summary>
    private static string ReadOrCreateHostId(string path)
    {
        try
        {
            var existing = File.ReadAllText(path).Trim();
            if (Guid.TryParseExact(existing, "N", out _)) return existing;
        }
        catch (IOException) { }
        var id = Guid.NewGuid().ToString("N");
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, id);
        try { File.Move(temp, path, overwrite: false); return id; }
        catch (IOException)
        {
            // Another daemon of this install won the race: its id stands.
            try { File.Delete(temp); } catch (IOException) { }
            return File.ReadAllText(path).Trim();
        }
    }
}
