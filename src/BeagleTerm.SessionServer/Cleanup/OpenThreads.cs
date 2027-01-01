using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>It is not known which threads somebody uses, so each may be one. The message says why, for a person.</summary>
internal sealed class ThreadsUnknownException(string why, Exception? inner = null) : Exception(why, inner);

/// <summary>The Claude threads somebody uses or can take up where a panel stands: by their ids, and whole project folders where one does not say which it is.</summary>
internal sealed class ThreadsInUse
{
    /// <summary>Claude Code shortens the name of a long folder, and the beginning stays.</summary>
    private const int FolderName = 200;

    public HashSet<string> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    public bool HasId(IEnumerable<string> ids) => ids.Any(Ids.Contains);
    public bool HasFolder(string projectFolder) => _folders.Contains(Cut(projectFolder));

    public void AddFolder(string cwd)
    {
        _folders.Add(Cut(ClaudeSessionDirectory.Encode(cwd)));
        _folders.Add(Cut(ClaudeSessionDirectory.Encode(RepoPaths.RealPath(cwd))));
    }

    /// <summary>A thread by its id, or by the folder it runs in.</summary>
    public void Add(IReadOnlyCollection<string> ids, params IEnumerable<string?> cwds)
    {
        var folders = cwds.Where(c => !string.IsNullOrEmpty(c)).ToList();
        if (ids.Count == 0 && folders.Count == 0) throw new ThreadsUnknownException("a record names neither its thread nor its folder");
        Ids.UnionWith(ids);
        if (ids.Count == 0) foreach (var folder in folders) AddFolder(folder!);
    }

    private static string Cut(string name) => name.Length > FolderName ? name[..FolderName] : name;
}

/// <summary>Where one instance of BeagleTerm on this host keeps its records.</summary>
internal sealed record RecordsPlace(string Data, string? Transcripts);

/// <summary>
/// Finds the threads in use (<see cref="ThreadsInUse"/>) from what runs, from Claude Code's session files, and from what BeagleTerm
/// keeps on disk of its panels: a thread whose process is gone is still in use while its chat or terminal stands in a window or can be
/// brought back. Of every instance on this host, since each can show the same threads. What is unknown here is
/// <see cref="ThreadsUnknownException"/>, never "not in use".
/// </summary>
internal sealed class OpenThreads(Func<IReadOnlyList<RecordsPlace>> places, Func<IReadOnlyList<string>> configFolders)
{
    /// <summary>The kinds of record a panel's thread is in, as <see cref="TranscriptStore"/> files them.</summary>
    private const string Resume = ProgramResumeStore.Kind, Pipes = ChatRecord.ClaudeKind, Acp = ChatRecord.AcpKind, Queue = ChatQueueStore.Kind, Threads = ChatThreadStore.Kind;
    /// <summary>Those that name no panel's thread, or name threads that have none any more.</summary>
    private static readonly HashSet<string> Others = [ConsoleProcess.TranscriptKind, LegacyCopilotTranscripts.TranscriptKind, "claude-account", ClaudeConversationLinks.Kind];

    /// <summary>What a chat's stream named, for as long as its file stays the same.</summary>
    private readonly Dictionary<string, (FileFacts At, IReadOnlyCollection<string> Ids)> _streams = new(StringComparer.Ordinal);

    /// <summary>Of every instance on this host: its data folder is the default one's, or in <c>instances</c> there.</summary>
    public static OpenThreads OfThisHost()
    {
        return new OpenThreads(
            () =>
            {
                var others = Path.Combine(BeagleTermPaths.DataDirectoryFor(null), "instances");
                string?[] names = [null, .. Directory.Exists(others) ? Directory.EnumerateDirectories(others).Select(Path.GetFileName) : []];
                return [.. names.Select(n => new RecordsPlace(BeagleTermPaths.DataDirectoryFor(n), BeagleTermPaths.TranscriptDirectoryFor(n, PathSettings.Current)))];
            },
            () => [.. ClaudeHost.Folders(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), []).Select(f => f.Dir)]);
    }

    /// <summary>The config folders of Claude Code on this host.</summary>
    public IReadOnlyList<string> ConfigFolders => configFolders();

    /// <summary>
    /// The folders that hold their transcripts, each once and by its real path: the folders of several accounts may lead to one place,
    /// and a transcript must not be judged, kept or put back by one of its names alone.
    /// </summary>
    public IReadOnlyList<string> ProjectRoots => [.. ConfigFolders.Select(ClaudeSessionDirectory.ProjectsRootIn).Where(Directory.Exists).Select(RepoPaths.RealPath).Distinct(StringComparer.Ordinal)];

    /// <summary>The Claude processes, with the thread each one's session file says it has now.</summary>
    public static IReadOnlyList<ClaudeProcess> Named(IReadOnlyList<ClaudeProcess> processes, IReadOnlyList<(int Pid, string Id)> sessions) =>
        [.. processes.Select(p => sessions.Where(s => s.Pid == p.Pid).Select(s => s.Id).ToList() is { Count: > 0 } ids ? p with { Ids = [.. p.Ids, .. ids], Named = true } : p)];

    /// <summary>Claude Code's session files: each running one, and each that ended without signing off.</summary>
    /// <exception cref="ThreadsUnknownException"/>
    public IReadOnlyList<(int Pid, string Id)> Sessions()
    {
        var found = new List<(int, string)>();
        foreach (var folder in ConfigFolders.Select(f => Path.Combine(f, "sessions")).Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    found.Add((doc.RootElement.GetProperty("pid").GetInt32(), doc.RootElement.GetProperty("sessionId").GetString()!));
                }
                catch (FileNotFoundException) { }
                catch (Exception ex) when (IsUnreadable(ex)) { throw new ThreadsUnknownException("a session file of Claude Code can't be read", ex); }
        return found;
    }

    /// <exception cref="ThreadsUnknownException"/>
    public ThreadsInUse Read(IReadOnlyList<ClaudeProcess> processes)
    {
        var sessions = Sessions();
        var use = new ThreadsInUse();
        use.Ids.UnionWith(sessions.Select(s => s.Id));
        foreach (var p in Named(processes, sessions))
        {
            use.Ids.UnionWith(p.Ids);
            if (!p.Named && p.Cwd is { } cwd) use.AddFolder(cwd);
        }
        foreach (var place in places())
            try { ReadPlace(place, use); }
            catch (Exception ex) when (IsUnreadable(ex) || ex is SqliteException) { throw new ThreadsUnknownException("BeagleTerm's record of a panel can't be read", ex); }
        return use;
    }

    private static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException;

    private void ReadPlace(RecordsPlace place, ThreadsInUse use)
    {
        if (!Directory.Exists(place.Data)) return;
        if (place.Transcripts is not { } root) throw new ThreadsUnknownException("BeagleTerm keeps no transcripts here, so it does not say which threads have a panel");
        var (known, queues) = (new HashSet<string>(StringComparer.Ordinal), new List<string>());
        foreach (var folder in Directory.Exists(root) ? Directory.EnumerateDirectories(root) : [])
        {
            var kind = Path.GetFileName(folder);
            if (Others.Contains(kind)) continue;
            if (kind is not (Resume or Pipes or Acp or Queue or Threads)) throw new ThreadsUnknownException($"a kind of record this version does not know: {kind}");
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var extension = Path.GetExtension(file);
                if (extension is ".tmp" or ".unsure") continue; // beside the file itself
                if (extension is not (".jsonl" or ".archive")) throw new ThreadsUnknownException($"a file this version does not know among the records of kind {kind}");
                try
                {
                    var key = ReadRecord(file, kind, use);
                    if (kind == Queue) queues.Add(key);
                    else known.Add(key);
                }
                catch (FileNotFoundException) { } // closed meanwhile
            }
        }
        ReadServers(place.Data, use, known);
        if (queues.Exists(q => !known.Contains(q))) throw new ThreadsUnknownException("prompts wait in a chat that no record names");
    }

    private string ReadRecord(string file, string kind, ThreadsInUse use)
    {
        using var lines = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        using var header = JsonDocument.Parse(lines.ReadLine() ?? "");
        var h = header.RootElement;
        if (h.GetProperty("beagleTranscript").GetInt32() != 1 || Said(h, "kind") != kind) throw new ThreadsUnknownException($"a record of kind {kind} in a form this version does not know");
        switch (kind)
        {
            case Threads:
                while (lines.ReadLine() is { } line)
                    if (!string.IsNullOrWhiteSpace(line))
                        using (var thread = JsonDocument.Parse(line)) use.Add([], Said(thread.RootElement, "cwd"));
                break;
            case Pipes:
                use.Add(NamedIn(file, lines), Said(h, "cwd"));
                break;
            case not Queue:
                var agent = Said(h, "agentSessionId");
                var argv = h.TryGetProperty("argv", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()) : [];
                var ids = TranscriptTrim.Uuid().Matches(string.Join(' ', argv.Append(agent))).Select(m => m.Value).ToList();
                // An agent's id of another form is no Claude thread's.
                if (ids.Count > 0 || agent is null) use.Add(ids, Said(h, "cwd"));
                break;
        }
        return Said(h, "key") ?? throw new ThreadsUnknownException($"a record of kind {kind} without its key");
    }

    private static string? Said(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The threads a chat's stream names. It is base64 of pieces that end anywhere; some lines are the server's own notes.</summary>
    private IReadOnlyCollection<string> NamedIn(string file, StreamReader lines)
    {
        if (FileFacts.Of(file) is not { } at) throw new FileNotFoundException();
        if (_streams.TryGetValue(file, out var seen) && seen.At.SameAs(at)) return seen.Ids;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rest = "";
        while (lines.ReadLine() is { } line)
        {
            if (!Base64.IsValid(line)) continue;
            rest += Encoding.Latin1.GetString(Convert.FromBase64String(line));
            for (var i = rest.IndexOf("\"session_id\"", StringComparison.Ordinal); i >= 0; i = rest.IndexOf("\"session_id\"", i + 1, StringComparison.Ordinal))
                if (TranscriptTrim.Uuid().Match(rest, i, Math.Min(60, rest.Length - i)) is { Success: true } m) ids.Add(m.Value);
            rest = rest[^Math.Min(rest.Length, 100)..];
        }
        foreach (var gone in _streams.Keys.Where(f => !File.Exists(f)).ToList()) _streams.Remove(gone);
        _streams[file] = (at, ids);
        return ids;
    }

    /// <summary>What the servers wrote down of what they ran, for after a restart or a stop, and the newest thread of each terminal.</summary>
    private static void ReadServers(string data, ThreadsInUse use, HashSet<string> known)
    {
        if (Path.Combine(data, RestartRecord.FileName) is var record && File.Exists(record))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(record));
            foreach (var server in doc.RootElement.EnumerateObject())
                foreach (var entry in server.Value.GetProperty("Entries").EnumerateObject())
                {
                    known.Add(entry.Name);
                    var e = entry.Value;
                    var ranClaude = new[] { "Started", "Running" }.Any(n => e.TryGetProperty(n, out var ran) && ran.ValueKind == JsonValueKind.Object
                        && Said(ran, "Program")?.Split('/').Any(p => p is "claude" or "claude.exe" or "claude-code") == true);
                    if (ranClaude || IsTrue(e, "Chat") || Said(e, "Conversation")?.StartsWith("claude:", StringComparison.Ordinal) == true)
                        use.Add(IdsIn(e), Said(e, "Folder"), Said(e, "StartedIn"));
                }
        }
        if (Path.Combine(data, ShutdownLedger.FileName) is var ledger && File.Exists(ledger))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(ledger));
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                known.Add(entry.Name);
                if (Said(entry.Value, "Agent") is not null || IsTrue(entry.Value, "Chat")) use.Add(IdsIn(entry.Value), Said(entry.Value, "Cwd"));
            }
        }
        if (Path.Combine(data, "posts.db") is var posts && !File.Exists(posts)) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = posts, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "select 1 from sqlite_master where name = 'agent_conversations'";
        if (command.ExecuteScalar() is null) return;
        command.CommandText = "select conversation from agent_conversations where conversation like 'claude:%'";
        using var rows = command.ExecuteReader();
        while (rows.Read()) use.Ids.UnionWith(TranscriptTrim.Uuid().Matches(rows.GetString(0)).Select(m => m.Value));

        static bool IsTrue(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static List<string> IdsIn(JsonElement e) => [.. TranscriptTrim.Uuid().Matches(e.GetRawText()).Select(m => m.Value)];
    }
}
