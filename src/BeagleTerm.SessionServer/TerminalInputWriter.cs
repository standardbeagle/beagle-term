using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one way the daemon writes into a process's terminal on anyone's behalf: the window's keys
/// (<c>process.input</c>, which tmux <c>send-keys</c> and <c>beaglectl term send</c> also ride), a
/// typed message (<c>msg.send</c> typed), a note from BeagleTerm itself, and the idle mailbox ping.
///
/// <para>
/// Each of those used to carry its own copy of some of the guards below, and the copies had drifted:
/// which states a write is allowed in, whether the user's unfinished line is waited for and what
/// happens when that wait runs out, who may type into a terminal another client holds and when the
/// user is asked, how a line is made single and safe, and what a failed write means. Now a caller
/// states its <see cref="InputPolicy"/> and gets an <see cref="InputOutcome"/> carrying the same
/// refusal reasons its wire reply always used. Anything that writes to a terminal comes through here
/// (<c>TerminalInputBoundaryInvariantTests</c> fails on a direct <c>WriteInput(</c> elsewhere).
/// </para>
/// <para>The guards, in the order they are applied:</para>
/// <list type="number">
/// <item><b>Read-only</b>: a terminal fed from a stream (<c>process.createReadonly</c>) refuses every write,
/// the user's window included (<c>read-only</c>).</item>
/// <item><b>Terminal</b>: a policy that types a line needs a screen (<c>no-terminal</c>) and a live
/// process (<c>exited</c>).</item>
/// <item><b>Activity</b> (<see cref="ActivityGate"/>): any state, idle or needs-input, or idle only
/// (<c>busy</c>, with the state).</item>
/// <item><b>Agent prompt</b> (<see cref="InputPolicy.RequireAgentPrompt"/>): a token, an agent CLI the
/// classifier recognises, prompt rules that tell a question from idle, and a non-generic verdict
/// (<c>not-an-agent</c>, <c>no-prompt-rules</c>).</item>
/// <item><b>Ownership</b> (<see cref="InputPolicy.CheckOwnership"/>): nobody holds it, the caller does,
/// a related terminal (same tmux session, proven report-to link) is typing, or the caller named the
/// holder in <c>force</c>; a terminal the user's window holds takes the user's Allow, asked in the
/// window (<c>held</c>, <c>user-held</c>, <c>user-declined</c>, <c>user-no-answer</c>).</item>
/// <item><b>The user's draft</b> (<see cref="DraftRule"/>): not waited for, waited for when the input
/// would press Enter, waited for and then typed after, or waited for and then skipped while any unsent
/// text is left (<c>draft-present</c>). After a wait that held, the terminal and activity checks run
/// again: the user's Enter may have started something.</item>
/// <item><b>Payload</b>: raw base64 bytes as given, or one line with its control characters removed,
/// optionally capped, UTF-8 and base64 encoded, and an Enter (<c>\r</c>) when it submits.</item>
/// <item><b>Write</b>: refusals the process raises are outcomes — <c>bad-input</c>, <c>exited</c>,
/// <c>delivery-uncertain</c> (some bytes may have reached it; never retried), <c>failed</c> — with
/// the exception attached for the caller's own error reply.</item>
/// </list>
/// <para>
/// <b>When ready</b> (<see cref="InputPolicy.ReadyWait"/>, <c>msg send --typed --when-ready</c>): instead of
/// refusing a terminal the activity gate does not allow (or one with unsent text of the user's), the writer
/// waits for it — woken by the process's activity changes (<see cref="ManagedProcess.NextActivityChange"/>,
/// which every classifier verdict feeds) and the draft's (<see cref="UserDraft.NextChange"/>), with a
/// re-check each <see cref="ReadyRecheck"/> — up to the policy's bound (<c>timed-out</c>, or
/// <c>draft-present</c> when only the user's line was in the way). A target that exits meanwhile is
/// <c>exited</c>. Every guard above runs again at the moment it is typed: the holder rule (with the
/// caller's token re-proven: a sender that has gone is related to nothing), the consent question, the
/// draft. A holder refusal that waiting cannot change is given at once.
/// </para>
/// <para>
/// <b>Confirmed submit</b> (<see cref="InputPolicy.EnterRetries"/>): the line goes in, then its Enter on its
/// own after <see cref="EnterGap"/> (an agent CLI reads a line and its Enter arriving as one burst as a
/// paste, and the Enter lands in its box as a newline). After <see cref="SubmitCheck"/> the input box is
/// read (<see cref="ManagedProcess.InputBoxText"/>): still holding the line, Enter is pressed again, up to
/// the retries, then <c>not-submitted</c>; empty, or the agent's busy marker up, it was submitted; no box
/// on screen to read, it is typed but unconfirmed, and no further Enter is pressed — an Enter into
/// something the daemon cannot see may answer a question.
/// </para>
/// <para>
/// Logging: a policy with a <see cref="InputPolicy.LogName"/> logs each outcome by process id and
/// reason; the payload and any token are never logged. Keystrokes (<c>process.input</c>) log nothing.
/// </para>
/// </summary>
internal sealed class TerminalInputWriter
{
    /// <summary>How often a when-ready wait looks again with no change signalled (the activity tick's own pace).</summary>
    internal static readonly TimeSpan ReadyRecheck = TimeSpan.FromSeconds(1);
    /// <summary>Between a confirmed-submit line and its Enter.</summary>
    internal static readonly TimeSpan EnterGap = TimeSpan.FromMilliseconds(150);
    /// <summary>After an Enter, before the input box is read to see whether it took.</summary>
    internal static readonly TimeSpan SubmitCheck = TimeSpan.FromMilliseconds(1500);
    /// <summary>Further Enters pressed while the input box still holds the line.</summary>
    internal const int DefaultEnterRetries = 3;

    private static readonly string Enter = Convert.ToBase64String("\r"u8);

    private readonly ProcessRpcHandler _processes;

    public TerminalInputWriter(ProcessRpcHandler processes) => _processes = processes;

    /// <summary>The clock the when-ready wait and the submit checks run on. Test seam.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Writes <paramref name="payload"/> into <paramref name="target"/> under <paramref name="policy"/>.</summary>
    /// <param name="caller">The request on whose behalf it is written; null for the daemon's own writes.</param>
    /// <param name="queued">
    /// When-ready only: called once, with the activity state, when the write has to wait — the moment a
    /// caller can say "queued" and stop waiting for the outcome.
    /// </param>
    /// <exception cref="OperationCanceledException">The draft wait or the consent question was cancelled.</exception>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, InputPayload payload, InputPolicy policy,
        InputCaller? caller, CancellationToken ct, Action<string?>? queued = null) =>
        WriteAsync(target, () => payload, payload.Submits, payload.IsTurnStart, policy, caller, ct, queued);

    /// <summary>
    /// As above, with the payload made only once every guard has passed — after the draft wait — so it
    /// says what is true at the moment it is typed (the ping's unread count). A null payload writes
    /// nothing (<c>nothing-to-write</c>).
    /// </summary>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payloadAtWrite, InputPolicy policy,
        InputCaller? caller, CancellationToken ct) =>
        WriteAsync(target, payloadAtWrite, submits: true, turnStart: false, policy, caller, ct, queued: null);

    /// <summary>The terminal, activity and agent-prompt checks alone, now: null when a write could go ahead.</summary>
    public static InputOutcome? Precheck(ManagedProcess target, InputPolicy policy) => Gate(target, policy, out _);

    private async Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payload, bool submits,
        bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct, Action<string?>? queued)
    {
        var outcome = policy.ReadyWait is { } readyWait
            ? await WhenReadyAsync(target, payload, submits, turnStart, policy, readyWait, caller, queued, ct).ConfigureAwait(false)
            : await DecideAndWriteAsync(target, payload, submits, turnStart, policy, caller, ct).ConfigureAwait(false);
        if (policy.LogName is { } log)
            ServerLog.Log((outcome.Written
                ? $"{log}: {target.Id} written" + (outcome.Draft.Held ? $" after {(long)outcome.Draft.Waited.TotalMilliseconds}ms of the user's draft" : "")
                  + (outcome.EnterPresses > 0 ? $", {outcome.EnterPresses} Enter(s), submitted={outcome.Submitted?.ToString() ?? "unconfirmed"}" : "")
                : $"{log}: {target.Id} not written: {outcome.Reason}" + (outcome.Detail is { } d ? $" ({d})" : ""))
                + (outcome.Queued ? $" after {(long)outcome.WaitedForReady.TotalMilliseconds}ms queued" : ""));
        return outcome;
    }

    /// <summary>
    /// The when-ready mode: waits for the activity gate to allow the write and the user's line to be empty,
    /// then runs every guard as usual. Refusals waiting cannot change are given at once.
    /// </summary>
    private async Task<InputOutcome> WhenReadyAsync(ManagedProcess target, Func<InputPayload?> makePayload, bool submits,
        bool turnStart, InputPolicy policy, TimeSpan readyWait, InputCaller? caller, Action<string?>? queued, CancellationToken ct)
    {
        var start = Time.GetTimestamp();
        var deadline = Time.GetUtcNow() + readyWait;
        var announced = false;
        while (true)
        {
            // Taken before the state is read, so a change between the read and the wait is not missed.
            var activityChanged = target.NextActivityChange();
            var draftChanged = target.Draft.NextChange();
            if (!_processes.TryGetLiveProcess(target.Id, out var live) || !ReferenceEquals(live, target))
                return Done(InputOutcome.Refused(InputOutcome.Exited));
            var gate = Gate(target, policy, out var state);
            if (gate is { Reason: not InputOutcome.Busy }) return Done(gate);
            // A holder the caller did not name refuses now as it would later: nothing to wait for. The
            // consent question, if one is due, is asked when the line is about to go in.
            if (policy.CheckOwnership && caller is { } c
                && await OwnershipAsync(target, c, state, ask: false, ct).ConfigureAwait(false) is { } held)
                return Done(held);

            if (gate is null && target.Draft.Length == 0)
            {
                var outcome = await DecideAndWriteAsync(target, makePayload, submits, turnStart, policy, caller, ct).ConfigureAwait(false);
                // Not ready after all — the user began a line, or it went busy while the user was asked: wait again.
                if (outcome.Reason is not (InputOutcome.Busy or InputOutcome.DraftPresent) || Time.GetUtcNow() >= deadline)
                    return Done(outcome);
            }
            else if (Time.GetUtcNow() >= deadline)
                return Done(InputOutcome.Refused(gate is null ? InputOutcome.DraftPresent : InputOutcome.TimedOut, state));

            if (!announced)
            {
                announced = true;
                try { queued?.Invoke(state); }
                catch (Exception ex) { ServerLog.Log($"input.whenReady: queued callback failed: {ex.GetType().Name}"); }
            }
            var left = deadline - Time.GetUtcNow();
            if (left > TimeSpan.Zero)
                await WaitForChangeAsync(activityChanged, draftChanged, left < ReadyRecheck ? left : ReadyRecheck, ct).ConfigureAwait(false);
        }

        InputOutcome Done(InputOutcome o) => o with { Queued = announced, WaitedForReady = Time.GetElapsedTime(start) };
    }

    private async Task WaitForChangeAsync(Task activity, Task draft, TimeSpan max, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(max, Time, stop.Token);
        await Task.WhenAny(activity, draft, delay).ConfigureAwait(false);
        stop.Cancel();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The holder rule: null when <paramref name="c"/> may type into <paramref name="target"/>. The caller's
    /// terminal is proven by its token as it stands NOW — a when-ready write runs long after the request, and
    /// a sender whose process has gone is related to nothing. <paramref name="ask"/>: put the consent
    /// question to the user when the caller forced "user"; false only reports what would refuse anyway.
    /// </summary>
    private async Task<InputOutcome?> OwnershipAsync(ManagedProcess target, InputCaller c, string? state, bool ask, CancellationToken ct)
    {
        var holder = target.AttachedClientId;
        if (string.IsNullOrEmpty(holder) || holder == c.Client.Id) return null;
        var callerPid = c.CallerProcessId is { } pid && ProcessTokens.IsIssued(pid) ? pid : null;
        if (_processes.IsRelated(callerPid, target.Id)) return null;
        if (OwnershipGuard.IsUserHeld(holder, c.Client))
        {
            if (!c.Forced.Contains(OwnershipGuard.ForceUser) && !c.Forced.Contains(holder))
                return InputOutcome.Refused(InputOutcome.UserHeld, state) with { Holder = holder };
            if (!ask) return null;
            var answer = await OwnershipGuard.AskUserAsync(c.Client, c.Request, holder, c.Subject, ct).ConfigureAwait(false);
            return answer == UserConsent.Outcome.Allowed
                ? null
                : InputOutcome.Refused(OwnershipGuard.ConsentReason(answer), state) with { Holder = holder };
        }
        return c.Forced.Contains(holder)
            ? null
            : InputOutcome.Refused(InputOutcome.Held, state) with { HolderClientId = holder, Holder = holder };
    }

    private async Task<InputOutcome> DecideAndWriteAsync(ManagedProcess target, Func<InputPayload?> makePayload,
        bool submits, bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct)
    {
        if (Gate(target, policy, out var state) is { } refused) return refused;

        if (policy.CheckOwnership && caller is { } c
            && await OwnershipAsync(target, c, state, ask: true, ct).ConfigureAwait(false) is { } notYours)
            return notYours;

        var draft = default(DraftWaitResult);
        var waits = policy.Draft switch
        {
            DraftRule.None => false,
            DraftRule.WaitIfSubmits => !turnStart && submits,
            _ => true,
        };
        if (waits) draft = await _processes.WaitForUserDraftAsync(target, ct).ConfigureAwait(false);
        if (draft.Held || policy.Draft == DraftRule.WaitThenSkip)
        {
            // What the user did meanwhile may have changed the terminal: their Enter started a command.
            if (Gate(target, policy, out var now) is { } after) return after with { Draft = draft };
            state = now;
        }
        if (policy.Draft == DraftRule.WaitThenSkip && target.Draft.Length > 0)
            return InputOutcome.Refused(InputOutcome.DraftPresent, state) with { Draft = draft };
        if (makePayload() is not { } payload)
            return InputOutcome.Refused(InputOutcome.NothingToWrite, state) with { Draft = draft };

        try
        {
            if (policy.EnterRetries > 0 && payload is { Submits: true, IsTurnStart: false, Text: { } line })
                return await TypeAndConfirmAsync(target, line, policy, state, draft, ct).ConfigureAwait(false);
            if (payload.IsTurnStart) target.WriteTurnStart(payload.Base64);
            else target.WriteInput(payload.Base64, policy.FromUser);
        }
        catch (ArgumentException ex) { return Failed(InputOutcome.BadInput, ex); }
        catch (InputDeliveryUncertainException ex) { return Failed(InputOutcome.DeliveryUncertain, ex); }
        catch (InvalidOperationException ex) when (target.Model.State == ProcessModelState.Exited)
        {
            return Failed(InputOutcome.Exited, ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
            return Failed(InputOutcome.Failed, ex);
        }
        return new InputOutcome(true, State: state, Draft: draft);

        InputOutcome Failed(string reason, Exception ex) =>
            InputOutcome.Refused(reason, state) with { Draft = draft, Fault = ex };
    }

    /// <summary>
    /// The line, its Enter on its own, then the input box read until the line has left it (see the class
    /// remarks). Write failures propagate to the caller's catch.
    /// </summary>
    private async Task<InputOutcome> TypeAndConfirmAsync(ManagedProcess target, string line, InputPolicy policy,
        string? state, DraftWaitResult draft, CancellationToken ct)
    {
        target.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), policy.FromUser);
        await Task.Delay(EnterGap, Time, ct).ConfigureAwait(false);
        var presses = 0;
        while (true)
        {
            target.WriteInput(Enter, policy.FromUser);
            presses++;
            await Task.Delay(SubmitCheck, Time, ct).ConfigureAwait(false);
            var verdict = target.CurrentActivity(DateTime.UtcNow);
            var check = verdict is null ? SubmitCheckResult.Unknown : JudgeSubmit(target.InputBoxText(), verdict.Busy, line);
            var written = new InputOutcome(true, State: state, Draft: draft) { EnterPresses = presses };
            switch (check)
            {
                case SubmitCheckResult.Submitted: return written with { Submitted = true };
                case SubmitCheckResult.Unknown: return written;
            }
            // Still in the box. Another Enter — unless the retries are spent, or the user has started
            // typing beside it, whose line an Enter would send.
            if (presses > policy.EnterRetries || target.Draft.Length > 0)
                return written with { Submitted = false, Reason = InputOutcome.NotSubmitted };
        }
    }

    internal enum SubmitCheckResult { Submitted, NotYet, Unknown }

    /// <summary>How much of the line, whitespace removed, the box must still show to hold it (a box wraps and scrolls).</summary>
    internal const int SubmitHeadChars = 32;

    /// <summary>
    /// Whether an Enter submitted <paramref name="line"/>: the agent's input box (<paramref name="box"/>, null
    /// when none is on screen) still showing the line's start — or a paste placeholder standing in for it — is
    /// not yet; a box without it is submitted; with no box, the agent's own busy marker is proof, and anything
    /// else is unknown.
    /// </summary>
    internal static SubmitCheckResult JudgeSubmit(string? box, bool busyMarker, string line)
    {
        if (box is null) return busyMarker ? SubmitCheckResult.Submitted : SubmitCheckResult.Unknown;
        var head = Squash(line);
        if (head.Length > SubmitHeadChars) head = head[..SubmitHeadChars];
        var held = (head.Length > 0 && Squash(box).Contains(head, StringComparison.Ordinal))
                   || box.Contains("[Pasted text", StringComparison.OrdinalIgnoreCase);
        return held ? SubmitCheckResult.NotYet : SubmitCheckResult.Submitted;

        static string Squash(string s) => string.Concat(s.Where(ch => !char.IsWhiteSpace(ch)));
    }

    /// <summary>The terminal, activity and agent-prompt checks. Null when the write may go ahead.</summary>
    private static InputOutcome? Gate(ManagedProcess target, InputPolicy policy, out string? state)
    {
        state = null;
        // A read-only terminal (process.createReadonly) takes nothing from anyone, whatever the policy.
        if (target.IsReadOnly) return InputOutcome.Refused(InputOutcome.ReadOnly);
        if (policy.RequireScreen && !target.HasScreen) return InputOutcome.Refused(InputOutcome.NoTerminal);
        if (policy.RequireAgentPrompt && !ProcessTokens.IsIssued(target.Model.Id))
            return InputOutcome.Refused(InputOutcome.NotAnAgent);
        if (policy.Activity == ActivityGate.Unchecked) return null;

        // CurrentActivity first: it is also what refreshes the agent found under a shell.
        if (target.CurrentActivity(DateTime.UtcNow) is not { } verdict) return InputOutcome.Refused(InputOutcome.Exited);
        state = verdict.State;
        if (policy.RequireAgentPrompt)
        {
            if (target.DetectedAgent is not { } agent || verdict.Generic) return InputOutcome.Refused(InputOutcome.NotAnAgent, state);
            // An agent known only by name reads idle when merely quiet, a question on its screen included.
            if (!ActivityClassifier.HasPromptRules(agent))
                return InputOutcome.Refused(InputOutcome.NoPromptRules, state) with { Detail = agent };
        }
        var allowed = policy.Activity switch
        {
            ActivityGate.IdleOnly => state == ActivityClassifier.Idle,
            ActivityGate.IdleOrNeedsInput => state is ActivityClassifier.Idle or ActivityClassifier.NeedsInput,
            _ => true,
        };
        return allowed ? null : InputOutcome.Refused(InputOutcome.Busy, state);
    }

    /// <summary>
    /// One line: CR/LF/TAB become spaces and every other C0, DEL and C1 character goes, so a line cannot
    /// press Enter early, send Ctrl-C, or inject an escape sequence. Nothing else is changed.
    /// </summary>
    internal static string OneLine(string text)
    {
        var b = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t') b.Append(' ');
            else if (!char.IsControl(ch)) b.Append(ch);
        }
        return b.ToString();
    }
}

/// <summary>Which activity states a write is allowed in.</summary>
internal enum ActivityGate
{
    /// <summary>Not read at all (the window's keys, which may type into anything it holds).</summary>
    Unchecked,
    /// <summary>Read (an exited process refuses), any state allowed: a typed send with <c>interrupt</c>.</summary>
    Any,
    /// <summary>Idle or waiting on input: a typed message.</summary>
    IdleOrNeedsInput,
    /// <summary>Idle only — never needs-input, where Enter would answer the highlighted choice.</summary>
    IdleOnly,
}

/// <summary>What the user's unfinished line in the terminal (<see cref="UserDraft"/>) does to a write.</summary>
internal enum DraftRule
{
    /// <summary>Not waited for: the user's own keys, or a write that cannot submit theirs.</summary>
    None,
    /// <summary>Waited for only when the input presses Enter (<c>process.input</c> from anyone but the window).</summary>
    WaitIfSubmits,
    /// <summary>Waited for; once the draft window runs out it goes in after the user's text (a typed message).</summary>
    WaitThenType,
    /// <summary>Waited for; any unsent text still there skips the write (the idle ping).</summary>
    WaitThenSkip,
}

/// <remarks>
/// The activity gate is decided now — a write it does not allow is refused (<c>busy</c>) — unless the policy
/// has a <see cref="ReadyWait"/>: then the writer waits up to that long for it to allow the write (the
/// "when ready" mode, <c>msg send --typed --when-ready</c>), before the holder and draft guards, which it
/// keeps.
/// </remarks>
/// <param name="RequireScreen">A line typed for a screen: a pipes process refuses (<c>no-terminal</c>).</param>
/// <param name="Activity">The states it may go in.</param>
/// <param name="RequireAgentPrompt">Only into an agent CLI at its prompt, whose questions the classifier can recognise.</param>
/// <param name="CheckOwnership">The holder / consent / related-terminal rule (needs a caller).</param>
/// <param name="Draft">The user's draft rule.</param>
/// <param name="FromUser">The bytes ARE the user's typing (the window): they become the draft rather than end it.</param>
/// <param name="LogName">Logs each outcome under this name (never the payload); null logs nothing.</param>
/// <param name="ReadyWait">
/// When set, a terminal the activity gate does not allow — or with unsent text of the user's — is waited for,
/// up to this long, instead of refused (<c>timed-out</c> / <c>draft-present</c> once it runs out).
/// </param>
/// <param name="EnterRetries">
/// When above zero, a submitting line is confirmed: its Enter is sent on its own and pressed again, up to this
/// many more times, while the agent's input box still holds the line (<c>not-submitted</c> after that).
/// </param>
internal sealed record InputPolicy(
    bool RequireScreen, ActivityGate Activity, bool RequireAgentPrompt, bool CheckOwnership,
    DraftRule Draft, bool FromUser = false, string? LogName = null, TimeSpan? ReadyWait = null, int EnterRetries = 0)
{
    /// <summary>The longest a when-ready typed message may be held.</summary>
    public static readonly TimeSpan MaxReadyWait = TimeSpan.FromHours(24);

    /// <summary>How long a when-ready typed message is held when the sender names no timeout.</summary>
    public static readonly TimeSpan DefaultReadyWait = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A typed <c>msg.send</c> with <c>whenReady</c>: held until the target is idle or needs-input with no
    /// unsent text of the user's in it (never typed after the user's line, as a plain typed send is once the
    /// draft window passes), for up to <paramref name="timeout"/>; then typed under every typed-message
    /// guard, its Enter confirmed.
    /// </summary>
    public static InputPolicy TypedMessageWhenReady(TimeSpan timeout) =>
        new(true, ActivityGate.IdleOrNeedsInput, false, true, DraftRule.WaitThenSkip, LogName: "msg.whenReady",
            ReadyWait: timeout, EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary><c>process.input</c> from the user's window: their keys, typed as they come.</summary>
    public static readonly InputPolicy UserKeys = new(false, ActivityGate.Unchecked, false, true, DraftRule.None, FromUser: true);

    /// <summary><c>process.input</c> from anyone else (send-keys, term send): an Enter waits for the user's line.</summary>
    public static readonly InputPolicy AgentKeys = new(false, ActivityGate.Unchecked, false, true, DraftRule.WaitIfSubmits);

    /// <summary>A typed <c>msg.send</c>: idle or needs-input (any state with <paramref name="interrupt"/>).</summary>
    public static InputPolicy TypedMessage(bool interrupt) =>
        new(true, interrupt ? ActivityGate.Any : ActivityGate.IdleOrNeedsInput, false, true, DraftRule.WaitThenType);

    /// <summary>A typed note from BeagleTerm itself, on the user's behalf: idle only, no holder check.</summary>
    public static readonly InputPolicy DaemonNote = new(true, ActivityGate.IdleOnly, false, false, DraftRule.WaitThenType, LogName: "input.daemonNote");

    /// <summary>The idle mailbox ping: an idle agent at its prompt, never over the user's unsent text.</summary>
    public static readonly InputPolicy MailboxPing = new(true, ActivityGate.IdleOnly, true, false, DraftRule.WaitThenSkip);
}

/// <summary>What is written: raw base64 bytes, or one line made safe here.</summary>
internal sealed record InputPayload(string Base64, bool Submits, bool IsTurnStart = false)
{
    /// <summary>A <see cref="Line"/> payload's text, without its Enter (what a confirmed submit types first).</summary>
    public string? Text { get; init; }

    /// <summary>The caller's bytes as given (base64). <paramref name="turnStart"/>: a /claude turn's prompt (B11).</summary>
    public static InputPayload Raw(string base64, bool turnStart = false) =>
        new(base64, !turnStart && SubmitsBytes(base64), turnStart);

    /// <summary>One line, control characters removed, capped at <paramref name="maxChars"/>, Enter when <paramref name="submit"/>.</summary>
    public static InputPayload Line(string text, bool submit, int? maxChars = null)
    {
        var line = TerminalInputWriter.OneLine(text);
        if (maxChars is { } max && line.Length > max) line = line[..max];
        return new(Convert.ToBase64String(Encoding.UTF8.GetBytes(submit ? line + "\r" : line)), submit) { Text = line };
    }

    /// <summary>Whether base64 input presses Enter. Undecodable input is left for the write to refuse.</summary>
    private static bool SubmitsBytes(string base64)
    {
        try { return UserDraft.Submits(Convert.FromBase64String(base64)); }
        catch (FormatException) { return false; }
    }
}

/// <summary>The request a write is made for: who asks, what they forced, and what a consent question shows.</summary>
internal sealed record InputCaller(ServerClient Client, JsonRpcRequest Request, string? CallerProcessId,
    IReadOnlySet<string> Forced, OwnershipGuard.Subject? Subject);

/// <summary>
/// What became of a write. <see cref="Reason"/> is the refusal reason the callers' wire replies already
/// used; <see cref="State"/> the activity state it was decided in; <see cref="Fault"/> the exception a
/// failed write raised, for the caller's own error reply.
/// </summary>
internal sealed record InputOutcome(bool Written, string? Reason = null, string? State = null,
    string? HolderClientId = null, DraftWaitResult Draft = default, Exception? Fault = null, string? Detail = null)
{
    /// <summary>The holder an ownership refusal is about (also the window's, which never goes on the wire).</summary>
    public string? Holder { get; init; }

    /// <summary>When-ready: the write had to wait (the caller was told it is queued).</summary>
    public bool Queued { get; init; }

    /// <summary>When-ready: how long it waited for the terminal to be ready, and the guards to pass.</summary>
    public TimeSpan WaitedForReady { get; init; }

    /// <summary>Confirmed submit: how many Enters were pressed (0 when the policy does not confirm).</summary>
    public int EnterPresses { get; init; }

    /// <summary>
    /// Confirmed submit: true when the input box let go of the line (or the agent went busy), false when it
    /// still held it after the retries (<see cref="NotSubmitted"/>), null when there was no box to read.
    /// </summary>
    public bool? Submitted { get; init; }

    public const string NothingToWrite = "nothing-to-write";
    public const string NoTerminal = "no-terminal";
    /// <summary>A read-only terminal: fed by its creator, never typed into.</summary>
    public const string ReadOnly = "read-only";
    public const string Exited = "exited";
    public const string Busy = "busy";
    public const string NotAnAgent = "not-an-agent";
    public const string NoPromptRules = "no-prompt-rules";
    public const string Held = "held";
    public const string UserHeld = "user-held";
    public const string DraftPresent = "draft-present";
    public const string BadInput = "bad-input";
    public const string DeliveryUncertain = InputRefusalCodes.DeliveryUncertain;
    public const string Failed = "failed";
    /// <summary>When-ready: the target never became ready within the policy's wait.</summary>
    public const string TimedOut = "timed-out";
    /// <summary>Confirmed submit: typed, but the input box still held it after every Enter (<see cref="Written"/> is true).</summary>
    public const string NotSubmitted = "not-submitted";

    public static InputOutcome Refused(string reason, string? state = null) => new(false, reason, state);

    /// <summary>Refused by the holder rule (held, user-held, or the user's answer).</summary>
    public bool IsOwnershipRefusal => Reason is Held or UserHeld or "user-declined" or "user-no-answer";
}
