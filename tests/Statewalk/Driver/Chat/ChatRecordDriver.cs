using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-record.kdl: <see cref="ChatRecord"/> over a real <see cref="TranscriptStore"/> in the run's temp directory. Everything is
/// done to two chats at once, a <c>/claude</c> one (a line of its stream) and an <c>/acp</c> one (a stamped notification), and a
/// state is only said when both are in it.
///
/// Bindings: say = the append a prompt is recorded with, whose task is what its sender waits for; slow and refuse = the seam in front
/// of the disk write, which waits or throws; fill = appends until <see cref="ChatRecord.RoomAsync"/>, what the reader of a chat's agent
/// waits on, does not complete; move = appends until the store has made an archive; crash = no write of the queue gets through any
/// more; crashInTheMove = the files as a move leaves them that ended behind the archive's write; start = another store on the same files.
/// Observed: every page of the record, the newest first, as a window that opens reads it: with another store when no server runs.
/// </summary>
sealed class ChatRecordDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-chat-record";
    private const int FileBytes = 512 * 1024, QueuedBytes = 32 * 1024, PadChars = 6 * 1024;
    private const string ClaudeGap = "could not be written here]";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly string[] Kinds = [ChatRecord.ClaudeKind, ChatRecord.AcpKind];

    private sealed record Said(string Instance, string Kind, string Id, string At, Task Told)
    {
        /// <summary>The server went down before the record said that it is missing.</summary>
        public bool Over { get; set; }
    }

    private readonly List<Said> _said = [];
    private readonly ManualResetEventSlim _disk = new(true);
    private TranscriptStore? _store;
    private string _diskIs = "Quick";
    private volatile bool _refuses;
    private int _pads;

    public Task<Reply?> StartAsync()
    {
        _store = Open();
        foreach (var kind in Kinds) RecordOf(_store, kind).Begin(new TranscriptHeader());
        Pad();
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose()
    {
        _disk.Set();
        _store?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _paths.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _disk.Dispose();
    }

    private TranscriptStore Open() => new(directory, FileBytes, maxQueuedAppendBytes: QueuedBytes)
    {
        AppendingForTests = _ =>
        {
            _disk.Wait(Limit);
            if (_refuses) throw new IOException("no space left");
        },
    };

    private static ChatRecord RecordOf(TranscriptStore store, string kind) => new(store, kind, "sw-chat");
    private string ArchiveOf(string kind) => Path.ChangeExtension(_paths.PathFor(kind, "sw-chat"), ".archive");
    private readonly TranscriptStore _paths = new(directory);

    /// <summary>What the agents say meanwhile.</summary>
    private void Pad()
    {
        var text = new string('x', PadChars);
        RecordOf(_store!, ChatRecord.ClaudeKind).AppendOutput(Encoding.UTF8.GetBytes($"{{\"type\":\"assistant\",\"pad\":{_pads},\"text\":\"{text}\"}}\n"), null);
        _ = RecordOf(_store!, ChatRecord.AcpKind).Append(
            JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "sw-chat", pad = _pads, content = text })).Exception;
        _pads++;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "say" or "sayWhileFull":
                foreach (var told in Say(r.Instance!)) await Settled(told);
                return Reply.Done();
            case "sayWhileSlow":
                Say(r.Instance!);
                return Reply.Done();
            case "slow":
                _disk.Reset();
                _diskIs = "Slow";
                return Reply.Done();
            case "goOn":
                _disk.Set();
                _diskIs = "Quick";
                await _store!.FlushAsync().WaitAsync(Limit);
                return Reply.Done();
            case "refuse":
                _refuses = true;
                _diskIs = "Refusing";
                return Reply.Done();
            case "takeAgain":
                _refuses = false;
                _diskIs = "Quick";
                return Reply.Done();
            case "fill":
                for (var n = 0; HasRoom(); n++)
                {
                    if (n > 100) return Reply.Fault("the queue has room for everything");
                    Pad();
                }
                return Reply.Done();
            case "move":
                for (var n = 0; !Kinds.All(k => File.Exists(ArchiveOf(k))); n++)
                {
                    if (n > 200) return Reply.Fault("nothing was moved to an archive");
                    Pad();
                    await _store!.FlushAsync().WaitAsync(Limit);
                }
                return Reply.Done();
            case "crash":
                await EndAsync();
                return Reply.Done();
            case "crashInTheMove":
                await EndAsync();
                foreach (var kind in Kinds)
                {
                    var lines = File.ReadAllLines(_paths.PathFor(kind, "sw-chat")).Skip(1).ToList();
                    File.AppendAllLines(ArchiveOf(kind), lines.Take((lines.Count + 1) / 2));
                }
                return Reply.Done();
            case "start":
                _store = Open();
                return Reply.Done();
            default:
                return Reply.Unsupported($"no action '{r.Action}'");
        }
    }

    private bool HasRoom()
    {
        var room = RecordOf(_store!, ChatRecord.AcpKind).RoomAsync(CancellationToken.None);
        return room.IsCompleted;
    }

    private static async Task Settled(Task told)
    {
        try { await told.WaitAsync(Limit); }
        catch (IOException) { /* refused: that is what its sender is told */ }
    }

    private List<Task> Say(string instance)
    {
        // Long ago, so that no time given later can pass for it.
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, _said.Count, TimeSpan.Zero);
        var line = ClaudeTerminalToChat.PromptLine(instance, at);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordOf(_store!, ChatRecord.ClaudeKind).AppendOutput(line, null, saved);
        var root = JsonDocument.Parse(line).RootElement;
        _said.Add(new Said(instance, ChatRecord.ClaudeKind, root.GetProperty("uuid").GetString()!, root.GetProperty("timestamp").GetString()!, saved.Task));

        var stamp = new ChatStamp(Guid.NewGuid().ToString("N"), at);
        var told = RecordOf(_store!, ChatRecord.AcpKind).Append(stamp.Into(JsonRpcProtocol.SerializeNotification("acp.update",
            new { sessionId = "sw-chat", kind = "user_message_chunk", update = new { content = new { type = "text", text = instance } } })));
        _said.Add(new Said(instance, ChatRecord.AcpKind, stamp.Id, at.UtcDateTime.ToString("O"), told));
        return [saved.Task, told];
    }

    /// <summary>The server is gone, and what it had not written with it.</summary>
    private async Task EndAsync()
    {
        foreach (var said in _said)
            if (!said.Told.IsCompletedSuccessfully && await StateOfAsync(said) != "Missing") said.Over = true;
        _refuses = true;
        _disk.Set();
        await _store!.DisposeAsync();
        _store = null;
        _refuses = false;
        _diskIs = "Quick";
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Disk": return Reply.Ok(_diskIs);
            case "Server": return Reply.Ok(_store is null ? "Down" : "Up");
            case "Queue": return Reply.Ok(_store is null || HasRoom() ? "Room" : "Full");
            case "Archive":
                return Reply.Ok(Kinds.Select(k => File.Exists(ArchiveOf(k)) ? "Moved" : "None").Distinct().ToList() is [var one] ? one : "Other(one of the chats)");
        }
        var states = new List<string>();
        foreach (var said in _said.Where(s => s.Instance == instance)) states.Add(await StateOfAsync(said));
        return Reply.Ok(states.Distinct().ToList() switch
        {
            [] => "Unsaid",
            [var both] => both,
            _ => $"Other(/claude: {states[0]}, /acp: {states[1]})",
        });
    }

    private async Task<string> StateOfAsync(Said said)
    {
        if (said.Over) return (await ReadAsync(said.Kind)).Any(e => e.Id == said.Id) ? "Other(kept, and nobody was told)" : "Gone";
        if (!said.Told.IsCompleted) return "Waiting";
        // A read waits its turn behind the write that hangs. What was on file before that is.
        if (_diskIs == "Slow") return said.Told.IsCompletedSuccessfully ? "Kept" : "Refused";
        var entries = await ReadAsync(said.Kind);
        var mine = entries.Where(e => e.Id == said.Id).ToList();
        if (!said.Told.IsCompletedSuccessfully) return mine.Count > 0 ? "Other(kept, and said not to be)" : entries.Any(e => e.Id is null) ? "Missing" : "Refused";
        if (mine.Count != 1) return mine.Count == 0 ? "Dropped" : "Doubled";
        if (mine[0].At != said.At) return "Redated";
        var order = _said.Where(s => s.Kind == said.Kind).Select(s => s.Id).ToList();
        var shown = entries.Where(e => e.Id is not null).Select(e => order.IndexOf(e.Id!)).ToList();
        return shown.SequenceEqual(shown.Order()) ? "Kept" : "Misplaced";
    }

    /// <summary>What a window that opens the chat shows, page by page: what was said, and (without an id) where something is missing.</summary>
    private async Task<List<(string? Id, string? At)>> ReadAsync(string kind)
    {
        var other = _store is null ? new TranscriptStore(directory, FileBytes) : null;
        try
        {
            var entries = new List<(string?, string?)>();
            string? before = null;
            do
            {
                var page = await RecordOf(other ?? _store!, kind).ReadPageAsync(before, CancellationToken.None).WaitAsync(Limit)
                    ?? throw new InvalidOperationException("the record cannot be read");
                entries.InsertRange(0, EntriesOf(kind, page.Lines));
                before = page.Before;
            }
            while (before is not null);
            return entries;
        }
        finally { if (other is not null) await other.DisposeAsync(); }
    }

    private static IEnumerable<(string? Id, string? At)> EntriesOf(string kind, IReadOnlyList<string> lines)
    {
        var claude = kind == ChatRecord.ClaudeKind;
        var text = claude ? string.Concat(lines.Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l)))).Split('\n') : lines;
        foreach (var line in text)
        {
            if (line.Contains(claude ? ClaudeGap : "\"acp.gap\"", StringComparison.Ordinal)) yield return (null, null);
            else if (claude ? line.StartsWith("{\"type\":\"user\"", StringComparison.Ordinal) : line.Contains("user_message_chunk", StringComparison.Ordinal))
            {
                var root = JsonDocument.Parse(line).RootElement;
                var entry = claude ? root : root.GetProperty("params").GetProperty("entry");
                yield return (entry.GetProperty(claude ? "uuid" : "id").GetString(), entry.GetProperty(claude ? "timestamp" : "at").GetString());
            }
        }
    }
}
