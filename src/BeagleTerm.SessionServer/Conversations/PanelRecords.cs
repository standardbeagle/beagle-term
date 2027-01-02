using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using BeagleTerm.Core.Utilities;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Conversations;

/// <summary>What one record on disk says of a panel: a terminal or chat that runs, or that can be brought back where it stands.</summary>
/// <param name="Place">The instance that keeps the record.</param>
/// <param name="Kind">Where it is from: one of <see cref="PanelRecords"/>' kinds.</param>
/// <param name="Process">The id of the terminal or chat; null when the record does not say it.</param>
/// <param name="Ids">The conversation ids it names, when they have Claude's form. Empty: it does not say which conversation it has.</param>
/// <param name="Folders">Where it runs.</param>
/// <param name="MayBeClaude">False: it surely has no Claude conversation.</param>
internal sealed record PanelRecord(RecordsPlace Place, string Kind, string? Process, IReadOnlyCollection<string> Ids, IReadOnlyList<string> Folders, bool MayBeClaude)
{
    /// <summary>The agent it runs, by its <see cref="AgentCatalog"/> name; null when the record does not say, or it is no agent.</summary>
    public string? Agent { get; init; }
    /// <summary>The conversation it has, named as <see cref="ConversationFollow.ConversationOf"/> does; null when the record does not say.</summary>
    public string? Conversation { get; init; }
    /// <summary>Those it had before, oldest first, as far as this record says.</summary>
    public IReadOnlyList<string> Earlier { get; init; } = [];
    /// <summary>The server that wrote the record still runs, and had it running.</summary>
    public bool Runs { get; init; }
}

/// <summary>A conversation a terminal or chat has, or had before (<see cref="AgentConversations"/>).</summary>
/// <param name="Claim">The order they were taken up in.</param>
/// <param name="Left">Its agent was ended, and did not go on to another conversation.</param>
internal sealed record TakenConversation(string Process, string Conversation, long Claim, bool Left, string? Cwd);

/// <summary>
/// The one reader of what BeagleTerm keeps on disk of its panels, of any instance and without a window: the transcript store's records,
/// what the servers wrote down for after a restart or a stop, and the newest conversation of each terminal. What it can't read is
/// <see cref="ThreadsUnknownException"/>, never a missing record.
/// </summary>
internal sealed class PanelRecords
{
    /// <summary>The kinds of record a panel's conversation is in, as <see cref="TranscriptStore"/> files them.</summary>
    public const string Resume = ProgramResumeStore.Kind, Pipes = ChatRecord.ClaudeKind, Acp = ChatRecord.AcpKind, Threads = ChatThreadStore.Kind;
    /// <summary>Those of the servers' own files: <see cref="RestartRecord"/>, <see cref="ShutdownLedger"/> and <see cref="AgentConversations"/>.</summary>
    public const string Restart = "restart", Ledger = "ledger", Conversation = "conversation";
    /// <summary>Prompts that wait: it names a chat that another record must name too.</summary>
    private const string Queue = ChatQueueStore.Kind;
    /// <summary>Those that name no panel's conversation, or name conversations that have none any more.</summary>
    private static readonly HashSet<string> Others = [ConsoleProcess.TranscriptKind, LegacyCopilotTranscripts.TranscriptKind, "claude-account", ClaudeConversationLinks.Kind];

    /// <summary>What a chat's stream named, for as long as its file stays the same.</summary>
    private readonly Dictionary<string, (StreamStamp At, IReadOnlyList<string> Ids)> _streams = new(StringComparer.Ordinal);

    /// <summary>Which file was read, and how far it was written: equal only for the same file with the same content. Asked of the open file, so on every system.</summary>
    private readonly record struct StreamStamp(string File, long Length, DateTime WrittenAt)
    {
        /// <summary>Null where the system can't tell one file from another: then it is read each time.</summary>
        public static StreamStamp? Of(FileStream stream) => OpenFileIdentity.Of(stream.SafeFileHandle) is { } file
            ? new(file, stream.Length, System.IO.File.GetLastWriteTimeUtc(stream.SafeFileHandle)) : null;
    }

    /// <summary>Of every instance on this host: its data folder is the default one's, or in <c>instances</c> there.</summary>
    public static IReadOnlyList<RecordsPlace> PlacesOfThisHost()
    {
        var others = Path.Combine(BeagleTermPaths.DataDirectoryFor(null), "instances");
        string?[] names = [null, .. Directory.Exists(others) ? Directory.EnumerateDirectories(others).Select(Path.GetFileName) : []];
        return [.. names.Select(n => new RecordsPlace(BeagleTermPaths.DataDirectoryFor(n), BeagleTermPaths.TranscriptDirectoryFor(n, PathSettings.Current)))];
    }

    /// <summary>Every record one instance keeps of its panels. The same panel can be in several.</summary>
    /// <param name="unreadable">Told why for each record that can't be read, and the others are still returned. Null: the first one throws.</param>
    /// <exception cref="ThreadsUnknownException"/>
    public IReadOnlyList<PanelRecord> Read(RecordsPlace place, Action<string>? unreadable = null)
    {
        var found = new List<PanelRecord>();
        Try(() => ReadPlace(place, found, unreadable), unreadable);
        return found;
    }

    /// <summary>Does <paramref name="read"/>; what it can't read is told, or thrown when nobody is to be told.</summary>
    internal static void Try(Action read, Action<string>? unreadable, string what = "BeagleTerm's record of a panel can't be read")
    {
        try { read(); }
        catch (Exception ex) when (IsUnreadable(ex) || ex is SqliteException or ThreadsUnknownException)
        {
            var why = ex as ThreadsUnknownException ?? new ThreadsUnknownException(what, ex);
            if (unreadable is null) throw why;
            unreadable(why.Message);
        }
    }

    public static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException;

    private void ReadPlace(RecordsPlace place, List<PanelRecord> found, Action<string>? unreadable)
    {
        if (!Directory.Exists(place.Data)) return;
        var (known, queues) = (new HashSet<string>(StringComparer.Ordinal), new List<string>());
        Try(() => ReadTranscripts(place, found, known, queues, unreadable), unreadable);
        Try(() => ReadRestart(place, found, known), unreadable);
        Try(() => ReadLedger(place, found, known), unreadable);
        Try(() => ReadConversations(place, found), unreadable);
        if (queues.Exists(q => !known.Contains(q))) throw new ThreadsUnknownException("prompts wait in a chat that no record names");
    }

    private void ReadTranscripts(RecordsPlace place, List<PanelRecord> found, HashSet<string> known, List<string> queues, Action<string>? unreadable)
    {
        if (place.Transcripts is not { } root) throw new ThreadsUnknownException("BeagleTerm keeps no transcripts here, so it does not say which threads have a panel");
        foreach (var folder in Directory.Exists(root) ? Directory.EnumerateDirectories(root) : [])
        {
            var kind = Path.GetFileName(folder);
            if (Others.Contains(kind)) continue;
            Try(() => ReadKind(place, folder, kind, found, known, queues, unreadable), unreadable);
        }
    }

    private void ReadKind(RecordsPlace place, string folder, string kind, List<PanelRecord> found, HashSet<string> known, List<string> queues, Action<string>? unreadable)
    {
        if (kind is not (Resume or Pipes or Acp or Queue or Threads)) throw new ThreadsUnknownException($"a kind of record this version does not know: {kind}");
        // By name: the older part of a stream (.archive) comes before the newer one.
        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
            Try(() =>
            {
                var extension = Path.GetExtension(file);
                if (extension is ".tmp" or ".unsure") return; // beside the file itself
                if (extension is not (".jsonl" or ".archive")) throw new ThreadsUnknownException($"a file this version does not know among the records of kind {kind}");
                try
                {
                    var key = ReadRecord(place, file, kind, found);
                    if (kind == Queue) queues.Add(key);
                    else known.Add(key);
                }
                catch (FileNotFoundException) { } // closed meanwhile
            }, unreadable);
    }

    /// <returns>The key the file is kept under.</returns>
    private string ReadRecord(RecordsPlace place, string file, string kind, List<PanelRecord> found)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var lines = new StreamReader(stream);
        using var header = JsonDocument.Parse(lines.ReadLine() ?? "");
        var h = header.RootElement;
        if (h.GetProperty("beagleTranscript").GetInt32() != 1 || Said(h, "kind") != kind) throw new ThreadsUnknownException($"a record of kind {kind} in a form this version does not know");
        var key = Said(h, "key") ?? throw new ThreadsUnknownException($"a record of kind {kind} without its key");
        switch (kind)
        {
            case Threads:
                while (lines.ReadLine() is { } line)
                    if (!string.IsNullOrWhiteSpace(line))
                        using (var thread = JsonDocument.Parse(line)) found.Add(new(place, kind, Said(thread.RootElement, "chatId"), [], Folders(Said(thread.RootElement, "cwd")), true) { Agent = Claude });
                break;
            case Pipes:
                var named = NamedIn(file, StreamStamp.Of(stream), lines);
                found.Add(new(place, kind, key, named, Folders(Said(h, "cwd")), true)
                {
                    Agent = Claude, Conversation = named.Count > 0 ? ClaudeConversation(named[^1]) : null, Earlier = [.. named.SkipLast(1).Select(ClaudeConversation)],
                });
                break;
            case not Queue:
                var agent = Said(h, "agentSessionId");
                var argv = h.TryGetProperty("argv", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList() : [];
                var ids = IdsIn(string.Join(' ', argv.Append(agent)));
                var (program, conversation) = AgentOf(new ResumeCommand(argv, Said(h, "cwd"))
                {
                    Kind = kind == Acp ? ResumeKinds.Acp : Said(h, "resumeKind") ?? ResumeKinds.Argv, AgentSessionId = agent, Command = Said(h, "command"),
                });
                // An agent's id of another form is no Claude thread's.
                found.Add(new(place, kind, key, ids, Folders(Said(h, "cwd")), ids.Count > 0 || agent is null) { Agent = program, Conversation = conversation });
                break;
        }
        return key;
    }

    internal const string Claude = "claude";
    private static string ClaudeConversation(string id) => LedgerKinds.Conversation(Claude, id.ToLowerInvariant());

    /// <summary>The agent a resume record starts again, and its conversation; each null when the record does not say.</summary>
    internal static (string? Agent, string? Conversation) AgentOf(ResumeCommand command)
    {
        var now = command.ForCurrentLaunch();
        return (now.Kind == ResumeKinds.Acp ? AgentOverAcp(now.Command) : ProgramOf(now.Argv.FirstOrDefault()), ConversationFollow.ConversationOf(now));
    }

    /// <summary>The agent a program is, by its path or name; null for any other program.</summary>
    internal static string? ProgramOf(string? program) => AgentCatalog.Find(ActivityClassifier.ProgramName(program))?.Program;

    private static string AgentOverAcp(string? command)
    {
        // Without its command it is not known: a launch would take the default one, which says nothing of this chat.
        if (string.IsNullOrWhiteSpace(command)) return AgentCatalog.AcpChat.Program;
        try
        {
            var launch = BeagleTerm.Acp.AcpService.ResolveAgent(command);
            return ProgramOf(launch.Command) ?? AgentCatalog.Find(launch.Agent?.Id)?.Program ?? AgentCatalog.AcpChat.Program;
        }
        catch (BeagleTerm.Acp.AcpUserFacingException) { return AgentCatalog.AcpChat.Program; }
    }

    private static string? AgentIn(string? conversation) => conversation?.Split(':')[0] is (Claude or "acp") and var kind ? kind : null;

    /// <summary>The conversations a chat's stream names, in the order it last named them. It is base64 of pieces that end anywhere; some lines are the server's own notes.</summary>
    private IReadOnlyList<string> NamedIn(string file, StreamStamp? at, StreamReader lines)
    {
        if (at is not null && _streams.TryGetValue(file, out var seen) && seen.At == at) return seen.Ids;
        var ids = new List<string>();
        var rest = "";
        while (lines.ReadLine() is { } line)
        {
            if (!Base64.IsValid(line)) continue;
            rest += Encoding.Latin1.GetString(Convert.FromBase64String(line));
            for (var i = rest.IndexOf("\"session_id\"", StringComparison.Ordinal); i >= 0; i = rest.IndexOf("\"session_id\"", i + 1, StringComparison.Ordinal))
                if (TranscriptTrim.Uuid().Match(rest, i, Math.Min(60, rest.Length - i)) is { Success: true } m && (ids.Count == 0 || !ids[^1].Equals(m.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    ids.RemoveAll(id => id.Equals(m.Value, StringComparison.OrdinalIgnoreCase));
                    ids.Add(m.Value);
                }
            rest = rest[^Math.Min(rest.Length, 100)..];
        }
        foreach (var gone in _streams.Keys.Where(f => !File.Exists(f)).ToList()) _streams.Remove(gone);
        if (at is { } read) _streams[file] = (read, ids);
        return ids;
    }

    /// <summary>What the servers wrote down of what they run, in case they end without notice.</summary>
    private static void ReadRestart(RecordsPlace place, List<PanelRecord> found, HashSet<string> known)
    {
        var file = Path.Combine(place.Data, RestartRecord.FileName);
        if (!File.Exists(file)) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var server in doc.RootElement.EnumerateObject())
        {
            var runs = server.Value.TryGetProperty("Pid", out var pid) && pid.TryGetInt32(out var number)
                && RestartRecord.StillRuns(number, server.Value.TryGetProperty("Started", out var started) && started.TryGetInt64(out var ticks) ? ticks : null);
            foreach (var entry in server.Value.GetProperty("Entries").EnumerateObject())
            {
                known.Add(entry.Name);
                var e = entry.Value;
                var ranClaude = new[] { "Started", "Running" }.Any(n => e.TryGetProperty(n, out var ran) && ran.ValueKind == JsonValueKind.Object
                    && Said(ran, "Program")?.Split('/').Any(p => p is "claude" or "claude.exe" or "claude-code") == true);
                var conversation = Said(e, "Conversation");
                found.Add(new(place, Restart, entry.Name, IdsIn(e.GetRawText()), Folders(Said(e, "Folder"), Said(e, "StartedIn")),
                    ranClaude || IsTrue(e, "Chat") || conversation?.StartsWith("claude:", StringComparison.Ordinal) == true)
                {
                    Agent = AgentIn(conversation) ?? ProgramOf(Program(e, "Running")) ?? ProgramOf(Program(e, "Started")), Conversation = conversation,
                    Runs = runs && !e.TryGetProperty("EndedAt", out _),
                });
            }
        }

        static string? Program(JsonElement e, string name) => e.TryGetProperty(name, out var line) && line.ValueKind == JsonValueKind.Object ? Said(line, "Program") : null;
    }

    /// <summary>What an announced stop cut off.</summary>
    private static void ReadLedger(RecordsPlace place, List<PanelRecord> found, HashSet<string> known)
    {
        var file = Path.Combine(place.Data, ShutdownLedger.FileName);
        if (!File.Exists(file)) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            known.Add(entry.Name);
            var (e, waiting) = (entry.Value, WaitingIn(entry.Value));
            var cutOff = new PanelRecord(place, Ledger, entry.Name, IdsIn(e.GetRawText()), Folders(Said(e, "Cwd")), Said(e, "Agent") is not null || IsTrue(e, "Chat"))
            {
                Agent = AgentIn(Said(e, "Conversation")) ?? ProgramOf(Said(e, "Agent")), Conversation = Said(e, "Conversation") ?? waiting.FirstOrDefault(),
            };
            found.Add(cutOff);
            found.AddRange(waiting.Where(w => w != cutOff.Conversation).Select(w => cutOff with { Conversation = w }));
        }
    }

    /// <summary>The conversations whose resume lines wait for one shell, the next one first.</summary>
    private static List<string> WaitingIn(JsonElement entry)
    {
        var (found, line, next) = (new List<string>(), "ShellResume", (JsonElement?)entry);
        while (next is { ValueKind: JsonValueKind.Object } e)
        {
            if (e.TryGetProperty(line, out var argv) && argv.ValueKind == JsonValueKind.Array
                && ConversationFollow.ConversationOf(new ResumeCommand([.. argv.EnumerateArray().Select(a => a.GetString() ?? "")], null)) is { } conversation) found.Add(conversation);
            (line, next) = ("Argv", e.TryGetProperty("Then", out var then) ? then : null);
        }
        return found;
    }

    /// <summary>Every conversation one instance's terminals and chats have or had, those of closed ones among them.</summary>
    public static IReadOnlyList<TakenConversation> Taken(RecordsPlace place)
    {
        var found = new List<TakenConversation>();
        if (!File.Exists(Path.Combine(place.Data, PostsFile))) return found;
        using var db = OpenToRead(Path.Combine(place.Data, PostsFile));
        foreach (var table in new[] { "past_conversations", "agent_conversations" })
        {
            using var command = db.CreateCommand();
            command.CommandText = $"select 1 from sqlite_master where name = '{table}'";
            if (command.ExecuteScalar() is null) continue;
            command.CommandText = $"select process, conversation, claim, left_it, cwd from {table}";
            using var rows = command.ExecuteReader();
            while (rows.Read())
                if (rows.GetString(1) is var conversation && !conversation.StartsWith(AgentConversations.UnknownPrefix, StringComparison.Ordinal))
                    found.Add(new(rows.GetString(0), conversation, rows.GetInt64(2), rows.GetInt64(3) != 0, rows.IsDBNull(4) ? null : rows.GetString(4)));
        }
        return found;
    }

    /// <summary>The terminals that took a lost one's place, by that one's id.</summary>
    public static IReadOnlyDictionary<string, string> Places(RecordsPlace place)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(Path.Combine(place.Data, PostsFile))) return found;
        using var db = OpenToRead(Path.Combine(place.Data, PostsFile));
        using var command = db.CreateCommand();
        command.CommandText = "select 1 from sqlite_master where name = 'continued_terminals'";
        if (command.ExecuteScalar() is null) return found;
        command.CommandText = "select lost, by_process from continued_terminals";
        using var rows = command.ExecuteReader();
        while (rows.Read()) found[rows.GetString(0)] = rows.GetString(1);
        return found;
    }

    private const string PostsFile = "posts.db";

    internal static SqliteConnection OpenToRead(string file)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    /// <summary>The newest conversation of each terminal.</summary>
    private static void ReadConversations(RecordsPlace place, List<PanelRecord> found)
    {
        var file = Path.Combine(place.Data, PostsFile);
        if (!File.Exists(file)) return;
        using var db = OpenToRead(file);
        using var command = db.CreateCommand();
        command.CommandText = "select 1 from sqlite_master where name = 'agent_conversations'";
        if (command.ExecuteScalar() is null) return;
        command.CommandText = "select process, conversation from agent_conversations";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var (process, conversation) = (rows.GetString(0), rows.GetString(1));
            var ids = conversation.StartsWith("claude:", StringComparison.OrdinalIgnoreCase) ? IdsIn(conversation) : [];
            found.Add(new(place, Conversation, process, ids, [], ids.Count > 0));
        }
    }

    private static string? Said(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool IsTrue(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static List<string> IdsIn(string text) => [.. TranscriptTrim.Uuid().Matches(text).Select(m => m.Value)];
    private static string[] Folders(params IEnumerable<string?> folders) => [.. folders.OfType<string>().Where(f => f.Length > 0)];
}
