using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Conversations;

/// <summary>Whether a conversation's agent runs.</summary>
internal enum ConversationState
{
    Running,
    /// <summary>Its process ended without the user ending it (a restart, a crash): the panel can take it up again.</summary>
    ProcessGone,
    /// <summary>The user ended the agent, and the terminal it ran in is still open.</summary>
    EndedByUser,
}

/// <summary>A desktop that shows a panel.</summary>
internal sealed record PanelDesktop(string Id, bool Detached);

/// <summary>An agent conversation an open panel shows or can take up again.</summary>
/// <param name="Agent">By its <see cref="AgentCatalog"/> name; <c>acp</c> for an agent chat that does not say which agent it has.</param>
/// <param name="Id">As the agent itself names it; null when it is not known, and then <paramref name="Folder"/> is where to look.</param>
/// <param name="Earlier">Ids the same conversation had before, oldest first.</param>
/// <param name="Process">The id of its terminal or chat.</param>
/// <param name="Desktop">Null: no desktop of this computer's shows it. A window on another computer may.</param>
internal sealed record ListedConversation(string Agent, string? Id, IReadOnlyList<string> Earlier, string Process, string? Folder, PanelDesktop? Desktop,
    ConversationState State, string Instance);

/// <summary>A panel that runs on another computer, so that its conversation is not known here: nobody may take it for closed.</summary>
internal sealed record UnseenPanel(string Process, string Kind, string Host, PanelDesktop? Desktop, string Instance);

/// <param name="Problems">What could not be read, for a person. Empty: every panel of this computer is in the list.</param>
/// <param name="Forgotten">Past conversations no panel leads to. Of this server's own instance.</param>
internal sealed record ConversationLook(IReadOnlyList<ListedConversation> Conversations, IReadOnlyList<UnseenPanel> Unseen, IReadOnlyList<string> Problems,
    IReadOnlyList<(string Process, string Conversation)> Forgotten)
{
    public bool Complete => Problems.Count == 0;
}

/// <summary>A terminal or chat this server runs now.</summary>
/// <param name="Agent">Null: it runs none.</param>
/// <param name="Host">The other computer its programs run on; null: this one.</param>
internal sealed record LivePanel(string Process, string? Agent, string? Conversation, string? Folder, string? Host = null);

/// <summary>
/// <c>conversations.list</c>: every agent conversation an open panel of this computer shows or can take up again, whether or not it
/// runs (docs/features/conversations.md).
/// <para>
/// <b>What is a panel.</b> A terminal or chat that runs here, that a desktop has, or that a record says can be brought back
/// (<see cref="PanelRecords"/>). What is only kept because mail waits for it is none, and neither is a past conversation: those only
/// add to a panel that is there. So closing a panel needs no step of its own here: with its records it is gone from the list.
/// </para>
/// <para><b>What can't be read</b> is a problem of the whole list, never a missing entry.</para>
/// </summary>
/// <param name="places">Every instance of this computer.</param>
/// <param name="own">The data folder of this server's instance, of which <paramref name="live"/> says what runs.</param>
/// <param name="save">Writes what this server has not written yet of its conversations; false when that failed.</param>
/// <param name="settled">This server knows which terminals it has.</param>
internal sealed class ConversationList(Func<IReadOnlyList<RecordsPlace>> places, string own, Func<IReadOnlyList<LivePanel>> live, Func<bool> save, Func<bool> settled)
{
    private readonly PanelRecords _records = new();
    private readonly object _reading = new();

    /// <summary>Reads everything again. Goes through the disk: not for a request's own thread.</summary>
    public ConversationLook Look()
    {
        // One after the other: the reader keeps what it read of the chats' streams.
        lock (_reading)
        {
            var problems = new List<string>();
            if (!settled()) problems.Add("the session server does not know yet which terminals it has");
            // What runs is asked first: a terminal that ends meanwhile is listed once too often, never left out.
            var running = live();
            if (!save()) problems.Add("the newest conversations could not be written");
            IReadOnlyList<RecordsPlace> all = [];
            PanelRecords.Try(() => all = places(), problems.Add, "the instances of this computer can't be listed");
            var instances = all.Select(p => new Instance(p, problems.Add, _records, p.Data == own ? running : [], p.Data == own)).ToList();
            // A conversation can go on in another instance.
            var before = new EarlierIds(instances.SelectMany(i => i.Taken));
            var listed = instances.SelectMany(i => i.List(before)).ToList();
            var wanted = listed.SelectMany(l => l.Earlier.Append(l.Id)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new(listed, [.. instances.SelectMany(i => i.Unseen)], [.. problems.Distinct()],
                [.. instances.Where(i => i.IsOwn).SelectMany(i => i.Taken.Where(t => !i.Panels.Contains(i.PanelOf(t.Process)) && !wanted.Contains(IdOf(t.Conversation))))
                    .Select(t => (t.Process, t.Conversation))]);
        }
    }

    /// <summary>A chat over ACP has one id, whoever writes it: the caller's (<c>acp-</c>), the ledger's (<c>acp:</c>) or its own.</summary>
    private static string Plain(string process) =>
        process.StartsWith(AgentChatCallers.CallerIdOf(""), StringComparison.Ordinal) || process.StartsWith(LedgerKinds.ChatId(LedgerKinds.Acp, ""), StringComparison.Ordinal) ? process[4..] : process;

    /// <summary>The id of a conversation named <c>agent:id</c>.</summary>
    private static string IdOf(string conversation) => conversation[(conversation.IndexOf(':') + 1)..];

    /// <summary>The ids a conversation had before, from what each terminal went on from.</summary>
    private sealed class EarlierIds
    {
        private readonly Dictionary<string, List<string>> _before = new(StringComparer.OrdinalIgnoreCase);

        public EarlierIds(IEnumerable<TakenConversation> taken)
        {
            foreach (var process in taken.GroupBy(t => t.Process, StringComparer.Ordinal))
            {
                TakenConversation? last = null;
                foreach (var t in Newest(process))
                {
                    // One whose agent was ended did not go on: what was started next in the terminal is another conversation.
                    if (last is { Left: false })
                    {
                        if (!_before.TryGetValue(t.Conversation, out var list)) _before[t.Conversation] = list = [];
                        list.Add(last.Conversation);
                    }
                    last = t;
                }
            }
        }

        /// <summary>Oldest first, without the conversations they are asked for.</summary>
        public IReadOnlyList<string> Of(IReadOnlyList<string> conversations)
        {
            var (found, seen, next) = (new List<string>(), new HashSet<string>(conversations, StringComparer.OrdinalIgnoreCase), new Queue<string>(conversations));
            while (next.TryDequeue(out var conversation))
                foreach (var earlier in _before.GetValueOrDefault(conversation) ?? [])
                    if (seen.Add(earlier))
                    {
                        found.Insert(0, earlier);
                        next.Enqueue(earlier);
                    }
            return found;
        }
    }

    /// <summary>In the order they were taken up, each once: as it was last.</summary>
    private static IEnumerable<TakenConversation> Newest(IEnumerable<TakenConversation> ofOneProcess) =>
        ofOneProcess.GroupBy(t => t.Conversation, StringComparer.OrdinalIgnoreCase).Select(g => g.MaxBy(t => t.Claim)!).OrderBy(t => t.Claim);

    /// <summary>A row of a desktop.</summary>
    /// <param name="Agent">What it was started as, when that is an agent.</param>
    /// <param name="Here">It runs on this computer.</param>
    private sealed record Shown(string Process, string Kind, string? Agent, string? Folder, PanelDesktop Desktop, bool Here, bool Elsewhere, string Host);

    /// <summary>What one instance keeps, read once.</summary>
    private sealed class Instance
    {
        private readonly string _name;
        private readonly RecordsPlace _place;
        private readonly Dictionary<string, LivePanel> _live;
        private readonly ILookup<string, PanelRecord> _records;
        private readonly Dictionary<string, Shown> _shown = new(StringComparer.Ordinal);
        private readonly IReadOnlyDictionary<string, string> _places = new Dictionary<string, string>();

        public Instance(RecordsPlace place, Action<string> problem, PanelRecords records, IReadOnlyList<LivePanel> live, bool isOwn)
        {
            (_place, IsOwn) = (place, isOwn);
            _name = Path.GetFileName(Path.GetDirectoryName(place.Data)) == "instances" ? Path.GetFileName(place.Data) : BeagleTermPaths.DefaultInstance;
            _live = live.Where(l => l.Host is null).GroupBy(l => Plain(l.Process)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var read = records.Read(place, problem);
            if (read.Any(r => r.Process is null)) problem("a record does not say which panel it is of");
            IReadOnlyDictionary<string, string>? places = null;
            PanelRecords.Try(() => places = PanelRecords.Places(place), problem);
            _places = places ?? _places;
            _records = read.Where(r => r.Kind != PanelRecords.Conversation && r.Process is not null).ToLookup(r => PanelOf(r.Process!), StringComparer.Ordinal);
            PanelRecords.Try(() => Taken = PanelRecords.Taken(place), problem);
            var rows = new List<Shown>();
            PanelRecords.Try(() => rows = ReadDesktops(place), problem, "BeagleTerm's desktops can't be read");
            Panels = [.. _live.Keys, .. _records.Select(r => r.Key)];
            foreach (var row in rows)
            {
                var panel = PanelOf(row.Process);
                if (row.Elsewhere || !row.Here && !Panels.Contains(panel)) Unseen.Add(new(row.Process, row.Kind, row.Host, row.Desktop, _name));
                else if (panel == row.Process || !_shown.ContainsKey(panel)) _shown[panel] = row;
            }
            Panels.UnionWith(_shown.Keys);
            // No desktop here shows it: another computer's window may, or an agent started it.
            foreach (var far in live.Where(l => l.Host is not null && !Unseen.Exists(u => u.Process == l.Process)))
                Unseen.Add(new(far.Process, DesktopAttachmentKinds.Pty, far.Host!, null, _name));
        }

        /// <summary>The panel a process is, or was lost in: a reopened terminal is the same panel under another id.</summary>
        public string PanelOf(string process)
        {
            var (now, seen) = (Plain(process), new HashSet<string>(StringComparer.Ordinal));
            while (!_live.ContainsKey(now) && seen.Add(now) && _places.TryGetValue(now, out var by)) now = Plain(by);
            return now;
        }

        public bool IsOwn { get; }
        public IReadOnlyList<TakenConversation> Taken { get; private set; } = [];
        public List<UnseenPanel> Unseen { get; } = [];
        public HashSet<string> Panels { get; }

        public IEnumerable<ListedConversation> List(EarlierIds before)
        {
            var taken = Taken.ToLookup(t => PanelOf(t.Process), StringComparer.Ordinal);
            return Panels.Order(StringComparer.Ordinal).SelectMany(p => Of(p, [.. Newest(taken[p])], before));
        }

        /// <summary>What one panel has now, and what was ended in it.</summary>
        private IEnumerable<ListedConversation> Of(string process, IReadOnlyList<TakenConversation> taken, EarlierIds before)
        {
            var (live, shown) = (_live.GetValueOrDefault(process), _shown.GetValueOrDefault(process));
            var ended = taken.Where(t => t.Left).ToDictionary(t => t.Conversation, StringComparer.OrdinalIgnoreCase);
            var has = new List<(string? Agent, string? Conversation, string? Folder)>();
            var (others, waiting) = (new List<string>(), new List<PanelRecord>());
            if (live is { Agent: not null } or { Conversation: not null }) has.Add((live.Agent, live.Conversation, live.Folder));
            foreach (var r in _records[process].OrderBy(Rank))
            {
                if (r.Agent is null && r.Conversation is null) continue;
                // Of the terminal that was lost here: it can be resumed, unless the one in its place did, and is not what runs.
                if (Plain(r.Process!) != process) { waiting.Add(r); continue; }
                // What a stop cut off waits in the terminal that runs now; and what runs there its server says itself.
                if (r.Kind == PanelRecords.Ledger && (r.Conversation is not null || live is { Agent: null })) waiting.Add(r);
                if (live is not null && r.Kind is (PanelRecords.Restart or PanelRecords.Ledger)) continue;
                others.AddRange(r.Earlier);
                if (r.Kind == PanelRecords.Ledger && has.Exists(h => h.Conversation is not null)) continue;
                // The record says the agent runs, and the user ended it since.
                if (r.Kind != PanelRecords.Resume && r.Conversation is { } c && ended.ContainsKey(c)) continue;
                has.Add((r.Agent, r.Conversation, r.Folders.FirstOrDefault()));
            }
            if (taken.LastOrDefault(t => Plain(t.Process) == process) is { Left: false } last) has.Insert(has.FindIndex(h => h.Conversation is not null) is var at and >= 0 ? at + 1 : has.Count, (null, last.Conversation, last.Cwd));
            waiting.AddRange(taken.Where(t => Plain(t.Process) != process).GroupBy(t => t.Process, StringComparer.Ordinal).Select(g => g.Last()).Where(t => !t.Left)
                .Select(t => new PanelRecord(_place, PanelRecords.Conversation, t.Process, [], t.Cwd is { } cwd ? [cwd] : [], true) { Conversation = t.Conversation }));
            // All that is known is what the desktop started.
            if (has.Count == 0 && taken.Count == 0 && shown is { Agent: { } started }) has.Add((started, null, shown.Folder));

            var folder = has.Select(h => h.Folder).Append(shown?.Folder).FirstOrDefault(f => !string.IsNullOrEmpty(f));
            string? now = null;
            IReadOnlyList<string> had = [];
            if (has.Count > 0)
            {
                now = has.Select(h => h.Conversation).FirstOrDefault(c => c is not null);
                others.AddRange(has.Select(h => h.Conversation).OfType<string>());
                var earlier = others.Where(o => !ended.ContainsKey(o) && !Same(o, now)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var runs = live is not null || _records[process].Any(r => r.Runs);
                had = Ids([.. before.Of(now is null ? earlier : [now, .. earlier]), .. earlier], now);
                yield return new(AgentOf(has.Select(h => h.Agent), now), now is null ? null : IdOf(now), had, process, folder, shown?.Desktop,
                    runs ? ConversationState.Running : ConversationState.ProcessGone, _name);
            }
            // Another agent runs there than the one whose conversation is known.
            if (now is not null && live is { Agent: { } other, Conversation: null } && other != AgentCatalog.AcpChat.Program && other != AgentOf(has.Skip(1).Select(h => h.Agent), now))
                yield return new(other, null, [], process, live.Folder ?? folder, shown?.Desktop, ConversationState.Running, _name);
            // What an ended one went on from is no conversation of its own.
            had = [.. had, .. Ids(before.Of([.. ended.Keys]), now)];
            foreach (var w in waiting.Where(w => !Same(w.Conversation ?? "", now) && !(w.Conversation is { } c && (ended.ContainsKey(c) || others.Contains(c, StringComparer.OrdinalIgnoreCase) || had.Contains(IdOf(c), StringComparer.OrdinalIgnoreCase)))).DistinctBy(w => w.Conversation))
                yield return new(AgentOf([w.Agent], w.Conversation), w.Conversation is { } c ? IdOf(c) : null, w.Conversation is { } of ? Ids(before.Of([of]), of) : [],
                    process, w.Folders.FirstOrDefault() ?? folder, shown?.Desktop, ConversationState.ProcessGone, _name);
            foreach (var t in ended.Values.Where(t => !Same(t.Conversation, now)))
                yield return new(AgentOf(t.Conversation.StartsWith(LedgerKinds.Acp + ":", StringComparison.Ordinal) ? _records[process].Select(r => r.Agent) : [], t.Conversation), IdOf(t.Conversation),
                    Ids(before.Of([t.Conversation]), t.Conversation), process, t.Cwd ?? folder, shown?.Desktop, ConversationState.EndedByUser, _name);
        }

        private static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static IReadOnlyList<string> Ids(IEnumerable<string> conversations, string? without) =>
            [.. conversations.Where(c => !Same(c, without)).Select(IdOf).Distinct(StringComparer.OrdinalIgnoreCase)];

        /// <summary>The newest word on what a panel has comes first.</summary>
        private static int Rank(PanelRecord r) => r.Kind switch
        {
            PanelRecords.Resume => 0, PanelRecords.Pipes or PanelRecords.Acp => 1, PanelRecords.Threads => 2, PanelRecords.Restart => 3, _ => 4,
        };

        private static string AgentOf(IEnumerable<string?> named, string? conversation)
        {
            if (ConversationFollow.ClaudeSessionOf(conversation) is not null) return PanelRecords.Claude;
            var agents = named.OfType<string>().ToList();
            return agents.Find(a => a != AgentCatalog.AcpChat.Program) ?? AgentCatalog.AcpChat.Program;
        }

        private static List<Shown> ReadDesktops(RecordsPlace place)
        {
            var found = new List<Shown>();
            var file = Path.Combine(place.Data, "desktops.db");
            if (!File.Exists(file)) return found;
            // What can't be read proves nothing: its rows are then named as another computer's.
            HashSet<string> ours = [SessionServer.InstanceId, .. SessionServer.PredecessorInstanceIds];
            try { ours.UnionWith(System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(place.Data, OwnHostProof.LedgerFile))) ?? []); }
            catch (Exception ex) when (PanelRecords.IsUnreadable(ex)) { }
            bool IsHere(string? kind, string? uri, string? instance) => kind is null or "local" && string.IsNullOrEmpty(uri) || instance is not null && ours.Contains(instance);

            using var db = PanelRecords.OpenToRead(file);
            var tabs = new Dictionary<string, (string? Kind, string? Uri, string? Instance, string? Folder)>(StringComparer.Ordinal);
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    select p.id, p.daemon_process_id, p.type, p.command, p.source_kind, p.source_uri, p.daemon_instance_id, p.cwd, d.id, d.detached_at
                    from desktop_processes p join desktops d on d.id = p.desktop_id
                    """;
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                    var (kind, uri, instance) = (Text(4), Text(5), Text(6));
                    tabs[r.GetString(0)] = (kind, uri, instance, Text(7));
                    if (r.GetString(2) is "browser" or "viewer" or "panel") continue;
                    found.Add(new(Text(1) ?? r.GetString(0), r.GetString(2), PanelRecords.ProgramOf(Text(3)), Text(7), new(r.GetString(8), !r.IsDBNull(9)),
                        IsHere(kind, uri, instance), Sessions.ConnectionKinds.IsOnAnotherComputer(kind), HostOf(kind, uri)));
                }
            }
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    select a.attachment_id, a.kind, a.command, a.source_kind, a.source_uri, a.daemon_instance_id, a.owner_process_id, d.id, d.detached_at
                    from desktop_attachments a join desktops d on d.id = a.desktop_id
                    """;
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                    var type = r.GetString(1);
                    // A Copilot SDK chat is only read: nothing takes it up again.
                    if (type is not (DesktopAttachmentKinds.Pty or DesktopAttachmentKinds.Acp or DesktopAttachmentKinds.Claude)) continue;
                    var (kind, uri, instance) = (Text(3), Text(4), Text(5));
                    var tab = Text(6) is { } owner ? tabs.GetValueOrDefault(owner) : default;
                    // No computer of its own recorded: it ran where its tab ran.
                    if (kind is null && uri is null) (kind, uri, instance) = (tab.Kind, tab.Uri, instance ?? tab.Instance);
                    found.Add(new(r.GetString(0), type, type == DesktopAttachmentKinds.Pty ? PanelRecords.ProgramOf(Text(2)) : type, tab.Folder, new(r.GetString(7), !r.IsDBNull(8)),
                        IsHere(kind, uri, instance), Sessions.ConnectionKinds.IsOnAnotherComputer(kind), HostOf(kind, uri)));
                }
            }
            return found;
        }

        /// <summary>The computer a row names, without the user or a password in its address.</summary>
        private static string HostOf(string? kind, string? uri) =>
            uri is not null && Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Host.Length > 0 ? $"{u.Scheme}://{u.Host}{(u.Port > 0 ? ":" + u.Port : "")}" : kind ?? "unknown";
    }
}
