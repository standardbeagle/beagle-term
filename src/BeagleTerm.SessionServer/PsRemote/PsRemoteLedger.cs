using System.Text.Json;

namespace BeagleTerm.SessionServer.PsRemote;

/// <summary>
/// Which WinRM session each <c>psremote://</c> session manager held, by the manager's index key,
/// so a restarted daemon picks the SAME remote session up (Disconnect at exit, Connect at the
/// next <c>sm.connect</c> under the key) instead of opening a new one. That is the tmux story on
/// Windows: the remote runspace, its variables and a command still running in it survive the
/// daemon, as they survive a network drop.
///
/// <para>
/// Written when a session is opened and when a new one takes a lost one's place; forgotten when the user ends the
/// session. The model is tests/Statewalk/models/checked/psremote-session-record.kdl.
/// </para>
/// <para>
/// Holds instance ids only — no host secret, no credential. An id whose session has since ended
/// on the server is harmless: the reattach reports it missing and a new session opens, which the
/// console says. Bounded (<see cref="MaxEntries"/>, oldest first out) and written atomically
/// (temp + rename); a file that cannot be read is treated as empty, never as fatal.
/// </para>
/// </summary>
internal sealed class PsRemoteLedger
{
    /// <summary>The most sessions remembered; past it the least recently recorded are forgotten.</summary>
    public const int MaxEntries = 256;

    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _entries;

    public PsRemoteLedger(string path) => _path = path;

    /// <summary>The ledger in <paramref name="dataDirectory"/> (the daemon's own data directory).</summary>
    public static PsRemoteLedger In(string dataDirectory) => new(Path.Combine(dataDirectory, "psremote-sessions.json"));

    public Guid? Lookup(string indexKey)
    {
        lock (_gate) return Load().TryGetValue(indexKey, out var e) ? e.InstanceId : null;
    }

    public void Record(string indexKey, Guid instanceId)
    {
        lock (_gate)
        {
            var entries = Load();
            entries[indexKey] = new Entry { InstanceId = instanceId, RecordedAt = DateTimeOffset.UtcNow };
            while (entries.Count > MaxEntries)
                entries.Remove(entries.MinBy(kv => kv.Value.RecordedAt).Key);
            Save(entries);
        }
    }

    public void Forget(string indexKey)
    {
        lock (_gate)
        {
            var entries = Load();
            if (entries.Remove(indexKey)) Save(entries);
        }
    }

    private Dictionary<string, Entry> Load()
    {
        if (_entries is not null) return _entries;
        try
        {
            _entries = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"psremote: session ledger unreadable ({ex.GetType().Name}); starting empty", "psremote");
            _entries = new();
        }
        return _entries;
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        var tmp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            // Losing this only costs a reattach after a restart (a new session opens instead).
            ServerLog.Log($"psremote: session ledger not saved ({ex.GetType().Name})", "psremote");
            try { File.Delete(tmp); } catch { }
        }
    }

    internal sealed class Entry
    {
        public Guid InstanceId { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
    }
}
