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
/// Logging: a policy with a <see cref="InputPolicy.LogName"/> logs each outcome by process id and
/// reason; the payload and any token are never logged. Keystrokes (<c>process.input</c>) log nothing.
/// </para>
/// </summary>
internal sealed class TerminalInputWriter
{
    private readonly ProcessRpcHandler _processes;

    public TerminalInputWriter(ProcessRpcHandler processes) => _processes = processes;

    /// <summary>Writes <paramref name="payload"/> into <paramref name="target"/> under <paramref name="policy"/>.</summary>
    /// <param name="caller">The request on whose behalf it is written; null for the daemon's own writes.</param>
    /// <exception cref="OperationCanceledException">The draft wait or the consent question was cancelled.</exception>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, InputPayload payload, InputPolicy policy,
        InputCaller? caller, CancellationToken ct) =>
        WriteAsync(target, () => payload, payload.Submits, payload.IsTurnStart, policy, caller, ct);

    /// <summary>
    /// As above, with the payload made only once every guard has passed — after the draft wait — so it
    /// says what is true at the moment it is typed (the ping's unread count). A null payload writes
    /// nothing (<c>nothing-to-write</c>).
    /// </summary>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payloadAtWrite, InputPolicy policy,
        InputCaller? caller, CancellationToken ct) =>
        WriteAsync(target, payloadAtWrite, submits: true, turnStart: false, policy, caller, ct);

    /// <summary>The terminal, activity and agent-prompt checks alone, now: null when a write could go ahead.</summary>
    public static InputOutcome? Precheck(ManagedProcess target, InputPolicy policy) => Gate(target, policy, out _);

    private async Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payload, bool submits,
        bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct)
    {
        var outcome = await DecideAndWriteAsync(target, payload, submits, turnStart, policy, caller, ct).ConfigureAwait(false);
        if (policy.LogName is { } log)
            ServerLog.Log(outcome.Written
                ? $"{log}: {target.Id} written" + (outcome.Draft.Held ? $" after {(long)outcome.Draft.Waited.TotalMilliseconds}ms of the user's draft" : "")
                : $"{log}: {target.Id} not written: {outcome.Reason}" + (outcome.Detail is { } d ? $" ({d})" : ""));
        return outcome;
    }

    private async Task<InputOutcome> DecideAndWriteAsync(ManagedProcess target, Func<InputPayload?> makePayload,
        bool submits, bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct)
    {
        if (Gate(target, policy, out var state) is { } refused) return refused;

        if (policy.CheckOwnership && caller is { } c)
        {
            var holder = target.AttachedClientId;
            if (!string.IsNullOrEmpty(holder) && holder != c.Client.Id && !_processes.IsRelated(c.CallerProcessId, target.Id))
            {
                if (OwnershipGuard.IsUserHeld(holder, c.Client))
                {
                    if (!c.Forced.Contains(OwnershipGuard.ForceUser) && !c.Forced.Contains(holder))
                        return InputOutcome.Refused(InputOutcome.UserHeld, state) with { Holder = holder };
                    var answer = await OwnershipGuard.AskUserAsync(c.Client, c.Request, holder, c.Subject, ct)
                        .ConfigureAwait(false);
                    if (answer != UserConsent.Outcome.Allowed)
                        return InputOutcome.Refused(OwnershipGuard.ConsentReason(answer), state) with { Holder = holder };
                }
                else if (!c.Forced.Contains(holder))
                    return InputOutcome.Refused(InputOutcome.Held, state) with { HolderClientId = holder, Holder = holder };
            }
        }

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

    /// <summary>The terminal, activity and agent-prompt checks. Null when the write may go ahead.</summary>
    private static InputOutcome? Gate(ManagedProcess target, InputPolicy policy, out string? state)
    {
        state = null;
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
/// The activity gate is decided now: a write it does not allow is refused (<c>busy</c>). A "wait until
/// ready" mode (<c>msg send --typed --when-ready</c>: hold the text and type it when the target is next
/// idle or needs-input) belongs here as one more field — how long to wait for <see cref="Activity"/> to
/// allow it — with the waiting done in the writer, before the holder and draft guards, so it keeps every
/// other rule. Not built yet.
/// </remarks>
/// <param name="RequireScreen">A line typed for a screen: a pipes process refuses (<c>no-terminal</c>).</param>
/// <param name="Activity">The states it may go in.</param>
/// <param name="RequireAgentPrompt">Only into an agent CLI at its prompt, whose questions the classifier can recognise.</param>
/// <param name="CheckOwnership">The holder / consent / related-terminal rule (needs a caller).</param>
/// <param name="Draft">The user's draft rule.</param>
/// <param name="FromUser">The bytes ARE the user's typing (the window): they become the draft rather than end it.</param>
/// <param name="LogName">Logs each outcome under this name (never the payload); null logs nothing.</param>
internal sealed record InputPolicy(
    bool RequireScreen, ActivityGate Activity, bool RequireAgentPrompt, bool CheckOwnership,
    DraftRule Draft, bool FromUser = false, string? LogName = null)
{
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
    /// <summary>The caller's bytes as given (base64). <paramref name="turnStart"/>: a /claude turn's prompt (B11).</summary>
    public static InputPayload Raw(string base64, bool turnStart = false) =>
        new(base64, !turnStart && SubmitsBytes(base64), turnStart);

    /// <summary>One line, control characters removed, capped at <paramref name="maxChars"/>, Enter when <paramref name="submit"/>.</summary>
    public static InputPayload Line(string text, bool submit, int? maxChars = null)
    {
        var line = TerminalInputWriter.OneLine(text);
        if (maxChars is { } max && line.Length > max) line = line[..max];
        return new(Convert.ToBase64String(Encoding.UTF8.GetBytes(submit ? line + "\r" : line)), submit);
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

    public const string NothingToWrite = "nothing-to-write";
    public const string NoTerminal = "no-terminal";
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

    public static InputOutcome Refused(string reason, string? state = null) => new(false, reason, state);

    /// <summary>Refused by the holder rule (held, user-held, or the user's answer).</summary>
    public bool IsOwnershipRefusal => Reason is Held or UserHeld or "user-declined" or "user-no-answer";
}
