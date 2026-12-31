using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Agents;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the <c>/claude</c> queue adapter needs of the daemon's processes: a live chat's turn state, and a write
/// into its stdin through the daemon's one input writer. <see cref="ProcessRpcHandler"/> implements it; tests fake it.
/// </summary>
internal interface IClaudeChatProcesses
{
    /// <summary>The turn state of a live <c>/claude</c> chat that can be written to now, or null (gone, exited, read-only).</summary>
    AgentTurnSnapshot? TurnsOf(string processId);

    /// <summary>
    /// Writes <paramref name="bytes"/> to the chat's stdin; <paramref name="turnStart"/> makes it a turn's prompt (B11).
    /// Throws when it was not written.
    /// </summary>
    void Write(string processId, byte[] bytes, bool turnStart);

    /// <summary>Puts a prompt into the chat's record as the user typed it, before it is written.</summary>
    void RecordPrompt(string processId, string text);

    /// <summary>Completes when that is on file (<see cref="ManagedProcess.Saved"/>).</summary>
    Task SavedAsync(string processId) => Task.CompletedTask;
}

/// <summary>
/// The prompt queue's view of a <c>/claude</c> chat (design §6.1, D2b): a pipes <see cref="ManagedProcess"/> speaking
/// stream-json. The daemon builds the stream-json user message itself and starts the turn through the turn tracking
/// (<c>WriteTurnStart</c>, through <see cref="TerminalInputWriter"/>), so draining never depends on an attached window.
///
/// <para>
/// The facts it turns into the queue's <c>On…</c> calls:
/// <list type="bullet">
/// <item>A turn's end (<see cref="OnTurnAnnounced"/>): the <c>result</c> line's outcome. A turn the daemon or the user
/// asked to interrupt that ends with a <c>result</c> (whatever the result says — the CLI reports an interrupted turn as
/// an error) ended <c>cancelled</c>; an exit is still an exit.</item>
/// <item>A turn Claude refused, signed out or out of its limit (<see cref="ClaudeTurnSoFar"/>): the message is the queue's again.</item>
/// <item>Stop from a client (<see cref="OnClientInput"/>: a <c>control_request</c> <c>interrupt</c> on stdin): the
/// queue pauses, as ACP's <c>acp.abort</c> does.</item>
/// <item>A permission prompt (<c>can_use_tool</c>, which also carries <c>AskUserQuestion</c>) still unanswered after
/// <see cref="PermissionGrace"/> pauses the queue. The window answers some prompts by itself (its auto-approve
/// modes) within milliseconds; those are not the user's to decide and do not pause it. Answered, withdrawn
/// (<c>control_cancel_request</c>) or ended with its turn, a prompt is no longer pending.</item>
/// <item>A restart's adoption (<see cref="ExpectAdoption"/>): decided on the first thing that says how the new CLI
/// started. The real CLI sends no <c>system/init</c> before its first prompt, and the first prompt may be the one the
/// queue holds, so its answer to a control request (the window's <c>initialize</c>) decides too: a CLI whose
/// <c>--resume</c> names no conversation answers nothing and exits. An init that comes first decides by the
/// conversation it names.</item>
/// </list>
/// </para>
/// </summary>
internal sealed class ClaudeChatQueueAgent : IChatQueueAgent, IDisposable
{
    private readonly IClaudeChatProcesses _processes;
    private readonly TimeProvider _time;
    private ChatQueueService? _queue;

    /// <summary>The turn ordinal an interrupt was asked of, per chat: that turn's end is a cancellation.</summary>
    private readonly ConcurrentDictionary<string, long> _interrupted = new(StringComparer.Ordinal);

    /// <summary>Unanswered permission prompts per chat, by request id, with the timer that pauses the queue.</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ITimer>> _pending = new(StringComparer.Ordinal);

    /// <summary>A restart waiting for its CLI's init: new chat → (old chat, the conversation its <c>--resume</c> named).</summary>
    private readonly ConcurrentDictionary<string, (string OldChat, string? ResumeSessionId)> _adoptions = new(StringComparer.Ordinal);

    /// <summary>The conversation each chat's CLI announced in its init line (D8 hands that conversation to a terminal).</summary>
    private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal);

    /// <summary>What the user changed in each chat whose CLI this daemon started.</summary>
    private readonly ConcurrentDictionary<string, ClaudeChatSettings> _settings = new(StringComparer.Ordinal);

    /// <summary>What the CLI said last in the turn that is ending: its <c>result</c> line comes just before the end is announced.</summary>
    private readonly ConcurrentDictionary<string, string> _lastMessages = new(StringComparer.Ordinal);

    /// <summary>What the turn of each chat has done so far, and the end of a limit that is used up, as the stream reported it.</summary>
    private readonly ConcurrentDictionary<string, ClaudeTurnSoFar> _turnSoFar = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _limitUntil = new(StringComparer.Ordinal);

    /// <summary>Enough of a last message for the card that shows it; the conversation itself is one press away.</summary>
    private const int MaxLastMessageChars = 2000;

    /// <summary>What was said last in each chat, for the judge. Gone with the chat's CLI.</summary>
    private readonly ConcurrentDictionary<string, ChatRecent> _recent = new(StringComparer.Ordinal);

    private int _disposed;

    public ClaudeChatQueueAgent(IClaudeChatProcesses processes, TimeProvider? time = null)
    {
        _processes = processes;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How long a permission prompt may stay unanswered before it pauses the queue.</summary>
    public TimeSpan PermissionGrace { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The queue this adapter feeds. Set once, right after the queue is built over this adapter.</summary>
    public ChatQueueService Queue
    {
        get => _queue ?? throw new InvalidOperationException("The queue is not wired");
        set => _queue = value;
    }

    // ---- IChatQueueAgent ------------------------------------------------------------------------------

    public bool IsTurnRunning(string chatId) => _processes.TurnsOf(chatId)?.Running ?? false;

    public bool IsReady(string chatId) => _processes.TurnsOf(chatId) is not null;

    public bool HasPendingQuestion(string chatId) => _pending.TryGetValue(chatId, out var p) && !p.IsEmpty;

    public void StartTurn(string chatId, string text, Action accepted)
    {
        var turns = _processes.TurnsOf(chatId) ?? throw new KeyNotFoundException("The chat is not running.");
        if (turns.Running) throw new InvalidOperationException("Claude is still answering.");
        // Claimed: what `accepted` sends (the prompt as the user's message) goes ahead of the turn's announcements.
        accepted();
        _processes.Write(chatId, UserMessage(text), turnStart: true);
    }

    public ChatRecent RecentOf(string chatId) => _recent.TryGetValue(chatId, out var recent) ? recent : ChatRecent.None;

    public void Sent(string chatId, string text)
    {
        _turnSoFar[chatId] = new ClaudeTurnSoFar { Message = text };
        _processes.RecordPrompt(chatId, text);
        Said(chatId, text);
    }

    /// <summary>
    /// A message of the user's goes to the CLI, from the queue or typed (whose write records it, <see cref="ManagedProcess.WriteTurnStart"/>).
    /// A command of the CLI's own says nothing of the work.
    /// </summary>
    private void Said(string chatId, string text)
    {
        if (!text.TrimStart().StartsWith('/')) _recent.AddOrUpdate(chatId, _ => ChatRecent.None.WithMessage(text), (_, r) => r.WithMessage(text));
    }

    public Task SavedAsync(string chatId) => _processes.SavedAsync(chatId);

    public void Interrupt(string chatId)
    {
        if (_processes.TurnsOf(chatId) is { Running: true } turns) _interrupted[chatId] = turns.TurnOrdinal;
        _processes.Write(chatId, InterruptRequest(), turnStart: false);
    }

    // ---- facts --------------------------------------------------------------------------------------------

    /// <summary>A turn announcement of the chat's process (<see cref="ManagedProcess.TurnObserved"/>).</summary>
    public void OnTurnAnnounced(string chatId, AgentTurnAnnouncement announcement)
    {
        if (announcement.Kind == AgentTurnKinds.Began) Queue.Post(q => q.OnThreadTurnBeganAsync(chatId));
        if (announcement.Kind != AgentTurnKinds.Ended) return;
        var state = announcement.State;
        // An "ended"-kind change to an OPEN turn (it became uncertain, an error was noted) ended nothing.
        if (state.CompletedOrdinal == 0 || state.Running) return;
        // The outcome of the turn this announcement ended; one that ended none (a flag changed) has none.
        var outcome = state.LastOutcome is { } last && last.Ordinal == state.CompletedOrdinal ? last.Outcome : null;
        if (_interrupted.TryGetValue(chatId, out var asked) && asked <= state.CompletedOrdinal)
        {
            _interrupted.TryRemove(new KeyValuePair<string, long>(chatId, asked));
            if (asked == state.CompletedOrdinal && outcome != AgentTurnOutcomes.Exited) outcome = AgentTurnOutcomes.Cancelled;
        }
        // A turn that ended took its prompts with it: nothing it asked can still be answered.
        ClearPending(chatId);
        _lastMessages.TryRemove(chatId, out var message);
        var turn = _turnSoFar.TryRemove(chatId, out var sofar) ? sofar : null;
        if (turn?.Next is { } next) _turnSoFar.TryAdd(chatId, next);
        var refusal = outcome is AgentTurnOutcomes.Cancelled or AgentTurnOutcomes.Exited ? null
            : turn?.Refusal(_limitUntil.TryGetValue(chatId, out var until) ? until : null, _time.GetUtcNow());
        if (refusal is not null) Queue.Post(q => q.OnRefusedAsync(chatId, state.CompletedOrdinal, refusal));
        else
        {
            Queue.Post(q => q.OnTurnEndedAsync(chatId, state.CompletedOrdinal, outcome));
            if (outcome == AgentTurnOutcomes.Done && turn is { Worked: true, Refused: null }) Queue.Post(q => q.OnAnsweredAsync(chatId));
        }
        Queue.Post(q => q.OnThreadTurnEndedAsync(chatId, state.CompletedOrdinal, outcome, message));
    }

    /// <summary>A fact from the chat's stdout (<see cref="ClaudeStreamWatcher"/>).</summary>
    public void OnOutputFact(string chatId, ClaudeFact fact)
    {
        switch (fact.Kind)
        {
            case ClaudeFactKind.Init:
                if (fact.Id is { Length: > 0 } announced) _sessions[chatId] = announced;
                if (fact.Detail is { } mode) SettingsOf(chatId)?.InMode(mode);
                Adopt(chatId, resumed => string.Equals(resumed, fact.Id, StringComparison.OrdinalIgnoreCase));
                break;
            case ClaudeFactKind.ModeChanged:
                SettingsOf(chatId)?.InMode(fact.Detail!);
                break;
            case ClaudeFactKind.Answered:
                SettingsOf(chatId)?.Answered(fact.Id!, refused: fact.Detail is not null);
                // The CLI's answer to a control request: it is up, and it does not get this far when --resume failed.
                Adopt(chatId, _ => true);
                break;
            case ClaudeFactKind.PermissionAsked:
                OnPermissionAsked(chatId, fact.Id!);
                break;
            case ClaudeFactKind.PermissionWithdrawn:
                Settle(chatId, fact.Id!);
                break;
            case ClaudeFactKind.Acted:
                TurnOf(chatId).Works();
                break;
            case ClaudeFactKind.Refused:
                TurnOf(chatId).Refused = (fact.Detail!, fact.Id!);
                break;
            case ClaudeFactKind.Limit:
                if (fact.Id == "rejected" && long.TryParse(fact.Detail, out var end)) _limitUntil[chatId] = DateTimeOffset.FromUnixTimeMilliseconds(end);
                else if (fact.Id != "rejected") _limitUntil.TryRemove(chatId, out _);
                break;
            case ClaudeFactKind.Said:
                if (fact.Detail != ClaudeStreamFacts.FromTheCli) TurnOf(chatId).Works();
                _recent.AddOrUpdate(chatId, _ => ChatRecent.None.WithAnswer(fact.Id!), (_, r) => r.WithAnswer(fact.Id!));
                break;
            case ClaudeFactKind.Result:
                // The watcher reads the CLI's own bytes, ahead of the redaction what leaves the daemon goes through.
                if (string.IsNullOrWhiteSpace(fact.Id)) _lastMessages.TryRemove(chatId, out _);
                else _lastMessages[chatId] = ChatThread.Cut(SecretText.Redact(fact.Id.Trim()), MaxLastMessageChars);
                break;
        }
    }

    /// <summary>Made here for a turn whose start this daemon did not see (a live upgrade).</summary>
    private ClaudeTurnSoFar TurnOf(string chatId) => _turnSoFar.GetOrAdd(chatId, _ => new ClaudeTurnSoFar());

    /// <summary>Gives the chat the queue it was started to take, once. <paramref name="resumeTook"/>: did the
    /// conversation it was asked to resume come back.</summary>
    private void Adopt(string chatId, Func<string, bool> resumeTook)
    {
        if (!_adoptions.TryRemove(chatId, out var adoption)) return;
        var proven = adoption.ResumeSessionId is { } resumed && resumeTook(resumed);
        Queue.Post(q => q.AdoptAsync(chatId, adoption.OldChat, proven));
    }

    /// <summary>
    /// A client wrote <paramref name="bytes"/> to the chat's stdin. Called BEFORE the write, so a Stop is the queue's
    /// fact before the CLI can answer it.
    /// </summary>
    public void OnClientInput(string chatId, ReadOnlySpan<byte> bytes)
    {
        foreach (var fact in ClaudeStreamFacts.ReadInput(bytes))
        {
            switch (fact.Kind)
            {
                case ClaudeFactKind.Interrupt:
                    if (_processes.TurnsOf(chatId) is { Running: true } turns) _interrupted[chatId] = turns.TurnOrdinal;
                    Queue.Post(q => q.OnUserStopAsync(chatId));
                    break;
                case ClaudeFactKind.SettingAsked:
                    SettingsOf(chatId)?.Asked(fact.Id!, fact.Detail!);
                    break;
                case ClaudeFactKind.Answered:
                    Settle(chatId, fact.Id!);
                    break;
            }
        }
    }

    /// <summary>
    /// A client's prompt goes to the CLI: called once the write is let through, so one that is refused leaves no trace here.
    /// </summary>
    /// <param name="duringTurn">A turn runs: this one is the next turn's, and what is known of the running one stays.</param>
    public void OnClientPrompt(string chatId, ReadOnlySpan<byte> bytes, bool duringTurn)
    {
        foreach (var fact in ClaudeStreamFacts.ReadInput(bytes))
        {
            if (fact.Kind != ClaudeFactKind.Prompt) continue;
            var turn = new ClaudeTurnSoFar { Message = fact.Detail is null ? fact.Id : null };
            if (duringTurn) TurnOf(chatId).Then(turn);
            else _turnSoFar[chatId] = turn;
            if (fact.Id is { Length: > 0 }) Said(chatId, fact.Id);
        }
    }

    /// <summary>The conversation the chat's CLI announced (its init's <c>session_id</c>), or null before the init.</summary>
    public string? SessionIdOf(string chatId) => _sessions.TryGetValue(chatId, out var id) ? id : null;

    /// <summary>The chat's CLI was started again on <paramref name="sessionId"/> and answered, before any init line.</summary>
    public void Resumed(string chatId, string sessionId) => _sessions[chatId] = sessionId;

    /// <summary>What was changed in the chat since its CLI was started, or null for one not seen from its start (a live
    /// upgrade took it over).</summary>
    public ClaudeChatSettings? SettingsOf(string chatId) => _settings.TryGetValue(chatId, out var settings) ? settings : null;

    /// <summary>The chat's CLI starts here, before its first byte is read: with <paramref name="settings"/> when it is one
    /// started again, else with none.</summary>
    public void Started(string chatId, ClaudeChatSettings? settings = null) => _settings[chatId] = settings ?? new ClaudeChatSettings();

    /// <summary>The chat's CLI is gone. <paramref name="pauseReason"/>: why, when it is not just an exit (a handover).</summary>
    public void OnExited(string chatId, string? pauseReason = null)
    {
        ClearPending(chatId);
        _interrupted.TryRemove(chatId, out _);
        _adoptions.TryRemove(chatId, out _);
        _sessions.TryRemove(chatId, out _);
        _settings.TryRemove(chatId, out _);
        _lastMessages.TryRemove(chatId, out _);
        _recent.TryRemove(chatId, out _);
        _turnSoFar.TryRemove(chatId, out _);
        _limitUntil.TryRemove(chatId, out _);
        Queue.Post(q => q.OnAgentExitedAsync(chatId, pauseReason));
    }

    /// <summary>
    /// <paramref name="newChat"/> restarts <paramref name="oldChat"/> and takes its queue once its CLI is up (its
    /// first control answer, or its init): it drains when the conversation <paramref name="resumeSessionId"/> came
    /// back, and pauses otherwise ("fresh conversation"). Registered before the new process's first byte is read.
    /// </summary>
    public void ExpectAdoption(string newChat, string oldChat, string? resumeSessionId)
        => _adoptions[newChat] = (oldChat, resumeSessionId);

    /// <summary>
    /// A restart waits to take <paramref name="oldChat"/>'s queue. The window forgets the chat it restarted once the
    /// new CLI has announced itself — which the daemon has heard first — so its close must not delete what the
    /// adoption is about to move.
    /// </summary>
    public bool AdoptionPendingFor(string oldChat) => _adoptions.Values.Any(a => a.OldChat == oldChat);

    private void OnPermissionAsked(string chatId, string requestId)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        var pending = _pending.GetOrAdd(chatId, _ => new ConcurrentDictionary<string, ITimer>(StringComparer.Ordinal));
        var timer = _time.CreateTimer(_ =>
        {
            if (_pending.TryGetValue(chatId, out var still) && still.ContainsKey(requestId))
                Queue.Post(q => q.OnPermissionRequestedAsync(chatId));
        }, null, PermissionGrace, Timeout.InfiniteTimeSpan);
        if (!pending.TryAdd(requestId, timer)) timer.Dispose();
    }

    private void Settle(string chatId, string requestId)
    {
        if (_pending.TryGetValue(chatId, out var pending) && pending.TryRemove(requestId, out var timer)) timer.Dispose();
    }

    private void ClearPending(string chatId)
    {
        if (!_pending.TryRemove(chatId, out var pending)) return;
        foreach (var timer in pending.Values) timer.Dispose();
    }

    // ---- the stream-json the daemon writes ----------------------------------------------------------------

    /// <summary>The stream-json user envelope the CLI reads a prompt from, one line.</summary>
    internal static byte[] UserMessage(string text) => Line(w =>
    {
        w.WriteString("type", "user");
        w.WriteStartObject("message");
        w.WriteString("role", "user");
        w.WriteString("content", text);
        w.WriteEndObject();
    });

    /// <summary>A <c>control_request</c> <c>interrupt</c>, one line. Its id says it is the queue's own.</summary>
    internal static byte[] InterruptRequest() => Line(w =>
    {
        w.WriteString("type", "control_request");
        w.WriteString("request_id", "bt-queue-" + Guid.NewGuid().ToString("N"));
        w.WriteStartObject("request");
        w.WriteString("subtype", "interrupt");
        w.WriteEndObject();
    });

    /// <summary>A <c>control_request</c> <c>initialize</c>, one line: a CLI whose <c>--resume</c> took answers it.</summary>
    internal static byte[] InitializeRequest() => Line(w =>
    {
        w.WriteString("type", "control_request");
        w.WriteString("request_id", "bt-queue-" + Guid.NewGuid().ToString("N"));
        w.WriteStartObject("request");
        w.WriteString("subtype", "initialize");
        w.WriteEndObject();
    });

    /// <summary><see cref="InitializeRequest"/> and the settings to take up, as one write: the next message can only come after them.</summary>
    internal static byte[] StartAgainRequests(ClaudeChatSettings settings) =>
        [.. InitializeRequest(), .. settings.Requests().SelectMany(request => Line(w =>
        {
            w.WriteString("type", "control_request");
            w.WriteString("request_id", "bt-queue-" + Guid.NewGuid().ToString("N"));
            w.WritePropertyName("request");
            w.WriteRawValue(request);
        }))];

    private static byte[] Line(Action<Utf8JsonWriter> body)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        var bytes = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(bytes);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        foreach (var chat in _pending.Keys.ToList()) ClearPending(chat);
    }
}
