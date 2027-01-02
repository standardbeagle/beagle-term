using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>One terminal or chat as the restart record keeps it: what it takes to open it again, and nothing that opens anything by itself.</summary>
internal sealed record RestartEntry
{
    /// <summary>What it was started as.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RestartCommandLine? Started { get; init; }
    /// <summary>It only opens a shell (<see cref="PlainShell"/>): opening it again runs nothing.</summary>
    public bool Shell { get; init; }
    /// <summary>What its shell was running in front of the user.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RestartCommandLine? Running { get; init; }
    /// <summary>Where its work is (<see cref="ProcessRpcHandler.WorkCwdOf"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Folder { get; init; }
    /// <summary>Where it was started, which is all a window knows of its folder.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedIn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SessionManagerId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Pane { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? PaneWindow { get; init; }
    /// <summary>The conversation of a chat, or of the agent its shell ran: <c>acp:&lt;id&gt;</c>, <c>claude:&lt;id&gt;</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Conversation { get; init; }
    /// <summary>A <c>/claude</c> chat: a program without a screen. It comes back as its conversation, never as a terminal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Chat { get; init; }
    /// <summary>It ended by itself, at this time. A computer going down ends the shells before the server that watches them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? EndedAt { get; init; }
    /// <summary>The terminal whose saved screen (<see cref="RestartScreens"/>) stands for this one's until it has a file of its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ScreenOf { get; init; }

    private const int MaxName = 200;
    private const int MaxId = 256;

    /// <summary>
    /// From the one description of a terminal (<see cref="ProcessRpcHandler.DescribeForHandover"/>, which the crash note and a
    /// live upgrade carry). Copied field by field: that one also holds tokens, a screen and an unsent line, which must not reach a disk.
    /// </summary>
    internal static RestartEntry Of(HandedProcess p, string? folder, string? name, ManagedProcess.FrontProgram? running, string? conversation)
    {
        var shell = PlainShell.Is(p.Command, p.Args);
        // A shell started from a shell opens as one: nothing to run again.
        var line = shell && running is { } r && !PlainShell.Is(r.Argv[0], [.. r.Argv.Skip(1)]) ? RestartCommandLine.Of(r.Argv) : null;
        return new()
        {
            Started = RestartCommandLine.Of([p.Command, .. p.Args]),
            Shell = shell,
            Running = running is { Partial: true } ? line?.WithoutArguments() : line,
            Folder = RestartCommandLine.Text(folder, ShutdownLedger.MaxCwdChars),
            StartedIn = RestartCommandLine.Text(p.LaunchCwd, ShutdownLedger.MaxCwdChars),
            Name = RestartCommandLine.Text(name, MaxName),
            SessionManagerId = RestartCommandLine.Text(p.SessionManagerId, MaxId),
            Pane = p.PaneNumber,
            PaneWindow = p.PaneWindow,
            Conversation = RestartCommandLine.Text(conversation, MaxId),
        };
    }

    internal static RestartEntry OfChat(string conversation) => new() { Conversation = RestartCommandLine.Text(conversation, MaxId) };
}

/// <summary>Work an earlier server recorded that no server has now, and why it is gone.</summary>
/// <param name="Cause">One of <see cref="LossCauses"/>.</param>
/// <param name="RestartedAt">When the computer started again, when that is what ended it.</param>
internal sealed record LostWork(RestartEntry Entry, string Cause, DateTimeOffset? RestartedAt)
{
    /// <summary>The computer, or the sign-in, that ran it is over (<see cref="BootIdentity.EndedEverything"/>).</summary>
    public bool EndedEverything { get; init; }

    /// <summary>
    /// The folder to open it in, instead of the one a window asked for: where the user was, when the window only named where
    /// the terminal was first started (or nothing). A folder the user chose in the window is theirs; after a restart of the
    /// computer the window was told the folder (<see cref="LostWorkAnswer"/>), so the one it names is always that.
    /// </summary>
    internal string? FolderInsteadOf(string? asked) =>
        // Claude finds a conversation by the folder it was started in.
        Entry.Chat ? null : string.IsNullOrEmpty(asked) || !EndedEverything && Entry.StartedIn is { } started && SamePath(asked, started) ? Entry.Folder : null;

    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>
/// What runs on this server, kept on disk while nothing is wrong (docs/design/windows-local-persistence.md §6.1): a power
/// cut or a forced restart gives no notice, so what is not written by then is lost. Each server writes only its own part of
/// the file, read again under a lock file for every change, because two can run on one data folder (statewalk model
/// restart-record-writers). What the part of a server that is gone names is lost, and is told as a fact. Nothing here starts anything.
/// <para>
/// A stop that was announced, and every orderly end, is the <see cref="ShutdownLedger"/>'s. Where both know a terminal the
/// ledger answers (<paramref name="ledgerHas"/>), and a restart takes the terminal from both, so one is never started twice.
/// </para>
/// <para>
/// The file holds command lines. It is the owner's alone, holds no line that looks like it carries a secret
/// (<see cref="RestartCommandLine"/>), and none of its content is ever logged.
/// </para>
/// </summary>
/// <param name="ledgerHas">Whether the ledger answers for an id.</param>
/// <param name="isLive">Whether this server runs it: then nobody lost it, whoever recorded it.</param>
/// <param name="pid">The process this server is; null when the file is not to say.</param>
/// <param name="mayRun">Whether it may still run somewhere this server has not reached yet: it is not told as lost, and stays recorded.</param>
internal sealed class RestartRecord(string path, Func<string, bool> ledgerHas, Func<string, bool> isLive, Func<string, bool>? mayRun = null, string? instanceId = null,
    BootIdentity? boot = null, TimeProvider? time = null, DiskSpaceGuard? space = null, int? pid = null)
{
    internal const string FileName = "restart-record.json";
    internal const int MaxEntries = 512;
    internal const int MaxServers = 8;
    /// <summary>Longer than the ledger's: nothing in it runs by itself, and a computer can stay off for a holiday.</summary>
    internal static readonly TimeSpan Ttl = TimeSpan.FromDays(30);
    /// <summary>How long a terminal that ended by itself is kept, in case the computer was on its way down.</summary>
    internal static readonly TimeSpan EndedGrace = TimeSpan.FromSeconds(30);

    /// <summary>An idle server says once a day that its part still stands, or it would expire under it.</summary>
    internal static readonly TimeSpan Refresh = TimeSpan.FromDays(1);
    /// <summary>A holder of the lock file writes one small file.</summary>
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly long? _started = pid is { } p ? LocalServerDiscovery.ProcessStartTicks(p) : null;
    private readonly string _instance = instanceId ?? SessionServer.InstanceId;
    private readonly BootIdentity _boot = boot ?? BootIdentity.Current;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DiskSpaceGuard _space = space ?? new(path, DiskSpaceGuard.HostFloor, "restart record writes");
    /// <summary>Closed or started again, and not known to be out of the file yet: a pass that read them before must not bring them back.</summary>
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    /// <summary>The terminals that show the saved lines of an earlier one, by their id, until they have a file of their own.</summary>
    private readonly Dictionary<string, string> _shows = new(StringComparer.Ordinal);
    /// <summary>Lost terminals the user closed, until the file on disk does not name them any more.</summary>
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    /// <summary>The file as last read, and which file that was. Another server may write it at any time.</summary>
    private Dictionary<string, Server>? _servers;
    private (DateTime At, long Length)? _read;
    private string? _written;
    private bool _failing;

    /// <summary>What one server recorded.</summary>
    internal sealed class Server
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BootIdentity? Boot { get; set; }
        public DateTimeOffset WrittenAt { get; set; }
        /// <summary>The process that wrote it, and when that started (UTC ticks): while it runs, its work is not lost.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Pid { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Started { get; set; }
        public Dictionary<string, RestartEntry> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    internal static RestartRecord In(string dataDirectory, Func<string, bool> ledgerHas, Func<string, bool> isLive, Func<string, bool> mayRun) =>
        new(Path.Combine(dataDirectory, FileName), ledgerHas, isLive, mayRun, pid: Environment.ProcessId);

    /// <summary>Everything that runs here now. Writes only when that changed.</summary>
    /// <param name="hasScreen">Whether a terminal's own screen is saved, so that no earlier terminal's stands for it any more.</param>
    /// <returns>Every terminal the file on disk leads to, those whose saved screen stands for another among them. When it could not be written, what it led to
    /// before as well as what it would have; null when it could not be read.</returns>
    public IReadOnlySet<string>? Write(IReadOnlyDictionary<string, RestartEntry> running, Func<string, bool>? hasScreen = null)
    {
        lock (_gate)
        {
            using var held = LockFile();
            if (held is null || Load(fresh: true) is not { } servers) return null;
#if STATEWALK_SEAMS
            StatewalkSeams.At("restart-record.read");
#endif
            var onDisk = LedTo(servers);
            DropDismissedLocked(servers);
            var now = _time.GetUtcNow();
            servers.TryGetValue(_instance, out var before);
            var entries = new Dictionary<string, RestartEntry>(StringComparer.Ordinal);
            // In the order of their ids: the same facts must be the same text, or an idle server writes for ever.
            foreach (var (id, entry) in running.OrderBy(e => e.Key, StringComparer.Ordinal))
                if (entries.Count < MaxEntries && !_closed.Contains(id)) entries[id] = entry with { ScreenOf = ScreenOfLocked(servers, id, hasScreen) };
            foreach (var (id, was) in before?.Entries ?? [])
            {
                if (running.ContainsKey(id) || _closed.Contains(id) || entries.Count >= MaxEntries) continue;
                var ended = was.EndedAt ?? now;
                if (now - ended <= EndedGrace) entries[id] = was with { EndedAt = ended };
            }
            foreach (var (instance, server) in servers.ToList())
            {
                if (instance == _instance) continue;
                // Taken over by this server (a live upgrade, a crash the terminals outlived): recorded as its own above.
                foreach (var id in server.Entries.Keys.Where(id => _closed.Contains(id) || isLive(id)).ToList()) server.Entries.Remove(id);
                if (server.Entries.Count == 0 || now - server.WrittenAt > Ttl && !StillRuns(server)) servers.Remove(instance);
            }
            foreach (var oldest in servers.Where(s => s.Key != _instance && !StillRuns(s.Value)).OrderByDescending(s => s.Value.WrittenAt).Skip(MaxServers - 1).ToList())
                servers.Remove(oldest.Key);

            if (entries.Count == 0) servers.Remove(_instance);
            else if (before is null || now - before.WrittenAt > Refresh || !Same(before.Entries, entries))
                servers[_instance] = new() { Boot = _boot, WrittenAt = now, Pid = pid, Started = _started, Entries = entries };
            var saved = false;
            if (!_space.HasRoom(out var note)) _servers = null;
            else if (saved = Save(servers))
            {
                _closed.RemoveWhere(id => !running.ContainsKey(id));
                foreach (var gone in _shows.Keys.Where(id => !entries.ContainsKey(id) || hasScreen?.Invoke(id) == true).ToList()) _shows.Remove(gone);
                _dismissed.Clear();
            }
            if (note is not null) ServerLog.Log("restart-record: " + note);
            var leadsTo = LedTo(servers);
            if (!saved) leadsTo.UnionWith(onDisk);
            return leadsTo;
        }
    }

    private static HashSet<string> LedTo(Dictionary<string, Server> servers) =>
        servers.Values.SelectMany(s => s.Entries).SelectMany(e => e.Value.ScreenOf is { } of ? [e.Key, of] : new[] { e.Key }).ToHashSet(StringComparer.Ordinal);

    private string? ScreenOfLocked(Dictionary<string, Server> servers, string id, Func<string, bool>? hasScreen) =>
        hasScreen?.Invoke(id) == true ? null : _shows.TryGetValue(id, out var shown) ? shown : servers.Values.Select(s => s.Entries.GetValueOrDefault(id)?.ScreenOf).FirstOrDefault(of => of is not null);

    /// <summary>A terminal or chat an earlier server recorded and nothing runs now; null when there is no such record, or the ledger has it.</summary>
    public LostWork? Peek(string id)
    {
        lock (_gate)
        {
            if (isLive(id) || mayRun?.Invoke(id) == true || ledgerHas(id) || _closed.Contains(id) || _dismissed.Contains(id) || Load() is not { } servers) return null;
            foreach (var (instance, server) in servers.OrderByDescending(s => s.Value.WrittenAt))
            {
                if (instance == _instance || !server.Entries.TryGetValue(id, out var entry)) continue;
                if (StillRuns(server) || _time.GetUtcNow() - server.WrittenAt > Ttl) return null;
                var cause = BootIdentity.CauseOf(server.Boot, _boot);
                // It ended while the computer ran on: that was its own end, not a loss.
                if (entry.EndedAt is not null && !BootIdentity.EndedEverything(server.Boot, _boot)) return null;
                return new(entry, cause, cause == LossCauses.Machine ? _boot.At : null) { EndedEverything = BootIdentity.EndedEverything(server.Boot, _boot) };
            }
            return null;
        }
    }

    /// <summary>The terminal whose saved screen stood for <paramref name="id"/> when its server ended, whoever answers for it now.</summary>
    public string? ScreenOf(string id)
    {
        lock (_gate) return Load() is { } servers ? ScreenOfLocked(servers, id, hasScreen: null) : null;
    }

    /// <summary>
    /// It is back as <paramref name="now"/>. In one write the file stops naming the lost terminal and names the new one, with
    /// what was known of the lost one until the next pass describes it: at no moment does it name both, or neither.
    /// </summary>
    /// <param name="screenOf">The terminal whose saved screen the new one shows, when it shows one.</param>
    /// <param name="described">What the new one is. Written when nothing here was known of the lost one, which an update of BeagleTerm
    /// can leave in the shutdown ledger alone: until the next pass only this leads to the saved screen (statewalk model restart-screen).</param>
    public void MoveTo(string id, string now, string? screenOf, RestartEntry? described = null)
    {
        lock (_gate)
        {
            _closed.Add(id);
            // Kept here too: should the file not be written now, the next pass still names what the new terminal shows.
            if (screenOf is not null && !_closed.Contains(now)) _shows[now] = screenOf;
            using var held = LockFile();
            if (held is null || Load(fresh: true) is not { } servers) return;
            var was = servers.OrderByDescending(s => s.Value.WrittenAt).Select(s => s.Value.Entries.GetValueOrDefault(id)).FirstOrDefault(e => e is not null) ?? described;
            if (was is null) return;
            foreach (var server in servers.Values) server.Entries.Remove(id);
            foreach (var empty in servers.Where(s => s.Key != _instance && s.Value.Entries.Count == 0).ToList()) servers.Remove(empty.Key);
            if (!servers.TryGetValue(_instance, out var mine)) servers[_instance] = mine = new() { Boot = _boot, Pid = pid, Started = _started };
            mine.WrittenAt = _time.GetUtcNow();
            if (!_closed.Contains(now))
                mine.Entries[now] = (mine.Entries.GetValueOrDefault(now) ?? was) with { EndedAt = null, ScreenOf = screenOf };
            if (mine.Entries.Count == 0) servers.Remove(_instance);
            Save(servers);
        }
    }

    /// <summary>It is back, or the user closed it: no part of the file names it any more.</summary>
    /// <returns>The terminal whose saved screen stood for it, which nothing leads to now either.</returns>
    public string? Forget(string id)
    {
        lock (_gate)
        {
            // Whether or not it still runs: on its way out it does not, and the pass that saw it running writes after this.
            _closed.Add(id);
            using var held = LockFile();
            _shows.Remove(id, out var shown);
            if (held is null || Load(fresh: true) is not { } servers) return shown;
            var screenOf = shown ?? ScreenOfLocked(servers, id, hasScreen: null);
            var had = false;
            foreach (var server in servers.Values) had |= server.Entries.Remove(id);
            foreach (var empty in servers.Where(s => s.Value.Entries.Count == 0).ToList()) servers.Remove(empty.Key);
            // Room or not: this makes the file smaller, and what the user closed must not stay in it. A failure is made good by the next pass.
            if (had) Save(servers);
            return screenOf;
        }
    }

    /// <summary>
    /// The user closed a terminal that is lost: it goes from what servers that are gone recorded. Nothing happens when no such
    /// part names it. It may have been reopened, and then its record is the new terminal's; or it ended a moment ago on this
    /// server, which may be the computer going down.
    /// </summary>
    /// <returns>Whose saved screens go with it: its own, and the one that stood for it. None when it was not recorded as lost.</returns>
    public IReadOnlyCollection<string> ForgetLost(string id)
    {
        lock (_gate)
        {
            if (isLive(id) || mayRun?.Invoke(id) == true || _closed.Contains(id)) return [];
            // Until it is out of the file on disk: a pass makes good what fails here.
            _dismissed.Add(id);
            using var held = LockFile();
            if (held is null || Load(fresh: true) is not { } servers) return [];
            var gone = DropDismissedLocked(servers);
            if (gone.Count == 0 || Save(servers)) _dismissed.Clear();
            return gone;
        }
    }

    private HashSet<string> DropDismissedLocked(Dictionary<string, Server> servers)
    {
        var gone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (instance, server) in servers.ToList())
        {
            if (_dismissed.Count == 0 || instance == _instance || StillRuns(server)) continue;
            foreach (var id in _dismissed)
            {
                if (!server.Entries.Remove(id, out var entry)) continue;
                gone.Add(id);
                if (entry.ScreenOf is { } of) gone.Add(of);
            }
            if (server.Entries.Count == 0) servers.Remove(instance);
        }
        return gone;
    }

    /// <summary>The server that wrote this part runs beside this one, on the same data folder: nobody lost its work.</summary>
    private bool StillRuns(Server server)
    {
        // This process's own number in another server's part is an old one, given out again.
        return server.Pid is { } id && id != pid && BootIdentity.CauseOf(server.Boot, _boot) != LossCauses.Machine && StillRuns(id, server.Started);
    }

    /// <summary>The server of this process number, started then, still runs. One that can't be looked at counts as running.</summary>
    internal static bool StillRuns(int pid, long? started)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return LocalServerDiscovery.IsRecordedProcess(process, started);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        // It is there and cannot be looked at: not proven to be gone.
        catch (Exception) { return true; }
    }

    /// <summary>One server at a time reads the file, changes it and writes it back. Null when another holds it too long: the next pass tries again.</summary>
    private FileStream? LockFile()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException) when (sw.Elapsed < LockWait) { Thread.Sleep(20); }
            catch (Exception ex)
            {
                Failed("another server holds it, or its folder cannot be written", ex);
                return null;
            }
        }
    }

    private static bool Same(Dictionary<string, RestartEntry> a, Dictionary<string, RestartEntry> b) =>
        JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    /// <summary>The file's servers; null when it cannot be read now, and must then not be written over either.</summary>
    /// <param name="fresh">For a change, under the lock file: not from what was read before, however alike the file looks.</param>
    private Dictionary<string, Server>? Load(bool fresh = false)
    {
        try
        {
            var file = new FileInfo(path);
            (DateTime, long)? now = file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
            if (!fresh && _servers is not null && _read == now) return _servers;
            (_servers, _written, _read) = (null, null, now);
            if (now is null) return _servers = new(StringComparer.Ordinal);
            var text = File.ReadAllText(path);
            _servers = new(JsonSerializer.Deserialize<Dictionary<string, Server>>(text) ?? [], StringComparer.Ordinal);
            foreach (var bad in _servers.Where(s => s.Value?.Entries is null || s.Value.Entries.Values.Any(e => e is null)).ToList()) _servers.Remove(bad.Key);
            _written = text;
            return _servers;
        }
        catch (JsonException)
        {
            // A look only: whoever changes the file next, under the lock, sets it aside.
            if (!fresh) return null;
            // Set aside, not deleted: it is the only trace of what ran. One is kept.
            try { File.Move(path, path + ".damaged", overwrite: true); }
            catch (Exception ex)
            {
                Failed("a damaged file could not be set aside", ex);
                return null;
            }
            ServerLog.Log("restart-record: the file was damaged; set aside, starting a new one");
            return _servers = new(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Failed("not read", ex);
            return null;
        }
    }

    /// <returns>The file on disk says what <paramref name="servers"/> does.</returns>
    private bool Save(Dictionary<string, Server> servers)
    {
        var tmp = path + ".tmp";
        try
        {
            if (servers.Count == 0)
            {
                File.Delete(path);
                _written = null;
                (_failing, _servers) = (false, null);
                return true;
            }
            var text = JsonSerializer.Serialize(servers);
            if (text == _written) return true;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            OwnerOnlyFile.WriteAllText(tmp, text, flushToDisk: true);
            if (File.ReadAllText(tmp) != text) throw new IOException("the staged file does not read back");
            File.Move(tmp, path, overwrite: true);
            (_written, _servers) = (text, null);
            if (_failing) ServerLog.Log("restart-record: saved again");
            _failing = false;
            return true;
        }
        catch (Exception ex)
        {
            _servers = null;
            // The file before it stands, a little out of date; the next pass tries again.
            Failed("not saved", ex);
            try { File.Delete(tmp); } catch (Exception) { /* written over by the next try */ }
            return false;
        }
    }

    /// <summary>Said once until it works again: a pass comes every minute.</summary>
    private void Failed(string what, Exception ex)
    {
        if (!_failing) ServerLog.Log($"restart-record: {what} ({ex.GetType().Name})");
        _failing = true;
    }
}
