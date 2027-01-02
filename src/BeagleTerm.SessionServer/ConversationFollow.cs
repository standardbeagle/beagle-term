using System.Security.Cryptography;
using System.Text;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What waits for an agent follows it when it is closed and resumed (docs/features/process-messaging.md, "An agent that is
/// closed and resumed"; modelled in tests/Statewalk/models/follow-resumed-agent.kdl). A resumed agent is a new process
/// with a new id; its unread mail, its questions and the answers it has not heard are kept under the old one. This gives them to
/// the process that resumed the conversation.
///
/// <list type="bullet">
/// <item><b>Proof.</b> A conversation is known only from the daemon's own records: the id in the command it started the agent
/// with, or the agent's report over its terminal's secret (<see cref="ConversationOf"/>). <c>continueOf</c> and anything else a
/// client can name is no proof and gets nothing. A fork is a new conversation: it gets nothing. What a process only says, the user
/// may confirm (<see cref="AskToTakeOver"/>).</item>
/// <item><b>One holder.</b> Of the live processes running one conversation, the first that took it up holds it. A second gets
/// nothing, the Inbox says so, and it takes over when the holder ends or leaves the conversation.</item>
/// <item><b>Once, in order.</b> Rows are re-addressed, never copied: mail in one transaction, questions and answers in another.
/// A crash between the two is finished by the next pass, because a pass is idempotent.</item>
/// <item><b>Nobody resumed it.</b> Everything stays on disk, a question stays answerable, and the Inbox says what waits and
/// how to resume. After <see cref="MaxAge"/> it is let go, logged.</item>
/// <item><b>"Not here" is not "ended".</b> Nothing is given away before <see cref="Settled"/>: a process this daemon has not
/// taken back yet (a live upgrade, a crash recovery) may still run. Nor after <see cref="Freeze"/>.</item>
/// </list>
/// Passes run one at a time, off the caller's thread (<see cref="Schedule"/>).
/// </summary>
internal sealed partial class ConversationFollow : IDisposable
{
    internal static readonly TimeSpan MaxAge = ProcessMailboxes.MaxHeldAge;
    /// <summary>How long two processes run one conversation before the user is told: closing one to resume in another overlaps.</summary>
    internal static readonly TimeSpan SecondAfter = TimeSpan.FromSeconds(5);
    /// <summary>How soon a pass that could not finish (a full disk, mail on its way to a reader) is tried again.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    /// <summary>A conversation recorded for a process that has not come up by then belongs to none.</summary>
    internal static readonly TimeSpan StartingFor = TimeSpan.FromMinutes(10);
    internal const string Category = "beagleterm.conversation";
    private const string ClaudePrefix = "claude:";

    private readonly AgentConversations _rows;
    private readonly ProcessMailboxes _mail;
    private readonly SurfaceStore _surfaces;
    private readonly PostStore _posts;
    private readonly TimeProvider _time;
    private readonly object _run = new();
    private readonly object _schedule = new();
    private readonly Dictionary<string, DateTimeOffset> _shared = new(StringComparer.Ordinal);
    private Task _tail = Task.CompletedTask;
    private bool _scheduled;
    private bool _frozen;
    private volatile bool _disposed;
    private ITimer? _again;
    private DateTime _lookAt;
    /// <summary>When each process that ended was first seen gone; for one that was gone before this daemon, when this daemon began.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _ended = new(StringComparer.Ordinal);
    private readonly DateTime _since;
    private bool _earlierNoted;

    public ConversationFollow(ProcessMailboxes mail, SurfaceStore surfaces, PostStore posts, TimeProvider? time = null)
    {
        _rows = new AgentConversations(posts.OpenFile);
        _mail = mail;
        _surfaces = surfaces;
        _posts = posts;
        _time = time ?? TimeProvider.System;
        _since = Now;
        _rows.Load();
        _mail.Keeps = pid => AwaitsResume(pid) && _rows.Get(pid) is { Known: true };
        _mail.KeepsUsers = AwaitsResume;
        _mail.HeldReleased = () => Schedule();
    }

    /// <summary>
    /// The follow of a daemon made of these handlers, wired to them. The caller says when a process went
    /// (<see cref="Changed"/>), what its resume records say (<see cref="Seen"/>) and when it is <see cref="Settled"/>.
    /// </summary>
    internal static ConversationFollow Over(ProcessRpcHandler processes, MessageRpcHandler messages, SurfaceRpcHandler surfaces,
        PostRpcHandler posts, TimeProvider? time = null)
    {
        var follow = new ConversationFollow(messages.Mailboxes, surfaces.Store, posts.Store, time)
        {
            IsLive = pid => processes.TryGetLiveProcess(pid, out _) || AgentChatCallers.IsLive(pid),
            IsHere = pid => processes.HasProcess(pid) || AgentChatCallers.IsLive(pid),
            RunsNoAgent = pid => processes.TryGetLiveProcess(pid, out var p) && p.DetectedAgent is null,
            AddressOf = messages.CurrentAddress,
            NameOf = pid => processes.NameOf(pid) ?? AgentChatCallers.Of(pid)?.Name,
            ProjectOf = cwd => posts.ProjectFor(cwd, null),
            MailArrived = messages.OnMailFollowed,
            Resumed = messages.OnConversationResumed,
        };
        posts.Delivery.AwaitsResume = follow.AwaitsResume;
        posts.Delivery.Ended = follow.KeepAsked;
        // Its mail is looked at first when a process ends: what the user sent it is kept only once it is known that it asked.
        messages.Mailboxes.Ending = follow.KeepAsked;
        // An answer for an agent nobody has resumed yet: what the Inbox says waits has changed.
        var answered = posts.Delivery.Answered;
        posts.Delivery.Answered = pid =>
        {
            answered?.Invoke(pid);
            follow.Changed(pid);
        };
        processes.Indexed = follow.Changed;
        follow.FolderOf = pid => processes.TryGetLiveProcess(pid, out var p) ? p.LaunchCwd : null;
        posts.TakeOver = follow.AskToTakeOver;
        var pressed = posts.Pressed;
        posts.Pressed = post => follow.CardPressed(post) || (pressed?.Invoke(post) ?? false);
        // A card the user took off the list without a press: the agent that asked is told.
        var removed = posts.Store.Removed;
        posts.Store.Removed = (gone, reason) =>
        {
            removed?.Invoke(gone, reason);
            if (reason != Post.Withdrawn && gone.Any(IsUndecided)) follow.Schedule();
            foreach (var p in gone) follow.NoticeChanged(p);
        };
        var changed = posts.Store.Changed;
        posts.Store.Changed = p =>
        {
            changed?.Invoke(p);
            follow.NoticeChanged(p);
        };
        return follow;
    }

    /// <summary>The process is one of this daemon's and runs.</summary>
    internal Func<string, bool> IsLive { get; set; } = _ => false;

    /// <summary>This daemon has the process: it runs, or it has exited and what it said last is still being read.</summary>
    internal Func<string, bool> IsHere { get; set; } = _ => false;

    /// <summary>This daemon has settled which processes run: none may still be on its way from another daemon.</summary>
    internal Func<bool> Settled { get; set; } = () => true;

    /// <summary>Called once, the first time a pass finds it <see cref="Settled"/>.</summary>
    internal Action? OnSettled { set => _onSettled = value; }
    private Action? _onSettled;

    /// <summary>A live process whose agent started under another daemon runs no agent any more (a shell at its prompt).</summary>
    internal Func<string, bool> RunsNoAgent { get; set; } = _ => false;

    /// <summary>The mailbox address of a live process.</summary>
    internal Func<string, string?> AddressOf { get; set; } = id => id;

    /// <summary>What a live process is called.</summary>
    internal Func<string, string?> NameOf { get; set; } = _ => null;

    /// <summary>The project a notice about work in a folder is filed under.</summary>
    internal Func<string?, (string Key, string Name)> ProjectOf { get; set; } = _ => (AnswerDelivery.UnfiledKey, AnswerDelivery.UnfiledName);

    /// <summary>Mail landed in a live process's mailbox: its agent is told, as for any message.</summary>
    internal Action<string>? MailArrived { get; set; }

    /// <summary>An ended process's conversation went on in another: what still arrives for the one is the other's.</summary>
    internal Action<string, string>? Resumed { get; set; }

    /// <summary>
    /// An ended process is forgotten here: nothing waited for it, its conversation went on in another, or nobody resumed it in
    /// <see cref="MaxAge"/>. Until then it was somebody who would hear an answer; what it posted is told that it no longer is.
    /// </summary>
    internal Action<string>? LetGo { get; set; }

    /// <summary>Takes on what an agent that ended was answered, when nobody resumes its conversation; null: it waits for that.</summary>
    internal AnswerHandoff? Handoff { get; set; }

    /// <summary>(process, conversation), at each pass, for every process that runs one.</summary>
    internal Action<string, string>? RunsConversation { get; set; }

    /// <summary>The conversation a process runs or ran, as far as told.</summary>
    internal string? ConversationRunBy(string processId) => _rows.Get(processId) is { Known: true } row ? row.Conversation : null;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The conversation a resume record names, or null. Claude Code's is its session id; one behind an ACP agent is that
    /// agent's own session id. A command that forks names the conversation it copies, not its own.
    /// </summary>
    internal static string? ConversationOf(ResumeCommand? command)
    {
        if (command is not { IsValid: true }) return null;
        var now = command.ForCurrentLaunch();
        if (now.Kind == ResumeKinds.Acp) return "acp:" + now.AgentSessionId;
        return !now.Argv.Contains("--fork-session", StringComparer.Ordinal) && ClaudeTurnTail.FromArgv(now.Argv)?.SessionId is { } id
            ? ClaudePrefix + id.ToLowerInvariant() : null;
    }

    /// <summary>Claude Code's session id in a conversation's name (<see cref="ConversationOf"/>); null for another agent's.</summary>
    internal static string? ClaudeSessionOf(string? conversation) =>
        conversation?.StartsWith(ClaudePrefix, StringComparison.Ordinal) == true ? conversation[ClaudePrefix.Length..] : null;

    /// <summary>
    /// A process's resume record changed (<see cref="ProgramResumeStore.Save"/>): the conversation it runs, or that its agent
    /// left it. Takes effect at once; the disk and the hand-over follow in the next pass.
    /// </summary>
    internal void Seen(string key, ResumeCommand? command)
    {
        // An /acp chat's record is kept under its session id; it acts, and is addressed, under its caller id.
        if (command is null)
        {
            foreach (var process in new[] { key, AgentChatCallers.CallerIdOf(key) })
                if (_rows.Get(process) is { Left: false }) _rows.Change(process, r => r with { Left = true, SeenAt = Now });
        }
        else if (ConversationOf(command) is { } conversation)
        {
            var process = command.Kind == ResumeKinds.Acp ? AgentChatCallers.CallerIdOf(key) : key;
            if (_rows.Get(process) is not { Left: false } row || row.Conversation != conversation)
            {
                // Only a process that is not here yet is starting. One that went on to another conversation (`/clear`) may end
                // before the next pass, and what waits for it is kept from this moment on.
                // Nor is one that ended before its record was written.
                var starting = !IsHere(process) && _rows.Get(process) is not { Known: false };
                _rows.Take(process, conversation, NameOf(process), command.Cwd, Now, starting);
                if (starting && IsHere(process)) _rows.Change(process, r => r with { Starting = false }, save: false);
            }
        }
        else return;
        Schedule();
    }

    /// <summary>
    /// Whether a process that is not running here ended with its conversation known: what waits for it is kept for the agent
    /// that resumes it, and a question of its can still be answered.
    /// </summary>
    internal bool AwaitsResume(string processId) => _rows.Get(processId) is { Starting: false } && !IsLive(processId);

    /// <summary>
    /// A process has ended, before what it asked is closed: an agent whose conversation nobody ever told of leaves its open
    /// questions too, and what it was answered and had not heard, under a name of their own. No process can resume that, but the user can still answer, and the answer is
    /// kept as long as any other (<see cref="MaxAge"/>).
    /// </summary>
    internal void KeepAsked(string processId)
    {
        NoteEnd(processId);
        if (_rows.Get(processId) is not null || IsLive(processId)) return;
        var asked = _posts.List(filter: p => p.From.ProcessId == processId && (p.Round is not null || p.From.Agent is not null) && p.OfAgent && (PostStore.StillWaits(p) || (Handoff is not null && _posts.Untaken(p)))
            && (p.PostedAt ?? p.CreatedAt) > Now - MaxAge);
        if (asked.Count == 0) return;
        if (!_rows.TakeUnknown(processId, asked[0].From.Name, asked[0].Cwd, Now)) return;
        ServerLog.Log($"conversation follow: {processId} ended in a conversation that is not known; its {asked.Count} question(s) that are open, or whose answer it had not heard, are kept");
        Schedule();
    }

    /// <summary>
    /// Whether a conversation is known for the process, whether or not its agent still runs there: what that agent asked waits
    /// for the conversation, not for the program.
    /// </summary>
    internal bool Knows(string processId) => _rows.Get(processId) is not null;

    /// <summary>One this daemon may still be given (<see cref="Settled"/>) has not ended because it is not here.</summary>
    private void NoteEnd(string processId)
    {
        if (Handoff is not null && _rows.Get(processId) is not { Starting: true } && !IsLive(processId) && Settled())
        {
            NoteEarlierEnds();
            _ended.TryAdd(processId, Now);
        }
    }

    /// <summary>
    /// Those that ended under an earlier daemon, once this one is <see cref="Settled"/>. Not at the time of the first look: an answer
    /// given before it, which may be what brings it about, would count as given before the end, and wait for a resume.
    /// </summary>
    private void NoteEarlierEnds()
    {
        lock (_ended)
        {
            if (Handoff is null || _earlierNoted) return;
            _earlierNoted = true;
            foreach (var r in _rows.All().Where(r => !r.Starting && !IsLive(r.Process))) _ended.TryAdd(r.Process, _since);
        }
    }

    /// <summary>A process started or ended here.</summary>
    internal void Changed(string processId)
    {
        NoteEnd(processId);
        if (_rows.Get(processId) is not { } row)
        {
            if (OnACard(processId)) Schedule();
            return;
        }
        if (row.Starting && IsHere(processId)) _rows.Change(processId, r => r with { Starting = false }, save: false);
        Schedule();
    }

    /// <summary>Runs a pass soon; the task ends when one that began after this call has. Never throws.</summary>
    internal Task Schedule()
    {
        lock (_schedule)
        {
            if (_scheduled || _disposed) return _tail;
            _scheduled = true;
            return _tail = _tail.ContinueWith(_ =>
            {
                lock (_schedule) _scheduled = false;
                try { Reconcile(); }
                catch (Exception ex)
                {
                    ServerLog.Log($"conversation follow: a pass failed ({ex.GetType().Name}); tried again in {RetryAfter.TotalSeconds:0} s");
                    lock (_run) if (!_disposed) LookAgain(RetryAfter);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Writes what is known now. False when the file did not take it, or another daemon writes it by now. Never beside a pass: the older of two writes could land last.</summary>
    internal bool Save()
    {
        lock (_run) return !_frozen && !_disposed && _rows.Save();
    }

    /// <summary>A lost terminal was reopened. Kept for the list of open panels' conversations alone: nothing that waits follows it, for only a client says so.</summary>
    internal void Reopened(string lost, string by)
    {
        _rows.TakesPlaceOf(lost, by);
        Schedule();
    }

    /// <summary><see cref="AgentConversations.Closed"/>.</summary>
    internal IReadOnlyList<string> Closed(string process)
    {
        var gone = _rows.Closed(process);
        if (gone.Count > 0) Schedule();
        return gone;
    }

    /// <summary><see cref="AgentConversations.ForgetPast"/>.</summary>
    internal void ForgetPast(IEnumerable<(string Process, string Conversation)> gone, DateTime before) => _rows.ForgetPast(gone, before);

    /// <summary>This daemon is handing over: the successor follows from here. Returns once a running pass has ended.</summary>
    internal void Freeze()
    {
        lock (_run)
        {
            if (!_frozen && !_disposed) _rows.Save();
            _frozen = true;
        }
    }

    /// <summary>The hand-over did not happen.</summary>
    internal void Thaw()
    {
        lock (_run)
        {
            if (!_frozen) return;
            _frozen = false;
            _rows.Load();
        }
        Schedule();
    }

    /// <summary>
    /// Processes arrived from another daemon: what it knew about them is read again. One it knew no conversation of is looked up in
    /// its resume record (<paramref name="recorded"/>). A record is told of only when it is written (<see cref="Seen"/>), so a terminal
    /// that has run since before a daemon kept conversations never had one here, through every upgrade: when it ended, its open
    /// questions were closed instead of waiting for the agent that resumed it.
    /// </summary>
    internal void OnProcessesAdopted(IEnumerable<string>? processes = null, Func<string, ResumeCommand?>? recorded = null)
    {
        lock (_run) _rows.Load();
        foreach (var process in processes ?? [])
        {
            if (_rows.Get(process) is { Known: true } || recorded?.Invoke(process) is not { } command || ConversationOf(command) is not { } conversation) continue;
            _rows.Take(process, conversation, NameOf(process) ?? _rows.Get(process)?.Name, command.Cwd, Now, starting: false, fromRecord: true);
            ServerLog.Log($"conversation follow: {process} came without its conversation; read from its resume record");
        }
        Schedule();
    }

    public void Dispose()
    {
        lock (_schedule) _disposed = true;
        lock (_run) { _again?.Dispose(); _again = null; }
    }

    /// <summary>One pass over every known conversation. Idempotent: what a pass could not finish, the next one does.</summary>
    internal void Reconcile()
    {
        lock (_run)
        {
            if (_disposed || _frozen) return;
            // The evidence is on disk before anything moves on the strength of it.
            if (!_rows.Save()) { LookAgain(RetryAfter); return; }
            if (!Settled()) return;
            // What this pass can't finish asks for the next one again.
            _again?.Dispose();
            _again = null;
            NoteEarlierEnds();
            if (Interlocked.Exchange(ref _onSettled, null) is { } once) once();
            foreach (var r in _rows.All())
            {
                if (!IsLive(r.Process))
                {
                    // Recorded for a process that never came up.
                    if (r.Starting && r.SeenAt < Now - StartingFor) _rows.Change(r.Process, x => x with { Starting = false }, save: false);
                    continue;
                }
                _ended.TryRemove(r.Process, out _);
                if (r.Starting) _rows.Change(r.Process, x => x with { Starting = false });
                if (r is { Known: true, Left: false }) RunsConversation?.Invoke(r.Process, r.Conversation);
                // What it is called now is what the user is told once it has ended.
                if (NameOf(r.Process) is { } name && name != r.Name) _rows.Change(r.Process, x => x with { Name = name });
                if (r.SeenAt < Now - TimeSpan.FromDays(1)) _rows.Change(r.Process, x => x with { SeenAt = Now });
            }
            SettleCards();
            foreach (var conversation in _rows.All().Select(r => r.Conversation).Distinct().ToList()) Follow(conversation);
            foreach (var over in _shared.Keys.Where(c => _rows.All().All(r => r.Conversation != c)).ToList()) _shared.Remove(over);
            foreach (var pid in _ended.Keys.Where(p => _rows.Get(p) is null)) _ended.TryRemove(pid, out _);
            _rows.Save();
        }
    }

    private List<AgentConversations.Row> RowsOf(string conversation) =>
        [.. _rows.All().Where(r => r.Conversation == conversation && !r.Starting).OrderBy(r => r.Claim).ThenBy(r => r.Process, StringComparer.Ordinal)];

    private void Follow(string conversation)
    {
        bool Runs(AgentConversations.Row r) => !r.Left && IsLive(r.Process);
        if (RowsOf(conversation).Count(Runs) > 1)
            foreach (var r in RowsOf(conversation).Where(r => r.FromDisk && Runs(r) && RunsNoAgent(r.Process)))
                _rows.Change(r.Process, x => x with { Left = true });

        var holder = RowsOf(conversation).FirstOrDefault(Runs);
        var handsOn = false;
        foreach (var from in RowsOf(conversation).Where(r => r.Process != holder?.Process && !Runs(r)))
        {
            if (holder is null && !IsLive(from.Process)) handsOn |= HandOn(from);
            if (holder is not null)
            {
                // A live shell's mailbox goes on; an ended process is let go in one step with whoever still mails it.
                if (!Move(from, holder)) { LookAgain(RetryAfter); continue; }
                // Mail on its way from another host still names the one that ended. Before it is forgotten here: until then the mail is kept.
                if (!IsLive(from.Process)) Resumed?.Invoke(from.Process, holder.Process);
                if (IsLive(from.Process)) Forget(from);
                else if (_mail.LetGo(from.Process, () => Forget(from))) LetGo?.Invoke(from.Process);
                else LookAgain(RetryAfter);
            }
            else if (IsLive(from.Process)) continue; // its shell still runs: the mail is in its mailbox
            // What another terminal posted about it also waits: it leads to the terminal its agent is resumed in.
            else if (_posts.WaitingOf(from.Process) is { Any: false } && !(from.Known && _posts.WasReplaced(from.Process))
                && !_posts.LeadsTo(from.Process) && !_surfaces.LeadsTo(from.Process) && _mail.LetGo(from.Process, () => Forget(from))) LetGo?.Invoke(from.Process);
            else if (from.SeenAt < Now - MaxAge)
            {
                ServerLog.Log($"conversation follow: nobody resumed {from.Process}'s conversation in {MaxAge.TotalDays:0} days; what waited for it is let go");
                _rows.Remove(from.Process);
                LetGo?.Invoke(from.Process); // before its answers go: the posts say which were never heard
                _posts.Answers.RemoveOwner(from.Process);
            }
        }
        Say(conversation, holder, handsOn, holder is null ? null : RowsOf(conversation).FirstOrDefault(r => r.Process != holder.Process && Runs(r)));
    }

    /// <summary>
    /// Nobody runs the conversation: what its agent was answered goes on to the backlog, at once if the agent had ended by then, else once
    /// nobody has resumed it for a while. True: some of it is still to go.
    /// </summary>
    private bool HandOn(AgentConversations.Row from)
    {
        if (Handoff is null) return false;
        var ended = _ended.GetOrAdd(from.Process, Now);
        var over = ended + AnswerHandoff.ResumeWithin;
        var result = Handoff.Pass(from.Process, from.Cwd, resumed: false, e => e.At >= ended || Now >= over);
        if (result == AnswerHandoff.Result.Waits) LookAgain(over - Now);
        if (result == AnswerHandoff.Result.NotNow) LookAgain(RetryAfter);
        return result != AnswerHandoff.Result.Done;
    }

    private bool Forget(AgentConversations.Row row)
    {
        _rows.Remove(row.Process);
        return true;
    }

    /// <summary>Why a process gets what waits for another when it did not resume its conversation: the words that begin the message, and its id.</summary>
    private sealed record GivenBy(string Words, string MessageId);

    /// <summary>Gives what waits for <paramref name="from"/> to <paramref name="to"/>. False: not (all) of it could be; tried again.</summary>
    /// <param name="why">What the agent is told first; null: it resumed the conversation.</param>
    private bool Move(AgentConversations.Row from, AgentConversations.Row to, GivenBy? why = null)
    {
        if (AddressOf(to.Process) is not { } address) return false;
        // What a backlog item has already is not given to anybody else.
        if (Handoff is not null && !IsLive(from.Process) && Handoff.Pass(from.Process, from.Cwd, resumed: true, _ => false) != AnswerHandoff.Result.Done) return false;
        var complete = _mail.Follow(from.Process, to.Process, address, AddressOf, out var mail);
        try { return MoveAsked(from, to, address, mail, why) && complete; }
        finally { if (mail > 0) MailArrived?.Invoke(to.Process); }
    }

    private bool MoveAsked(AgentConversations.Row from, AgentConversations.Row to, string address, int mail, GivenBy? why)
    {
        var waiting = _posts.WaitingOf(from.Process);
        if (waiting is null) return false;
        // Told before the questions move, under an id made from what it tells: a crash in between tells nobody twice.
        if (!Tell(from, to, address, waiting, why)) return false;
        if (!_surfaces.Follow(from.Process, to.Process, _posts, address.StartsWith('%') ? address : null)) return false;
        if (mail > 0 || waiting.Any)
            ServerLog.Log($"conversation follow: {to.Process} {(why is null ? "resumed the conversation" : "was given the questions")} of {from.Process}: " +
                $"{mail} message(s), {waiting.Answers.Count} answer(s) and {waiting.Open.Count} open question(s) are its now");
        return true;
    }

    private bool Tell(AgentConversations.Row from, AgentConversations.Row to, string address, PostStore.Waiting waiting, GivenBy? why)
    {
        var answers = Unmailed(from.Process, waiting);
        // An update nobody has read moves too, but waits for nothing.
        var open = waiting.Open.Where(AsksSomething).ToList();
        var errands = waiting.Open.Where(PostStore.ErrandWaits).ToList();
        if (answers.Count + open.Count + errands.Count == 0 && why is null) return true;
        var text = new StringBuilder(why?.Words ?? $"You resumed the conversation of a terminal that ended{(from.Name is { } n ? $" ({n})" : "")}. What waited for it is yours now.");
        foreach (var e in answers)
            text.Append(e.Type == Dismissed
                ? $"\n- the user dismissed {Asked(e.SurfaceId)} without an answer. Do not wait for one."
                : $"\n- the user answered: read it with {ReadWith(e.SurfaceId)}");
        foreach (var p in open)
            text.Append($"\n- still open: \"{TitleOf(p)}\" ({p.Id}). Its answer will come to you; wait for it with {ReadWith(p.AnswerThread)}. Do not ask it again.");
        foreach (var p in errands)
            text.Append($"\n- still to be done by the user: \"{TitleOf(p)}\" ({p.Id}). You are told here when it is done, or that it failed. Do not post it again.");
        var body = text.Length > ProcessMailboxes.MaxTextChars ? text.ToString(0, ProcessMailboxes.MaxTextChars) : text.ToString();
        var about = string.Join('\n', answers.Select(e => e.EventId).Concat(waiting.Open.Select(p => p.Id)).Prepend(from.Process));
        var id = "follow-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(about)))[..16].ToLowerInvariant();
        return Mail(why?.MessageId ?? id, to.Process, address, body);
    }

    /// <summary>A message from BeagleTerm itself, once per <paramref name="id"/>. False when it may be taken later.</summary>
    private bool Mail(string id, string to, string address, string body)
    {
        var sender = new ProcessMailboxes.Sender("beagleterm", null, null, "BeagleTerm", MessageRpcHandler.DaemonClientId, Verified: true);
        _mail.Remember(id, id, sender);
        var result = _mail.Enqueue(new(id, id, null, sender, address, to, body, "mailbox", Now));
        if (result is ProcessMailboxes.EnqueueResult.MailboxFull or ProcessMailboxes.EnqueueResult.StoreFull)
            ServerLog.Log($"conversation follow: {to} could not be told what is waiting ({result}); it is there all the same");
        if (result is ProcessMailboxes.EnqueueResult.Ok) MailArrived?.Invoke(to);
        return result is not (ProcessMailboxes.EnqueueResult.NotSaved or ProcessMailboxes.EnqueueResult.Upgrading);
    }

    /// <summary>The answers nobody reads in the mailbox: a reply to a notice is also a message there (<c>via: mailbox</c>).</summary>
    private List<SurfaceEvent> Unmailed(string process, PostStore.Waiting waiting)
    {
        var mailed = _posts.List(filter: p => p.From.ProcessId == process && p.Answer?.Via == "mailbox").Select(p => p.AnswerThread).ToHashSet(StringComparer.Ordinal);
        // An act that is mail of its own (AnswerMail) follows as that mail: told once, not again here.
        return [.. waiting.Answers.Where(e => !mailed.Contains(e.SurfaceId) && !_mail.HoldsAnswer(e.EventId))];
    }

    /// <summary>The messages that wait for an ended process, without those that only say the user dismissed something: nobody resumes an agent for that.</summary>
    private int? MailToRead(string process, PostStore.Waiting waiting) =>
        _mail.WaitingFor(process, except: waiting.Answers.Where(e => e.Type == Dismissed).Select(e => e.EventId).ToHashSet(StringComparer.Ordinal));

    /// <summary>What an act is when the user closed the question without an answer: an outcome to tell, not something to read.</summary>
    private const string Dismissed = "dismissed";

    private string Asked(string thread) =>
        _posts.List(filter: p => p.AnswerThread == thread).FirstOrDefault() is { } p ? $"\"{TitleOf(p)}\"" : "what it asked";

    /// <summary>A round is waited on by the protocol's id, the one its asker was given.</summary>
    private string ReadWith(string thread) =>
        _posts.List(filter: p => p.Round is not null && p.AnswerThread == thread).FirstOrDefault() is { } round ? $"`bctl notice wait {round.Round!.RoundId}`"
        : PostAsks.IdOfThread(thread) is { } id ? $"`bctl notice wait {id}`" : $"`bctl surface wait {thread}`";

    private static string TitleOf(Post p) => p.Title ?? p.Summary ?? "a notice";

    // ---- what the user sees --------------------------------------------------------------------------

    /// <summary>
    /// One Inbox notice per conversation that needs a word: something waits and nobody has resumed it, or two terminals run it.
    /// Updated in place, taken back when it is over.
    /// </summary>
    private void Say(string conversation, AgentConversations.Row? holder, bool handsOn, AgentConversations.Row? second)
    {
        var key = Category + "." + conversation;
        var shown = _posts.List(filter: p => p.Key == key && p.From.ProcessId is null).FirstOrDefault();
        var rows = RowsOf(conversation);
        if (second is null) _shared.Remove(conversation);
        string? title = null, body = null;
        var severity = "info";
        if (second is not null && holder is not null)
        {
            if (!_shared.TryGetValue(conversation, out var since)) _shared[conversation] = since = _time.GetUtcNow();
            if (_time.GetUtcNow() - since >= SecondAfter)
            {
                severity = "warning";
                // Both go by the conversation's name: only the address tells them apart.
                title = "One conversation runs in two terminals";
                body = $"{Called(second)} was resumed in terminal {AddressOf(second.Process) ?? second.Process} while terminal " +
                    $"{AddressOf(holder.Process) ?? holder.Process} still runs it. Messages, questions and answers stay with the one that ran it " +
                    "first. The other gets none of them until that one ends.";
                ServerLog.Log($"conversation follow: {second.Process} resumed the conversation {holder.Process} holds; it gets nothing until that one ends");
            }
            else
            {
                LookAgain(SecondAfter);
                return;
            }
        }
        else if (holder is null)
        {
            var ended = rows.Where(r => !IsLive(r.Process)).ToList();
            var counts = ended.Select(r => _posts.WaitingOf(r.Process) is { } w
                ? (Mail: MailToRead(r.Process, w), Answers: Unmailed(r.Process, w).Count(e => e.Type != Dismissed)) : (Mail: (int?)null, Answers: (int?)null)).ToList();
            if (counts.Any(c => c.Mail is null || c.Answers is null)) { LookAgain(RetryAfter); return; }
            var mail = counts.Sum(c => c.Mail!.Value);
            var answers = counts.Sum(c => c.Answers!.Value);
            if (mail + answers > 0)
            {
                var last = ended[^1];
                var what = string.Join(" and ", new[] { Count(mail, "message"), Count(answers, "answer") }.OfType<string>());
                title = $"{what} {(mail + answers == 1 ? "waits" : "wait")} for an agent that ended";
                var how = conversation.StartsWith(AgentConversations.UnknownPrefix, StringComparison.Ordinal)
                        ? "Which conversation it ran is not known, so no agent gets it by itself. What you answered stands on the card."
                    : ClaudeSessionOf(conversation) is { } session
                        ? $"Resume its conversation and it gets what waits:\n\n    claude --resume {session}"
                    : "Resume its conversation and it gets what waits.";
                if (handsOn && answers > 0)
                    how += $"\n\nIf nobody does within {AnswerHandoff.ResumeWithin.TotalMinutes:0} minutes, what you answered goes on to its backlog item, or to a new one.";
                body = $"{Called(last)} ended before it read {(mail + answers == 1 ? "it" : "them")}. {how}" +
                    (last.Cwd is { } cwd ? $"\n\nIt ran in {cwd}." : "");
            }
        }

        if (title is null)
        {
            if (shown is not null) _posts.Dismiss([shown.Id], null, reason: "withdrawn");
            foreach (var r in rows.Where(r => r.Told is not null)) _rows.Change(r.Process, x => x with { Told = null });
            return;
        }
        if (shown is not null)
        {
            if (shown.Title != title || shown.Body != body)
                _posts.Update(shown.Id, p => p with { Title = title, Body = body, Severity = severity, ReadAt = _posts.Snoozed(p) ? p.ReadAt : null, ClearedAt = null });
        }
        else if (rows.All(r => r.Told != title))
        {
            var (project, name) = ProjectOf(rows[0].Cwd);
            _posts.Add(new Post("", project, name, "update", severity, Category, key, title, body, null, [],
                new PostFrom(null, "BeagleTerm", null), default, default, null, null));
        }
        // On every row: whichever of them is still there tomorrow knows what the user was told (and may have dismissed).
        foreach (var r in rows.Where(r => r.Told != title)) _rows.Change(r.Process, x => x with { Told = title });
    }

    private static string? Count(int n, string what) => n == 0 ? null : n == 1 ? $"1 {what}" : $"{n} {what}s";

    private string Called(AgentConversations.Row r) => NameOf(r.Process) ?? r.Name ?? "An agent";

    private void LookAgain(TimeSpan after)
    {
        // Below nothing is "never" to a timer.
        if (after < TimeSpan.FromMilliseconds(50)) after = TimeSpan.FromMilliseconds(50);
        var at = Now + after;
        // The earliest counts: a pass looks at everything, and asks again for what is still to come.
        if (_again is not null && _lookAt > Now && _lookAt <= at) return;
        _again?.Dispose();
        _lookAt = at;
        _again = _time.CreateTimer(_ => Schedule(), null, after, Timeout.InfiniteTimeSpan);
    }
}
