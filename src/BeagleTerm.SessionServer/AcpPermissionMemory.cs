using System.Text.Json;
using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The permission level the user last chose for an <c>/acp</c> agent in a project, on this host, so the next chat with
/// that agent there starts where they left it. Keyed by (project, agent) — <see cref="KeyOf"/> — and written only when
/// the USER changes a chat's level (<c>acp.setPermission</c> from a window); a typed allow-all flag is for that chat
/// only and is never remembered.
///
/// <para>
/// Persisted in <c>acp-permissions.json</c> in the daemon's data directory, the same way <see cref="TerminalNameMemory"/>
/// keeps titles: staged, flushed and renamed over the old file; bounded at <see cref="MaxEntries"/> (least recently set
/// first) and <see cref="MaxBytes"/> on read; an unreadable file is logged and read as empty, which means every chat
/// starts at the user's default — the safe side. A null path keeps choices in memory only (tests).
/// </para>
/// </summary>
internal sealed class AcpPermissionMemory
{
    internal const int MaxEntries = 512;
    internal const long MaxBytes = 128 * 1024;
    internal const int MaxKeyChars = 600;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<Entry>? Entries);

    internal sealed record Entry(string Key, string Level, DateTime At);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly List<Entry> _entries = [];
    private DiskSpaceGuard? _space;

    public AcpPermissionMemory(string? path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        if (path is not null) _entries.AddRange(Load(path));
    }

    /// <summary>
    /// The key for a chat: its project (the place's project key, else its working directory) and its agent (the
    /// registry id, else the command's first word, case-folded). Null when either is unknown or the key is too long.
    /// </summary>
    internal static string? KeyOf(string? project, string? command)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        var agent = AgentOf(command);
        if (agent is null) return null;
        var key = $"{agent}|{project.Trim()}";
        return key.Length <= MaxKeyChars ? key : null;
    }

    /// <summary>The agent a chat's command names: its registry id, else its program's file name; the default agent for none.</summary>
    internal static string? AgentOf(string? command)
    {
        string[] parts;
        try { parts = AcpService.SplitCommandLine(string.IsNullOrWhiteSpace(command) ? AcpService.DefaultAgentCommand : command!); }
        catch (AcpUserFacingException) { return null; }
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return null;
        if (AcpAgentRegistry.Find(parts[0]) is { } known) return known.Id;
        var word = parts[0].Trim();
        return Path.GetFileNameWithoutExtension(word[(word.LastIndexOfAny(['/', '\\']) + 1)..]).ToLowerInvariant();
    }

    /// <summary>The key for one conversation's own level, by the agent's session id (what a resume names).</summary>
    internal static string? ChatKeyOf(string? agentSessionId) =>
        string.IsNullOrWhiteSpace(agentSessionId) || agentSessionId.Length > MaxKeyChars ? null : agentSessionId;

    /// <summary>The level remembered for <paramref name="key"/>, or null.</summary>
    public AcpPermissionLevel? LevelFor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (_lock) return AcpPermissionPolicy.Parse(_entries.LastOrDefault(e => e.Key == key)?.Level);
    }

    /// <summary>Remembers <paramref name="level"/> for <paramref name="key"/>; the same level again writes nothing.</summary>
    public void Remember(string? key, AcpPermissionLevel level)
    {
        if (string.IsNullOrEmpty(key)) return;
        var wire = AcpPermissionPolicy.Wire(level);
        List<Entry> snapshot;
        lock (_lock)
        {
            var i = _entries.FindLastIndex(e => e.Key == key);
            if (i >= 0 && _entries[i].Level == wire) return;
            if (i >= 0) _entries.RemoveAt(i);
            _entries.Add(new Entry(key, wire, _time.GetUtcNow().UtcDateTime));
            while (_entries.Count > MaxEntries) _entries.RemoveAt(0);
            snapshot = [.. _entries];
        }
        Save(snapshot);
    }

    internal int Count { get { lock (_lock) return _entries.Count; } }

    private static List<Entry> Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"acp permissions: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { ServerLog.Log($"acp permissions: {path} is version {doc?.Version}; ignored"); return []; }
            return (doc.Entries ?? [])
                .Where(e => e is { Key.Length: > 0 and <= MaxKeyChars } && AcpPermissionPolicy.Parse(e.Level) is not null)
                .TakeLast(MaxEntries).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"acp permissions: {path} could not be read: {ex.GetType().Name}; chats start at the default level");
            return [];
        }
    }

    private void Save(List<Entry> entries)
    {
        if (_path is null) return;
        lock (_lock)
        {
            var tmp = _path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                _space ??= new DiskSpaceGuard(_path, DiskSpaceGuard.FloorFromEnvironment(), "acp permission writes");
                if (!_space.HasRoom(out var transition))
                {
                    if (transition is not null) ServerLog.Log($"acp permissions: {transition}; choices are kept for this daemon's life only");
                    return;
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, entries), Json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                SharedFile.Replace(tmp, _path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"acp permissions: {_path} could not be written: {ex.GetType().Name}; choices are kept for this daemon's life only");
                try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
            }
        }
    }
}
