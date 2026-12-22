using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>A question a press has answered. <paramref name="Fingerprint"/> is null once it was seen to leave the screen.</summary>
internal sealed record AnsweredPrompt(string PromptId, string? Fingerprint);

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
/// <item>Only the user's window may press (the phone goes through one). An agent or <c>bctl</c> is refused.</item>
/// </list>
///
/// The model is <c>tests/Statewalk/models/prompt-answer-race.kdl</c>. One gap stays: the program could change its question in
/// the moment between the last read and the Enter key.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The longest the highlight may take to reach the pressed choice.</summary>
    private static readonly TimeSpan PromptMoveBudget = TimeSpan.FromSeconds(2);
    /// <summary>How long an answered question is watched for leaving the screen.</summary>
    private static readonly TimeSpan PromptLeaveBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PromptPoll = TimeSpan.FromMilliseconds(20);

    private void RegisterPromptMethods()
    {
        Register("process.answerPrompt", RpcWork.Plumbing, HandleAnswerPrompt);
        Feature("process.answerPrompt");
    }

    /// <summary>The question a waiting terminal asks, when it can be answered from a button; null otherwise.</summary>
    internal PromptView? PromptOf(ManagedProcess process, ActivityClassifier.Verdict? verdict)
    {
        ObserveAnsweredPrompt(process);
        return verdict?.State == ActivityClassifier.NeedsInput && LookAtPrompt(process) is { } seen ? ViewOf(seen) : null;
    }

    /// <summary>
    /// Forgets an answered question once it has left the screen, whatever state the terminal is in: a program that goes on
    /// working has left it too, and the same question asked again later is a new one. The activity tick calls it, so it does
    /// not depend on a window looking. Costs nothing while no answered question stands.
    /// </summary>
    internal static void ObserveAnsweredPrompt(ManagedProcess process)
    {
        if (process.AnsweredPrompt?.Fingerprint is not null) LookAtPrompt(process);
    }

    /// <param name="Users">How often the user had typed when it was read.</param>
    /// <param name="Others">How often anything else had.</param>
    private readonly record struct SeenPrompt(string Id, ReadPrompt Read, bool AppCursor, long Users, long Others);

    private static SeenPrompt? LookAtPrompt(ManagedProcess process)
    {
        // The counts first: a key that lands while the screen is read then makes this id old, never the other way round.
        var (users, others) = (process.Draft.UserInputSeq, process.Draft.OtherInputSeq);
        if (process.WatchFrame(styles: false) is not { } screen) return null;
        var read = PromptReader.Read(process.DetectedAgent, screen.Frame);
        if (process.AnsweredPrompt is { Fingerprint: { } answered } last)
        {
            // Answered, and still up: the program is slow to take the answer down, or never took it. Its terminal says which.
            if (read?.Fingerprint == answered) return null;
            process.AnsweredPrompt = last with { Fingerprint = null };
        }
        if (read is null) return null;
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
    /// <c>exited</c>, <c>not-moved</c>, <c>draft-present</c>, <c>not-window</c>, <c>bad-request</c>.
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
        "not-moved" => "Nothing was sent. The program did not move to that choice. Answer it in its terminal.",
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
        try
        {
            // Another device's press, or a program that moved on, while this one stood outside: ask again.
            if (CheckPress(process, promptId, choice, label, out var asked) is { } late) return late;
            var typed = 0;
            bool StillAsked(int highlighted) => LookAtPrompt(process) is { } now && now.Read.Fingerprint == asked.Read.Fingerprint
                && now.Read.Highlighted == highlighted && now.Users == asked.Users && now.Others == asked.Others + typed;

            var deadline = ActivityClock.GetUtcNow() + PromptMoveBudget;
            for (var at = asked.Read.Highlighted; at != choice;)
            {
                var (key, next) = choice > at ? ('B', at + 1) : ('A', at - 1);
                var from = at;
                var arrow = InputPayload.Raw(Convert.ToBase64String(Encoding.ASCII.GetBytes($"\u001b{(asked.AppCursor ? 'O' : '[')}{key}")));
                var moved = await Input.WriteAsync(process, () => StillAsked(from) ? arrow : null, InputPolicy.PromptAnswer, caller, ct);
                if (!moved.Written) return ReasonOf(moved);
                typed++;
                while (!StillAsked(next))
                {
                    if (LookAtPrompt(process) is { } other && other.Read.Fingerprint != asked.Read.Fingerprint) return "changed";
                    if (ActivityClock.GetUtcNow() >= deadline) return "not-moved";
                    await Task.Delay(PromptPoll, ActivityClock, ct);
                }
                at = next;
            }

            var enter = InputPayload.Raw(Convert.ToBase64String("\r"u8));
            var before = process.AnsweredPrompt;
            var sent = await Input.WriteAsync(process, () =>
            {
                if (!StillAsked(choice)) return null;
                // Before the key, not after: no read in between may offer this question again.
                process.AnsweredPrompt = new AnsweredPrompt(promptId, asked.Read.Fingerprint);
                return enter;
            }, InputPolicy.PromptAnswer, caller, CancellationToken.None);
            if (sent.Written) return null;
            // A key that may have arrived counts as an answer: it is never pressed again.
            if (sent.Reason is not (InputOutcome.DeliveryUncertain or InputOutcome.Failed)) process.AnsweredPrompt = before;
            return ReasonOf(sent);
        }
        finally
        {
            typing.Release();
        }

        static string ReasonOf(InputOutcome o) => o.Reason is null or InputOutcome.NothingToWrite ? "changed" : o.Reason;
    }

    /// <summary>Waits (bounded) until the answered question has left the screen; false when it has not.</summary>
    private async Task<bool> PromptLeavesAsync(ManagedProcess process, CancellationToken ct)
    {
        var deadline = ActivityClock.GetUtcNow() + PromptLeaveBudget;
        while (true)
        {
            ObserveAnsweredPrompt(process);
            if (process.AnsweredPrompt?.Fingerprint is null) return true;
            if (ActivityClock.GetUtcNow() >= deadline) return false;
            await Task.Delay(PromptPoll, ActivityClock, ct);
        }
    }
}
