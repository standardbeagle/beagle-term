using System.Buffers.Text;
using System.Text;
using System.Text.Json;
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
internal sealed record PanelRecord(RecordsPlace Place, string Kind, string? Process, IReadOnlyCollection<string> Ids, IReadOnlyList<string> Folders, bool MayBeClaude);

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
    private readonly Dictionary<string, (FileFacts At, IReadOnlyCollection<string> Ids)> _streams = new(StringComparer.Ordinal);

    /// <summary>Of every instance on this host: its data folder is the default one's, or in <c>instances</c> there.</summary>
    public static IReadOnlyList<RecordsPlace> PlacesOfThisHost()
    {
        var others = Path.Combine(BeagleTermPaths.DataDirectoryFor(null), "instances");
        string?[] names = [null, .. Directory.Exists(others) ? Directory.EnumerateDirectories(others).Select(Path.GetFileName) : []];
        return [.. names.Select(n => new RecordsPlace(BeagleTermPaths.DataDirectoryFor(n), BeagleTermPaths.TranscriptDirectoryFor(n, PathSettings.Current)))];
    }

    /// <summary>Every record one instance keeps of its panels. The same panel can be in several.</summary>
    /// <exception cref="ThreadsUnknownException"/>
    public IReadOnlyList<PanelRecord> Read(RecordsPlace place)
    {
        try { return ReadPlace(place); }
        catch (Exception ex) when (IsUnreadable(ex) || ex is SqliteException) { throw new ThreadsUnknownException("BeagleTerm's record of a panel can't be read", ex); }
    }

    public static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException;

    private List<PanelRecord> ReadPlace(RecordsPlace place)
    {
        var found = new List<PanelRecord>();
        if (!Directory.Exists(place.Data)) return found;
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
                    var key = ReadRecord(place, file, kind, found);
                    if (kind == Queue) queues.Add(key);
                    else known.Add(key);
                }
                catch (FileNotFoundException) { } // closed meanwhile
            }
        }
        ReadRestart(place, found, known);
        ReadLedger(place, found, known);
        ReadConversations(place, found);
        if (queues.Exists(q => !known.Contains(q))) throw new ThreadsUnknownException("prompts wait in a chat that no record names");
        return found;
    }

    /// <returns>The key the file is kept under.</returns>
    private string ReadRecord(RecordsPlace place, string file, string kind, List<PanelRecord> found)
    {
        using var lines = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        using var header = JsonDocument.Parse(lines.ReadLine() ?? "");
        var h = header.RootElement;
        if (h.GetProperty("beagleTranscript").GetInt32() != 1 || Said(h, "kind") != kind) throw new ThreadsUnknownException($"a record of kind {kind} in a form this version does not know");
        var key = Said(h, "key") ?? throw new ThreadsUnknownException($"a record of kind {kind} without its key");
        switch (kind)
        {
            case Threads:
                while (lines.ReadLine() is { } line)
                    if (!string.IsNullOrWhiteSpace(line))
                        using (var thread = JsonDocument.Parse(line)) found.Add(new(place, kind, Said(thread.RootElement, "chatId"), [], Folders(Said(thread.RootElement, "cwd")), true));
                break;
            case Pipes:
                found.Add(new(place, kind, key, NamedIn(file, lines), Folders(Said(h, "cwd")), true));
                break;
            case not Queue:
                var agent = Said(h, "agentSessionId");
                var argv = h.TryGetProperty("argv", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()) : [];
                var ids = IdsIn(string.Join(' ', argv.Append(agent)));
                // An agent's id of another form is no Claude thread's.
                found.Add(new(place, kind, key, ids, Folders(Said(h, "cwd")), ids.Count > 0 || agent is null));
                break;
        }
        return key;
    }

    /// <summary>The conversations a chat's stream names. It is base64 of pieces that end anywhere; some lines are the server's own notes.</summary>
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

    /// <summary>What the servers wrote down of what they run, in case they end without notice.</summary>
    private static void ReadRestart(RecordsPlace place, List<PanelRecord> found, HashSet<string> known)
    {
        var file = Path.Combine(place.Data, RestartRecord.FileName);
        if (!File.Exists(file)) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var server in doc.RootElement.EnumerateObject())
            foreach (var entry in server.Value.GetProperty("Entries").EnumerateObject())
            {
                known.Add(entry.Name);
                var e = entry.Value;
                var ranClaude = new[] { "Started", "Running" }.Any(n => e.TryGetProperty(n, out var ran) && ran.ValueKind == JsonValueKind.Object
                    && Said(ran, "Program")?.Split('/').Any(p => p is "claude" or "claude.exe" or "claude-code") == true);
                found.Add(new(place, Restart, entry.Name, IdsIn(e.GetRawText()), Folders(Said(e, "Folder"), Said(e, "StartedIn")),
                    ranClaude || IsTrue(e, "Chat") || Said(e, "Conversation")?.StartsWith("claude:", StringComparison.Ordinal) == true));
            }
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
            found.Add(new(place, Ledger, entry.Name, IdsIn(entry.Value.GetRawText()), Folders(Said(entry.Value, "Cwd")),
                Said(entry.Value, "Agent") is not null || IsTrue(entry.Value, "Chat")));
        }
    }

    /// <summary>The newest conversation of each terminal.</summary>
    private static void ReadConversations(RecordsPlace place, List<PanelRecord> found)
    {
        var file = Path.Combine(place.Data, "posts.db");
        if (!File.Exists(file)) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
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
