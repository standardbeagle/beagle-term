using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>A question a press has answered, watched until it has left the screen. Only its watch writes to it.</summary>
internal sealed class AnsweredPrompt(string promptId, string fingerprint)
{
    private volatile bool _left;
    private long _awaySince;

    public string PromptId => promptId;
    public string Fingerprint => fingerprint;
    /// <summary>It is gone for good: the same words on the screen from now on are a new question.</summary>
    public bool Left { get => _left; set => _left = value; }
    /// <summary>Since when (UTC ticks) no look has found it on the screen; 0 while it is there.</summary>
    public long AwaySince { get => Volatile.Read(ref _awaySince); set => Volatile.Write(ref _awaySince, value); }
}

/// <summary>
/// An arrow a press typed, until the program's highlight shows that it was read. Until then an Enter would be read after it and
/// take another choice than the screen shows.
/// </summary>
/// <param name="from">The highlighted choice when it was typed.</param>
/// <param name="outputAt">When the program had last printed by then.</param>
internal sealed class UnseenArrow(string fingerprint, int from, DateTime? outputAt)
{
    private int _watched;

    public string Fingerprint => fingerprint;
    public int From => from;
    public DateTime? OutputAt => outputAt;
    /// <summary>True for the first caller, who starts its watch.</summary>
    public bool TakeWatch() => Interlocked.Exchange(ref _watched, 1) == 0;
}

/// <summary>One choice for a button: the program's exact words, and for a question BeagleTerm knows, what it does.</summary>
internal sealed record PromptChoiceView(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("note")] string? Note,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("effect")] string? Effect);

/// <summary>A question a terminal's program asks on its screen, as a view shows it and names it when a choice is pressed.</summary>
internal sealed record PromptView(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("detail")] IReadOnlyList<string> Detail,
    [property: JsonPropertyName("choices")] IReadOnlyList<PromptChoiceView> Choices);

/// <summary>
/// Answering an agent program's own menu from a button (<see cref="PromptReader"/> reads it; <c>process.answerPrompt</c>
/// presses it). The question may change, be answered or go away between the moment it was drawn and the press, so:
///
/// <list type="bullet">
/// <item>Its id covers the terminal, everything it says, and the count of all input so far. One key from anyone, or an
/// answer from another device, makes the id of a drawn question old.</item>
/// <item>A press names the id and the choice's exact words. The daemon reads the screen again under the terminal's lock for
/// typed input and right before each key. Anything but that same question ends the press; nothing is chosen.</item>
/// <item>The highlight is moved one arrow at a time and read back; Enter is pressed once, on the choice that was pressed.</item>
/// <item>An arrow the program has not shown an effect of may still be waiting for it. Until the highlight has moved, or the
/// question has been away for <see cref="PromptAwayFor"/> by the program's own doing, no press types anything: the program would read the arrow first and
/// the Enter would take another choice.</item>
/// <item>Only the user's window may press (the phone goes through one). An agent or <c>bctl</c> is refused.</item>
/// <item>An answered question is not offered again while it stays up, not even when the screen is blank for a moment as the
/// program redraws. Once it has been away for <see cref="PromptAwayFor"/>, the same words are a new question. The daemon
/// watches for that itself; it does not depend on a window looking. A program that asks the same again sooner than that is
/// answered in its terminal.</item>
/// </list>
///
/// The models are <c>tests/Statewalk/models/prompt-answer-race.kdl</c>, <c>prompt-asked-again.kdl</c> and
/// <c>prompt-late-arrow.kdl</c>. Three gaps stay: the program could change its question in the moment between the last read and
/// the Enter key; an arrow the user typed in the terminal may be unread too; and a program that prints for a second, without
/// its question and without reading its keys, still has the arrow before it.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The longest the highlight may take to reach the pressed choice.</summary>
    private static readonly TimeSpan PromptMoveBudget = TimeSpan.FromSeconds(2);
    /// <summary>How long an answered question is watched for leaving the screen.</summary>
    private static readonly TimeSpan PromptLeaveBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PromptPoll = TimeSpan.FromMilliseconds(20);
    /// <summary>How often an answered question that is still up is looked at.</summary>
    private static readonly TimeSpan PromptStillUpPoll = TimeSpan.FromMilliseconds(250);
    /// <summary>How long an answered question must be off the screen, without a break, to count as gone.</summary>
    internal static readonly TimeSpan PromptAwayFor = TimeSpan.FromSeconds(1);

    private void RegisterPromptMethods()
    {
        Register("process.answerPrompt", RpcWork.Plumbing, HandleAnswerPrompt);
        Feature("process.answerPrompt");
    }

    /// <summary>The question a waiting terminal asks, when it can be answered from a button; null otherwise.</summary>
    internal PromptView? PromptOf(ManagedProcess process, ActivityClassifier.Verdict? verdict) =>
        verdict?.State == ActivityClassifier.NeedsInput && LookAtPrompt(process) is { } seen ? ViewOf(seen) : null;

    /// <summary>
    /// Looks at the screen until an answered question has been away for <see cref="PromptAwayFor"/>, or its terminal ended. The
    /// only place that forgets one. A single look without it proves nothing: the program may be between two frames.
    /// </summary>
    private async Task WatchAnsweredPromptAsync(ManagedProcess process, AnsweredPrompt answered)
    {
        try
        {
            while (TryGetLiveProcess(process.Id, out var live) && ReferenceEquals(live, process))
            {
                var up = IsUp(process, answered);
                var now = ActivityClock.GetUtcNow().UtcTicks;
                if (up) answered.AwaySince = 0;
                else if (answered.AwaySince == 0) answered.AwaySince = now;
                else if (now - answered.AwaySince >= PromptAwayFor.Ticks)
                {
                    answered.Left = true;
                    return;
                }
                await Task.Delay(up ? PromptStillUpPoll : PromptPoll, ActivityClock);
            }
        }
        catch (Exception ex)
        {
            // Not forgotten, so it stays without buttons: the user answers in the terminal.
            ServerLog.Log($"process.answerPrompt: {process.Id} watching the answered question failed: {ex}");
        }
    }

    /// <summary>
    /// Looks at the screen until the highlight has left the place the arrow was typed at. The arrow was the first key after that
    /// place was read, so any move shows that it was read. Or until the arrow's question has been away for
    /// <see cref="PromptAwayFor"/> and the program has printed since it was last seen: a resize alone takes a question off the
    /// screen too. Nor is it away while the terminal's agent is not known, as at first after a live upgrade: no question is read then.
    /// </summary>
    private async Task WatchUnseenArrowAsync(ManagedProcess process, UnseenArrow arrow)
    {
        try
        {
            var awaySince = 0L;
            var seenAt = arrow.OutputAt;
            while (ReferenceEquals(process.UnseenArrow, arrow) && TryGetLiveProcess(process.Id, out var live) && ReferenceEquals(live, process))
            {
                // Before the look: output that lands after it then counts as printed since.
                var printed = process.LastOutputAt;
                var agent = process.DetectedAgent;
                var read = agent is not null && process.WatchFrame(styles: false) is { } screen ? PromptReader.Read(agent, screen.Frame) : null;
                var up = read?.Fingerprint == arrow.Fingerprint;
                var now = ActivityClock.GetUtcNow().UtcTicks;
                if (up) seenAt = printed;
                if (up || printed == seenAt || agent is null) awaySince = 0;
                else if (awaySince == 0) awaySince = now;
                if (up ? read!.Highlighted != arrow.From : awaySince != 0 && now - awaySince >= PromptAwayFor.Ticks)
                {
                    process.ForgetArrow(arrow);
                    return;
                }
                await Task.Delay(up ? PromptStillUpPoll : PromptPoll, ActivityClock);
            }
        }
        catch (Exception ex)
        {
            // Still unseen, so presses stay refused: the user answers in the terminal.
            ServerLog.Log($"process.answerPrompt: {process.Id} watching for an arrow's effect failed: {ex}");
        }
    }

    private void StartArrowWatch(ManagedProcess process, UnseenArrow arrow)
    {
        if (arrow.TakeWatch()) _ = Task.Run(() => WatchUnseenArrowAsync(process, arrow), CancellationToken.None);
    }

    private static bool IsUp(ManagedProcess process, AnsweredPrompt answered) =>
        process.WatchFrame(styles: false) is { } screen
        && PromptReader.Read(process.DetectedAgent, screen.Frame)?.Fingerprint == answered.Fingerprint;

    /// <param name="Users">How often the user had typed when it was read.</param>
    /// <param name="Others">How often anything else had.</param>
    private readonly record struct SeenPrompt(string Id, ReadPrompt Read, bool AppCursor, long Users, long Others);

    private static SeenPrompt? LookAtPrompt(ManagedProcess process)
    {
        // The counts first: a key that lands while the screen is read then makes this id old, never the other way round.
        var (users, others) = (process.Draft.UserInputSeq, process.Draft.OtherInputSeq);
        if (process.WatchFrame(styles: false) is not { } screen) return null;
        var read = PromptReader.Read(process.DetectedAgent, screen.Frame);
        if (read is null) return null;
        // Answered, and still up: the program is slow to take the answer down, or never took it. Its terminal says which.
        if (process.AnsweredPrompt is { Left: false } answered && read.Fingerprint == answered.Fingerprint) return null;
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{process.Id}\n{read.Fingerprint}\n{users}\n{others}")));
        return new SeenPrompt(id[..32], read, screen.Frame.Input?.AppCursor == true, users, others);
    }

    private static PromptView ViewOf(SeenPrompt seen)
    {
        var read = seen.Read;
        var choices = read.Choices.Select((c, i) => new PromptChoiceView(i, c.Label, c.Note, null, null));
        if (read.Kind == PromptKind.FolderTrust)
        {
            // Only a path under the question: any other line may change what a yes means (a home folder, a link that started it).
            var plain = read.Detail.Count == 1;
            choices = choices.Select(c => c.Label == PromptReader.TrustYes
                ? c with
                {
                    Title = "Trust folder",
                    Effect = "Claude can read, change and run files in this folder."
                             + (plain ? " It remembers the folder and will not ask again." : ""),
                }
                : c with { Title = "Don't trust, stop Claude", Effect = "This session ends and its task does not run. No files change." })
                .OrderBy(c => c.Label == PromptReader.TrustYes ? 0 : 1);
        }
        return new PromptView(seen.Id, read.Question, read.Detail, choices.ToList());
    }

    /// <summary>
    /// <c>process.answerPrompt {processId, promptId, choice, label}</c> → <c>{sent: true, confirmed}</c>: the user pressed the
    /// choice <c>choice</c> (its index, with its exact words in <c>label</c>) of the question <c>promptId</c>.
    /// <c>confirmed</c>: the question has left the screen. Refused with nothing chosen: <c>changed</c>, <c>answered</c>,
    /// <c>exited</c>, <c>not-moved</c>, <c>upgrading</c>, <c>draft-present</c>, <c>not-window</c>, <c>bad-request</c>.
    /// </summary>
    private async Task HandleAnswerPrompt(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (!client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the user can answer this question, in the BeagleTerm window or on a paired phone",
                new { reason = "not-window" }, ct);
            return;
        }
        if (request.GetStringParam("processId") is not { Length: > 0 and <= 128 } processId
            || request.GetStringParam("promptId") is not { Length: > 0 and <= 64 } promptId
            || request.GetStringParam("label") is not { Length: > 0 } label
            || request.GetParam("choice") is not { ValueKind: JsonValueKind.Number } index || !index.TryGetInt32(out var choice))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing 'processId', 'promptId', 'choice' or 'label'",
                new { reason = "bad-request" }, ct);
            return;
        }
        var refused = TryGetLiveProcess(processId, out var process)
            ? await PressAsync(process, promptId, choice, label, new InputCaller(client, request, null, new HashSet<string>(), null), ct)
            : InputOutcome.Exited;
        ServerLog.Log($"process.answerPrompt: {processId} {refused ?? "sent"}");
        if (refused is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, PromptRefusal(refused), new { processId, reason = refused }, ct);
            return;
        }
        var confirmed = await PromptLeavesAsync(process, ct);
        ActivityNudge?.Invoke();
        await client.ReplyAsync(request, new { sent = true, confirmed }, ct);
    }

    private static string PromptRefusal(string reason) => reason switch
    {
        "changed" => "Nothing was sent. The question changed.",
        "answered" => "Nothing was sent. This question was already answered.",
        "not-moved" => "Nothing was chosen. The program did not react to the arrow key. Answer it in its terminal.",
        "upgrading" => "Nothing was sent. This host's session server is being upgraded. Try again in a few seconds.",
        InputOutcome.Exited => "Nothing was sent. This terminal has ended.",
        InputOutcome.DraftPresent => "Nothing was sent. There is unsent text in this terminal. Answer it there.",
        InputOutcome.DeliveryUncertain or InputOutcome.Failed => "BeagleTerm can't tell whether the answer arrived. Look at the terminal.",
        _ => "Nothing was sent. Answer it in its terminal.",
    };

    /// <summary>Whether the question that was drawn still stands there, or why the press is refused.</summary>
    private string? CheckPress(ManagedProcess process, string promptId, int choice, string label, out SeenPrompt seen)
    {
        seen = default;
        if (!TryGetLiveProcess(process.Id, out var live) || !ReferenceEquals(live, process)) return InputOutcome.Exited;
        if (process.AnsweredPrompt?.PromptId == promptId) return "answered";
        if (process.CurrentActivity(ActivityClock.GetUtcNow().UtcDateTime)?.State != ActivityClassifier.NeedsInput
            || LookAtPrompt(process) is not { } now || now.Id != promptId) return "changed";
        seen = now;
        return choice >= 0 && choice < now.Read.Choices.Count && now.Read.Choices[choice].Label == label ? null : "changed";
    }

    /// <summary>Chooses <paramref name="choice"/> in the program's menu; null when its Enter was typed, else why nothing was.</summary>
    private async Task<string?> PressAsync(ManagedProcess process, string promptId, int choice, string label, InputCaller caller, CancellationToken ct)
    {
        if (CheckPress(process, promptId, choice, label, out _) is { } early) return early;
#if STATEWALK_SEAMS
        StatewalkSeams.At("prompt.answer.checked");
#endif
        var typing = TerminalInputWriter.InjectionLock(process);
        await typing.WaitAsync(ct);
        UnseenArrow? unseen = null;
        try
        {
            // Another device's press, or a program that moved on, while this one stood outside: ask again.
            if (CheckPress(process, promptId, choice, label, out var asked) is { } late) return late;
            if (process.UnseenArrow is { } before)
            {
                if (asked.Read.Fingerprint != before.Fingerprint || asked.Read.Highlighted == before.From)
                    return "not-moved";
                process.ForgetArrow(before);
            }
            var typed = 0;
            bool StillAsked(int highlighted) => LookAtPrompt(process) is { } now && now.Read.Fingerprint == asked.Read.Fingerprint
                && now.Read.Highlighted == highlighted && now.Users == asked.Users && now.Others == asked.Others + typed;

            var deadline = ActivityClock.GetUtcNow() + PromptMoveBudget;
            for (var at = asked.Read.Highlighted; at != choice;)
            {
                var (key, next) = choice > at ? ('B', at + 1) : ('A', at - 1);
                var from = at;
                var arrow = InputPayload.Raw(Convert.ToBase64String(Encoding.ASCII.GetBytes($"\u001b{(asked.AppCursor ? 'O' : '[')}{key}")));
                var moved = await Input.WriteAsync(process, () =>
                {
                    if (!StillAsked(from)) return null;
                    // Before the key, as with the Enter: a write that fails half-way may still have delivered it.
                    process.UnseenArrow = unseen = new UnseenArrow(asked.Read.Fingerprint, from, process.LastOutputAt);
                    // Recorded first, then looked: a live upgrade that freezes the terminal hands the record over, or is seen here.
                    if (!process.IsFrozen) return arrow;
                    process.UnseenArrow = unseen = null;
                    return null;
                }, InputPolicy.PromptAnswer, caller, ct);
                if (!moved.Written) return ReasonOf(moved);
                typed++;
                while (true)
                {
                    // The time before the look: only a look made after the deadline may say that nothing moved.
                    var overdue = ActivityClock.GetUtcNow() >= deadline;
                    if (StillAsked(next)) break;
                    if (LookAtPrompt(process) is { } other && other.Read.Fingerprint != asked.Read.Fingerprint) return "changed";
                    if (overdue) return "not-moved";
                    await Task.Delay(PromptPoll, ActivityClock, ct);
                }
                process.UnseenArrow = unseen = null;
                at = next;
            }

            var enter = InputPayload.Raw(Convert.ToBase64String("\r"u8));
            var answeredBefore = process.AnsweredPrompt;
            var answered = new AnsweredPrompt(promptId, asked.Read.Fingerprint);
            var sent = await Input.WriteAsync(process, () =>
            {
                if (process.IsFrozen || !StillAsked(choice)) return null;
                // Before the key, not after: no read in between may offer this question again.
                process.AnsweredPrompt = answered;
                return enter;
            }, InputPolicy.PromptAnswer, caller, CancellationToken.None);
            // A key that may have arrived counts as an answer: it is never pressed again.
            if (sent.Written || sent.Reason is InputOutcome.DeliveryUncertain or InputOutcome.Failed)
                _ = Task.Run(() => WatchAnsweredPromptAsync(process, answered), CancellationToken.None);
            else process.AnsweredPrompt = answeredBefore;
            return sent.Written ? null : ReasonOf(sent);
        }
        finally
        {
            if (unseen is { } left) StartArrowWatch(process, left);
            typing.Release();
        }

        string ReasonOf(InputOutcome o) => o.Reason is not (null or InputOutcome.NothingToWrite) ? o.Reason
            : process.IsFrozen ? "upgrading" : "changed";
    }

    /// <summary>Waits (bounded) until the answered question has left the screen; false when it has not.</summary>
    private async Task<bool> PromptLeavesAsync(ManagedProcess process, CancellationToken ct)
    {
        var deadline = ActivityClock.GetUtcNow() + PromptLeaveBudget;
        while (true)
        {
            if (process.AnsweredPrompt is not { Left: false } answered || !IsUp(process, answered)) return true;
            if (ActivityClock.GetUtcNow() >= deadline) return false;
            await Task.Delay(PromptPoll, ActivityClock, ct);
        }
    }
}
