using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer;

/// <summary>An item's place in its life: <c>queued → dispatching → delivered | uncertain</c>.</summary>
internal static class ChatQueueStates
{
    public const string Queued = "queued";
    /// <summary>Recorded on disk before the prompt is written to the agent. Found at load, it is <see cref="Uncertain"/>.</summary>
    public const string Dispatching = "dispatching";
    /// <summary>The agent accepted it. Never kept: a delivered item leaves the queue (and the file).</summary>
    public const string Delivered = "delivered";
    /// <summary>It may or may not have reached the agent. Resend or Discard; never replayed by itself.</summary>
    public const string Uncertain = "uncertain";
    /// <summary>
    /// Leaving for a thread of its own (<c>ChatQueueService.Threads</c>). Never sent from here while it is; on disk it proves
    /// that nobody sent it. A daemon from before threads reads it as <see cref="Queued"/>, which is what an undone move is.
    /// </summary>
    public const string Moving = "moving";
}

/// <summary>Why a queue stopped draining. Composed for the user: they are shown as written.</summary>
internal static class ChatQueuePauses
{
    public const string Stopped = "You stopped the turn.";
    public const string Failed = "The last turn failed.";
    public const string Permission = "The agent asked for permission.";
    public const string Exited = "The agent is not running.";
    public const string InterruptTimedOut = "The turn did not stop in time, so nothing was sent.";
    public const string Restored = "Restored after a restart.";
    /// <summary>The next daemon cannot tell, so it does not send them again by itself.</summary>
    public const string MaybeSent = "BeagleTerm can't tell whether one of these prompts was already sent before the restart. Check, then press Continue.";
    /// <summary>Written by a server that did not record it.</summary>
    public const string Unknown = "BeagleTerm can't tell whether you had stopped this queue before the restart.";
    /// <summary>Another program held the file at the start, and the chat went on meanwhile.</summary>
    public const string ReadLate = "BeagleTerm could read these earlier prompts only now. Check that they still make sense, then press Continue.";
    public const string FreshSession = "The agent started a fresh conversation. Check that these prompts still make sense, then press Continue.";
    public const string NotSaved = "The queue could not be saved, so nothing was sent.";
    public const string ThreadFailed = "The thread's folder could not be made, so the prompt is still here.";
    public const string ThreadNotStarted = "The thread did not start, so the prompt is still here.";
    /// <summary>A /claude chat handed over to a terminal (D8): held until Back to chat, which takes the queue over.</summary>
    public const string InTerminal = "Continuing in a terminal — the queue waits until you come back to the chat.";
    /// <summary>The CLI has no sign-in, or one that no longer holds; a sign-in on the chat's host sends the refused message again.</summary>
    public const string SignedOut = "Claude is signed out.";
    public const string LimitReached = "Claude's usage limit is reached.";
    public const string LimitOver = "Claude's usage limit is over. Press Continue to send this.";
    /// <summary>A finished thread was stopped; it starts again for this (docs/design/chat-threads.md §4.3).</summary>
    public const string Resting = "Claude is starting again. This is sent as soon as it is ready.";
    /// <summary>The capacity provider gave no room to start it in time; it is asked again.</summary>
    public const string NoRoom = "Waiting for room to start another agent on this computer.";
    public const string WakeFailed = "Claude could not be started again. Press Continue to try again.";
    /// <summary>Its start was asked for and nobody can tell whether it runs, so it is not started again by itself.</summary>
    public const string WakeUnsure = "BeagleTerm can't tell whether Claude started again. Check that it isn't running already, then press Continue to try again.";
}

/// <summary>One prompt waiting for its turn. Mutated only under its queue's gate.</summary>
internal sealed class ChatQueueItem
{
    public required string Id { get; init; }
    public required string Text { get; set; }
    public string State { get; set; } = ChatQueueStates.Queued;
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>Added by Interrupt &amp; send (or Send now while a turn ran): it goes before the rest.</summary>
    public bool Interrupt { get; set; }

    /// <summary>Claude did not take it (<see cref="ChatRefusal"/>): it goes before the rest, behind those refused earlier.</summary>
    public bool Refused { get; init; }

    /// <summary>Which request for a thread this is: a folder made for one the user undid is not the next one's.</summary>
    public object? Move { get; set; }
    /// <summary>While <see cref="ChatQueueStates.Moving"/>: the thread's folder once it is made. Not kept on disk.</summary>
    public ChatThreadPlace? Place { get; set; }
    /// <summary>A window is starting the thread's agent.</summary>
    public bool Claimed { get; set; }
    /// <summary>Read back as moving: this is the chat's own copy (<c>SettleRecoveredMoves</c>).</summary>
    public bool Recovered { get; set; }
    public ITimer? MoveTimer { get; set; }
    /// <summary>The thread has its slot among the agents that may run at once (<see cref="ChatQueueService.Slots"/>).</summary>
    public bool HasSlot { get; set; }
    /// <summary>Why it has none yet, in words for the user.</summary>
    public string? SlotWait { get; set; }

    /// <summary>Nothing is asked about it (any more): it was judged, stays by rule, or the user decided. Not kept on disk.</summary>
    public bool Judged { get; set; }
    /// <summary>The question open about it, if one is. An edit or a move takes it away, and its answer is then nobody's.</summary>
    public object? Question { get; set; }
    /// <summary>It looks like separate work: the judge's short title for it.</summary>
    public string? Suggested { get; set; }
    /// <summary>The judge answered that it belongs here, or that it cannot tell.</summary>
    public bool JudgedStays { get; set; }
    /// <summary>It is on its way to a thread because the user followed the mark.</summary>
    public bool MovedOnMark { get; set; }
    /// <summary>It is moving by itself, under this title: whatever goes wrong, it is sent here as if it had never moved.</summary>
    public string? AutoTitle { get; set; }

    public Dictionary<string, object?> ToWire() => new()
    {
        ["id"] = Id,
        ["text"] = Text,
        ["state"] = State,
        ["createdAt"] = CreatedAt.ToUnixTimeMilliseconds(),
        ["interrupt"] = Interrupt,
        ["waiting"] = SlotWait,
        ["suggested"] = Suggested,
        ["auto"] = AutoTitle,
        // The folder is ready and nobody has started the thread: the window that asked does.
        ["thread"] = Place is { } place && !Claimed
            ? new Dictionary<string, object?> { ["cwd"] = place.Cwd, ["branch"] = place.Branch, ["uncommitted"] = place.Uncommitted }
            : null,
    };

    private sealed record Line(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("createdAt")] long CreatedAt,
        [property: JsonPropertyName("interrupt")] bool Interrupt,
        [property: JsonPropertyName("refused"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Refused = false);

    /// <summary>The item as one line of its queue file.</summary>
    public string ToLine() => JsonSerializer.Serialize(new Line(Id, Text, State, CreatedAt.ToUnixTimeMilliseconds(), Interrupt, Refused));

    /// <summary>An item read back from its queue file, or null for a line that is not one.</summary>
    public static ChatQueueItem? FromLine(string line)
    {
        try
        {
            var l = JsonSerializer.Deserialize<Line>(line);
            if (l is null || string.IsNullOrEmpty(l.Id) || l.Text is null) return null;
            return new ChatQueueItem
            {
                Id = l.Id,
                Text = l.Text,
                State = l.State is ChatQueueStates.Queued or ChatQueueStates.Dispatching or ChatQueueStates.Uncertain or ChatQueueStates.Moving
                    ? l.State : ChatQueueStates.Queued,
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(l.CreatedAt),
                Interrupt = l.Interrupt,
                Refused = l.Refused,
            };
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>A queue at one moment, for the wire. Copied under the gate, so it can go anywhere.</summary>
internal sealed record ChatQueueSnapshot(
    IReadOnlyList<Dictionary<string, object?>> Items,
    string? Paused,
    bool HeldForUpgrade,
    string? Interrupting,
    IReadOnlyList<Dictionary<string, object?>> Threads,
    // A thread's result waits for the user's next message, which must then go through the queue.
    bool Telling,
    // What this chat's project does with messages that look separate, and since when nothing is judged; null: no judge here.
    Dictionary<string, object?>? Judge = null,
    // What is listed here is not on disk: a restart now would lose it. It is written again until it is.
    bool NotSaved = false,
    // Why the last save failed; null when everything is on disk.
    string? SaveProblem = null,
    // A prompt waits only because it cannot be saved: the user may send it all the same.
    bool CanSendUnsaved = false,
    // Claude refused a message, and the queue waits for a sign-in or for the end of a limit.
    Dictionary<string, object?>? Refusal = null)
{
    public static readonly ChatQueueSnapshot Empty = new([], null, false, null, [], false);

    public Dictionary<string, object?> ToWire() => new()
    {
        ["items"] = Items,
        ["paused"] = Paused,
        ["heldForUpgrade"] = HeldForUpgrade,
        ["interrupting"] = Interrupting,
        ["threads"] = Threads,
        ["telling"] = Telling,
        ["judge"] = Judge,
        ["notSaved"] = NotSaved,
        ["saveProblem"] = SaveProblem,
        ["canSendUnsaved"] = CanSendUnsaved,
        ["refusal"] = Refusal,
    };
}

/// <summary>A queue op the user asked for that cannot be done. The message is composed for the user.</summary>
internal sealed class ChatQueueRefusedException(string message) : Exception(message);

/// <summary>
/// What the queue needs of the agent behind a chat — the seam a second adapter (<c>/claude</c>, D2b) plugs
/// into. Facts flow the other way through <see cref="ChatQueueService"/>'s <c>On…</c> methods.
/// </summary>
internal interface IChatQueueAgent
{
    /// <summary>A turn is open.</summary>
    bool IsTurnRunning(string chatId);

    /// <summary>There is an agent behind the chat now.</summary>
    bool IsReady(string chatId) => true;

    /// <summary>The agent is blocked on a question to the user (a permission prompt).</summary>
    bool HasPendingQuestion(string chatId);

    /// <summary>
    /// Starts a turn with <paramref name="text"/>. Throws, synchronously, when the agent refuses it (a turn
    /// already running, the agent gone). <paramref name="accepted"/> runs once the turn is claimed and
    /// before the prompt is written, so whatever it sends is ordered ahead of the turn's output.
    /// </summary>
    void StartTurn(string chatId, string text, Action accepted);

    /// <summary>A message of the user's went to the agent through the queue, as they typed it.</summary>
    void Sent(string chatId, string text) { }

    /// <summary>Completes when the messages that went to the agent are in the chat's record on file; faults when they could not be written.</summary>
    Task SavedAsync(string chatId) => Task.CompletedTask;

    /// <summary>What was said last in the chat, for the judge (<see cref="ThreadJudge"/>).</summary>
    ChatRecent RecentOf(string chatId) => ChatRecent.None;

    /// <summary>Asks the agent to cancel its running turn. The turn's end says whether it did.</summary>
    void Interrupt(string chatId);
}
