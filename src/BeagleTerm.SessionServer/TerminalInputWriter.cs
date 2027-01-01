using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one way the daemon writes into a process's terminal on anyone's behalf: the window's keys
/// (<c>process.input</c>, which tmux <c>send-keys</c> and <c>bctl term send</c> also ride), a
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
/// <item><b>Activity</b> (<see cref="ActivityGate"/>): any state, at its prompt with or without needs-input, or idle only
/// (<c>busy</c>, with the state).</item>
/// <item><b>The input box</b> (<see cref="ManagedProcess.InTheWayOfALine"/>): a line BeagleTerm types for somebody else goes into an
/// agent's input box and nowhere else. While a dialog, a permission prompt or a question is up, or no box can be read on the
/// screen of an agent that always draws one, its Enter would answer the choice that is preselected: it is refused
/// (<c>no-input-box</c>, with what stands in the way). Asked again right before the line and before every Enter. Not for the
/// user's own keys, an answer button or raw keys (<c>send-keys</c>), which are meant for whatever is there.</item>
/// <item><b>Agent prompt</b> (<see cref="InputPolicy.RequireAgentPrompt"/>): a token, an agent CLI the
/// classifier recognises, prompt rules that tell a question from idle, and a non-generic verdict
/// (<c>not-an-agent</c>, <c>no-prompt-rules</c>).</item>
/// <item><b>The shell's prompt</b> (<see cref="ShellPromptRule"/>): only a shell that is at its own prompt, by the kernel's word
/// and the screen's, not a question and not a start-up file (<c>question</c>, <c>not-at-prompt</c>).</item>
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
/// <b>Confirmed submit</b> (<see cref="InputPolicy.EnterRetries"/>, every typed message): the line goes in, and
/// its Enter goes in ON ITS OWN, never in the same write. An agent CLI (Claude Code's Ink input) reads a line
/// and its Enter arriving as one burst as a paste, and the Enter lands in its box as a newline: measured
/// against Claude Code, a single write stuck every time, two back-to-back writes merged and stuck, and the
/// text then a lone CR 1-500 ms later submitted every time. So, as agnt's overlay does
/// (<c>sendEntersUntilActivity</c>): after the line, the input box (<see cref="ManagedProcess.InputBoxText"/>)
/// is polled every <see cref="EchoPoll"/> for up to <see cref="EchoWait"/> until it shows the line (its start,
/// its last letters and digits, or a paste placeholder); then one Enter; then the box is read after
/// <see cref="EnterSettle"/>, and again after each of <see cref="EnterRetryDelays"/>, pressing Enter again
/// while it still holds the line, up to the retries (<c>not-submitted</c>, the text still typed). The line
/// was submitted when the box, having shown it, no longer does, or when the agent's busy marker is up. A box
/// that never showed it (an echo slower than the probe) proves nothing by being empty: silence is then the
/// only signal, every retry is pressed unless the agent goes busy, and the result is unconfirmed. No box on
/// screen at all — a shell, or an agent drawn without one — is typed but unconfirmed, and no further Enter
/// is pressed: an Enter into something the daemon cannot see may answer a question. A dialog that comes up after the
/// line gets no Enter either, not even the first (<c>not-submitted</c>), until the box is back with the line in it. Each terminal takes one
/// confirmed injection at a time (<see cref="InjectionLock"/>): two lines typed into one box at once would
/// submit as one. A line that waited for its turn is judged by the terminal as it is then, never as it was
/// before the wait: the line ahead of it may have set the agent to work or brought up a question, and the user
/// may have begun a line. Model: <c>tests/Statewalk/models/checked/typed-line-turn.kdl</c>.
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
    /// <summary>How often the input box is read for the typed line's echo before its Enter.</summary>
    internal static readonly TimeSpan EchoPoll = TimeSpan.FromMilliseconds(20);
    /// <summary>The longest the Enter waits for the line's echo. At least one <see cref="EchoPoll"/> always passes first.</summary>
    internal static readonly TimeSpan EchoWait = TimeSpan.FromMilliseconds(300);
    /// <summary>After the first Enter, before the input box is read to see whether it took.</summary>
    internal static readonly TimeSpan EnterSettle = TimeSpan.FromMilliseconds(1100);
    /// <summary>After each further Enter, before the box is read again (agnt's 1.5 s / 2 s / 3 s).</summary>
    internal static readonly TimeSpan[] EnterRetryDelays =
        [TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(2000), TimeSpan.FromMilliseconds(3000)];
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
    /// When-ready only: called when the write has to wait — the moment a caller can say "queued" and
    /// stop waiting for the outcome — with the activity state and whether the user will be asked to allow it
    /// once the terminal is ready (<see cref="WhenReadyQueued.AsksUser"/>). Once more when it waited for something else and a
    /// dialog then came in its way (<see cref="WhenReadyQueued.InTheWay"/>).
    /// </param>
    /// <exception cref="OperationCanceledException">The draft wait or the consent question was cancelled.</exception>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, InputPayload payload, InputPolicy policy,
        InputCaller? caller, CancellationToken ct, Action<WhenReadyQueued>? queued = null) =>
        WriteAsync(target, () => payload, payload.Submits, payload.IsTurnStart, policy, caller, ct, queued);

    /// <summary>
    /// As above, with the payload made only once every guard has passed — after the draft wait — so it
    /// says what is true at the moment it is typed (the ping's unread count). A null payload writes
    /// nothing (<c>nothing-to-write</c>).
    /// </summary>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payloadAtWrite, InputPolicy policy,
        InputCaller? caller, CancellationToken ct) =>
        WriteAsync(target, payloadAtWrite, submits: true, turnStart: false, policy, caller, ct, queued: null);

    /// <summary>As the first, for a line that may have been read from the mailbox by the time it could be typed.</summary>
    public Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payloadAtWrite, bool submits, InputPolicy policy,
        InputCaller? caller, CancellationToken ct, Action<WhenReadyQueued>? queued) =>
        WriteAsync(target, payloadAtWrite, submits, turnStart: false, policy, caller, ct, queued);

    /// <summary>The terminal, activity and agent-prompt checks alone, now: null when a write could go ahead.</summary>
    public static InputOutcome? Precheck(ManagedProcess target, InputPolicy policy) => Gate(target, policy, out _);

    private async Task<InputOutcome> WriteAsync(ManagedProcess target, Func<InputPayload?> payload, bool submits,
        bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct, Action<WhenReadyQueued>? queued)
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
        bool turnStart, InputPolicy policy, TimeSpan readyWait, InputCaller? caller, Action<WhenReadyQueued>? queued, CancellationToken ct)
    {
        var start = Time.GetTimestamp();
        var deadline = Time.GetUtcNow() + readyWait;
        var announced = false;
        var saidInTheWay = false;
        while (true)
        {
            // Taken before the state is read, so a change between the read and the wait is not missed.
            var activityChanged = target.NextActivityChange();
            var draftChanged = target.Draft.NextChange();
            if (!_processes.TryGetLiveProcess(target.Id, out var live) || !ReferenceEquals(live, target))
                return Done(InputOutcome.Refused(InputOutcome.Exited));
            var gate = Gate(target, policy, out var state);
            if (gate is { Reason: not (InputOutcome.Busy or InputOutcome.NoInputBox) }) return Done(gate);
            // A holder the caller did not name refuses now as it would later: nothing to wait for. The
            // consent question, if one is due, is asked when the line is about to go in.
            if (policy.CheckOwnership && caller is { } c
                && await OwnershipAsync(target, c, policy, state, ask: false, ct).ConfigureAwait(false) is { } held)
                return Done(held);

            if (gate is null && target.Draft.Length == 0)
            {
                var outcome = await DecideAndWriteAsync(target, makePayload, submits, turnStart, policy, caller, ct).ConfigureAwait(false);
                // Not ready after all — the user began a line, or it went busy while the user was asked: wait again.
                if (outcome.Reason is not (InputOutcome.Busy or InputOutcome.DraftPresent or InputOutcome.NoInputBox) || Time.GetUtcNow() >= deadline)
                    return Done(outcome);
                if (outcome.Reason == InputOutcome.NoInputBox) gate = outcome;
            }
            else if (Time.GetUtcNow() >= deadline)
                return Done(gate is { Reason: InputOutcome.NoInputBox } ? gate
                    : InputOutcome.Refused(gate is null ? InputOutcome.DraftPresent : InputOutcome.TimedOut, state));

            var inTheWay = gate is { Reason: InputOutcome.NoInputBox } ? gate.Detail ?? "" : null;
            if (!announced || (inTheWay is not null && !saidInTheWay))
            {
                announced = true;
                saidInTheWay |= inTheWay is not null;
                // The consent question is put when the line is about to go in, never now: say so, or the
                // user waits for a question that cannot appear until the terminal is ready.
                var asksUser = policy.CheckOwnership && caller is { } who && WouldAskUser(target, who, policy);
                try { queued?.Invoke(new WhenReadyQueued(state, asksUser, inTheWay)); }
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
    /// <summary>Whether the holder rule would put the consent question to the user for <paramref name="c"/> now.</summary>
    private bool WouldAskUser(ManagedProcess target, InputCaller c, InputPolicy policy)
    {
        var holder = target.LiveGuardedBy;
        if (policy.HolderMustBeNamed || string.IsNullOrEmpty(holder) || holder == c.Client.Id) return false;
        var callerPid = c.CallerProcessId is { } pid && ProcessTokens.IsIssued(pid) ? pid : null;
        if (_processes.IsRelated(callerPid, target.Id)) return false;
        return OwnershipGuard.IsUserHeld(holder, c.Client)
               && (c.Forced.Contains(OwnershipGuard.ForceUser) || c.Forced.Contains(holder));
    }

    private async Task<InputOutcome?> OwnershipAsync(ManagedProcess target, InputCaller c, InputPolicy policy, string? state,
        bool ask, CancellationToken ct)
    {
        var holder = target.LiveGuardedBy;
        if (string.IsNullOrEmpty(holder) || holder == c.Client.Id) return null;
        // A remote window's keys (RemoteUserKeys): no related-terminal pass and no consent question — the
        // caller is the user on another device, who takes a held terminal only by naming its holder.
        if (policy.HolderMustBeNamed)
            return c.Forced.Contains(holder)
                ? null
                : InputOutcome.Refused(InputOutcome.Held, state) with { HolderClientId = holder, Holder = holder };
        if (holder == OwnershipGuard.ReturningWindow && c.Client.IsLocalWindow) return null;
        if (holder == OwnershipGuard.ReturningWindow && c.Client.IsReturningWindow) return null;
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
                : InputOutcome.Refused(UserConsent.ReasonOf(answer), state) with { Holder = holder };
        }
        return c.Forced.Contains(holder)
            ? null
            : InputOutcome.Refused(InputOutcome.Held, state) with { HolderClientId = holder, Holder = holder };
    }

    private async Task<InputOutcome> DecideAndWriteAsync(ManagedProcess target, Func<InputPayload?> makePayload,
        bool submits, bool turnStart, InputPolicy policy, InputCaller? caller, CancellationToken ct)
    {
        // A confirmed line takes its turn in the terminal before the last look at it, not after: the line ahead of it
        // starts a turn, may bring up a question, and takes seconds in which the user can begin a line of their own.
        var confirms = policy.EnterRetries > 0 && submits && !turnStart;
        if (Gate(target, policy, out var state) is { } refused) return refused;

        var asked = target.LiveHolderId;
        if (policy.CheckOwnership && caller is { } c
            && await OwnershipAsync(target, c, policy, state, ask: true, ct).ConfigureAwait(false) is { } notYours)
            return notYours;

        var draft = default(DraftWaitResult);
        // A paired device never types beside an unfinished line at the computer, not even an Esc or a Ctrl+C
        // (either clears an agent's input box): the user's draft is theirs until they send or clear it.
        if (policy.Draft == DraftRule.RefuseIfPresent && target.Draft.Length > 0)
            return InputOutcome.Refused(InputOutcome.DraftPresent, state);
        var waits = policy.Draft switch
        {
            DraftRule.None or DraftRule.RefuseIfPresent => false,
            DraftRule.WaitIfSubmits => !turnStart && submits,
            _ => true,
        };
        var turn = confirms ? InjectionLock(target) : null;
        while (true)
        {
            if (waits) draft = Longer(draft, await _processes.WaitForUserDraftAsync(target, ct).ConfigureAwait(false));
            if (turn is null) break;
            await turn.WaitAsync(ct).ConfigureAwait(false);
            // A line the user began while this one waited its turn is waited for as any other, and not with the turn taken.
            if (!waits || !target.HasScreen || !target.Draft.IsOpen(_processes.DraftWait)) break;
            // Held from here, whatever the wait still finds: the user may send the line before it looks.
            draft = draft with { Held = true };
            turn.Release();
        }
        try
        {
            if (confirms && policy.CheckOwnership && caller is { } still)
            {
                // What one window's user allowed says nothing for the window that has taken the terminal since.
                if (target.LiveHolderId is { } holder && holder != asked && WouldAskUser(target, still, policy))
                    return InputOutcome.Refused(InputOutcome.UserHeld, state) with { Holder = holder, Draft = draft };
                if (await OwnershipAsync(target, still, policy, state, ask: false, ct).ConfigureAwait(false) is { } taken)
                    return taken with { Draft = draft };
            }
            return await LookAgainAndWriteAsync(target, makePayload, policy, state, draft, confirms, ct).ConfigureAwait(false);
        }
        finally { turn?.Release(); }

        static DraftWaitResult Longer(DraftWaitResult before, DraftWaitResult now) =>
            new(before.Waited + now.Waited, now.Held ? now.Expired : before.Expired, before.Held || now.Held);
    }

    /// <summary>The last look at the terminal, after every wait, and the write.</summary>
    /// <param name="confirms">The line takes a confirmed Enter; the caller holds the terminal's <see cref="InjectionLock"/>.</param>
    private async Task<InputOutcome> LookAgainAndWriteAsync(ManagedProcess target, Func<InputPayload?> makePayload,
        InputPolicy policy, string? state, DraftWaitResult draft, bool confirms, CancellationToken ct)
    {
        if (confirms || draft.Held || policy.Draft == DraftRule.WaitThenSkip)
        {
            // What was done meanwhile may have changed the terminal: the user's Enter, or the line before this one, started a turn.
            if (Gate(target, policy, out var now) is { } after) return after with { Draft = draft };
            state = now;
        }
        if (policy.Draft is DraftRule.WaitThenSkip or DraftRule.RefuseIfPresent && target.Draft.Length > 0)
            return InputOutcome.Refused(InputOutcome.DraftPresent, state) with { Draft = draft };
        if (makePayload() is not { } payload)
            return InputOutcome.Refused(InputOutcome.NothingToWrite, state) with { Draft = draft };

        var savedBefore = target.Saved;
        try
        {
            if (confirms && payload is { Submits: true, IsTurnStart: false, Text: { } line })
                return await TypeAndConfirmAsync(target, line, payload.OnTyped, policy, state, draft, ct).ConfigureAwait(false);
            if (policy.Shell != ShellPromptRule.Unchecked)
            {
                if (target.WriteInputUnless(() => ShellRefusal(target, policy, state, writing: true), payload.Base64) is { } no) return no with { Draft = draft };
            }
            else if (payload.IsTurnStart) target.WriteTurnStart(payload.Base64, payload.PromptRecorded);
            else if (target.WriteInput(payload.Base64, policy.FromUser, payload.Typist, payload.Answers, payload.Meant, policy.FromDevice) is { } notAll)
                return notAll with { State = state, Draft = draft };
        }
        catch (ArgumentException ex) { return Failed(InputOutcome.BadInput, ex); }
        catch (ChatRestingException) { return InputOutcome.Refused(InputOutcome.Resting, state); }
        catch (InputDeliveryUncertainException ex) { return Failed(InputOutcome.DeliveryUncertain, ex); }
        catch (InvalidOperationException ex) when (target.Model.State == ProcessModelState.Exited)
        {
            return Failed(InputOutcome.Exited, ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
            return Failed(InputOutcome.Failed, ex);
        }
        return new InputOutcome(true, State: state, Draft: draft) { Unsaved = !await SavedAsync().ConfigureAwait(false) };

        // The program has it, so it was written, whatever the disk says.
        async Task<bool> SavedAsync()
        {
            var saved = target.Saved;
            return ReferenceEquals(saved, savedBefore) // nothing the user said
                || await ChatRecord.IsSavedAsync(target.Id, saved).ConfigureAwait(false);
        }

        InputOutcome Failed(string reason, Exception ex) =>
            InputOutcome.Refused(reason, state) with { Draft = draft, Fault = ex };
    }

    /// <summary>One confirmed injection per terminal at a time (see the class remarks).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ManagedProcess, SemaphoreSlim> InjectionLocks = new();

    /// <summary>The lock a terminal's confirmed injections take. Test seam.</summary>
    internal static SemaphoreSlim InjectionLock(ManagedProcess target) => InjectionLocks.GetValue(target, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// The line, its Enter on its own once the box shows it, then the input box read until the line has left
    /// it (see the class remarks). The caller holds the terminal's <see cref="InjectionLock"/>. Write failures
    /// propagate to the caller's catch. Once the line is written the outcome is always
    /// <see cref="InputOutcome.Written"/>: nothing after this point may report it untyped.
    /// </summary>
    private async Task<InputOutcome> TypeAndConfirmAsync(ManagedProcess target, string line, Action? onTyped, InputPolicy policy,
        string? state, DraftWaitResult draft, CancellationToken ct)
    {
        target.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), policy.FromUser, fromDevice: policy.FromDevice);
        var written = new InputOutcome(true, State: state, Draft: draft);
        // From here the text is in the terminal. A cancellation, or an Enter that cannot be written (the
        // program exited under it), must not turn that into "not typed": the sender would type it again.
        try
        {
            onTyped?.Invoke();
            var outcome = await ConfirmAsync(target, line, policy, written, ct).ConfigureAwait(false);
            if (outcome is { Submitted: false, EnterPresses: 0 }) _ = EnterOnceTheBoxIsBackAsync(target, line, policy, written);
            return outcome;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException
                                       or ObjectDisposedException or InputDeliveryUncertainException)
        {
            return written with { Detail = "enter: " + ex.GetType().Name };
        }
    }

    /// <summary>
    /// The Enter a line did not get because a question came up: pressed once the input box is back with the line still in it.
    /// Not when the line has left the box meanwhile (the user sent or cleared it), and not beside what the user is typing.
    /// </summary>
    private async Task EnterOnceTheBoxIsBackAsync(ManagedProcess target, string line, InputPolicy policy, InputOutcome written)
    {
        try
        {
            for (var until = Time.GetUtcNow() + InputPolicy.DefaultReadyWait; Time.GetUtcNow() < until;)
            {
                await WaitForChangeAsync(target.NextActivityChange(), target.Draft.NextChange(), ReadyRecheck, CancellationToken.None).ConfigureAwait(false);
                if (!_processes.TryGetLiveProcess(target.Id, out var live) || !ReferenceEquals(live, target)) return;
                if (target.Draft.Length > 0 || InTheWay(target) is not null || target.InputBoxText() is not { } box) continue;
                if (!HoldsLine(box, line)) return;
                var turn = InjectionLock(target);
                await turn.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (target.Draft.Length > 0 || target.InputBoxText() is not { } now || !HoldsLine(now, line)) continue;
                    var outcome = await ConfirmAsync(target, line, policy, written, CancellationToken.None).ConfigureAwait(false);
                    if (outcome.EnterPresses == 0) continue;
                    ServerLog.Log($"input.enter: {target.Id} the question is gone: submitted={outcome.Submitted?.ToString() ?? "unconfirmed"}");
                    return;
                }
                finally { turn.Release(); }
            }
        }
        catch (Exception ex) { ServerLog.Log($"input.enter: {target.Id} failed: {ex.GetType().Name}"); }
    }

    /// <summary>What an Enter would answer now (<see cref="ManagedProcess.InTheWayOfALine"/>). The screen of a terminal that is being handed over stands still, so it proves nothing.</summary>
    private static string? InTheWay(ManagedProcess target) =>
        target.CurrentActivity(DateTime.UtcNow) is not { } looks ? null
        : target.IsFrozen && target.DetectedAgent is not null ? ""
        : target.InTheWayOfALine(looks);

    private async Task<InputOutcome> ConfirmAsync(ManagedProcess target, string line, InputPolicy policy,
        InputOutcome written, CancellationToken ct)
    {
        // The echo: never an Enter in the same burst as the line, and not before the box shows it if it will.
        var shown = false;
        var box = (string?)null;
        var drawsBox = AgentCatalog.Find(target.DetectedAgent) is { DrawsInputBox: true };
        for (var waited = TimeSpan.Zero; ;)
        {
            await Task.Delay(EchoPoll, Time, ct).ConfigureAwait(false);
            waited += EchoPoll;
            box = target.InputBoxText();
            if (box is not null && HoldsLine(box, line)) { shown = true; break; }
            // An agent that draws its box all the time is between two frames: its Enter waits for the box, which the line is in.
            if ((box is null && !drawsBox) || waited >= EchoWait) break;
        }
        // Nothing to read on this terminal (not an agent, or no box): one Enter, and nothing to confirm.
        if (box is null && target.DetectedAgent is null)
        {
            target.WriteInput(Enter, policy.FromUser, fromDevice: policy.FromDevice);
            return written with { EnterPresses = 1 };
        }

        var presses = 0;
        while (true)
        {
            // A question may have come up since the line went in, or since the last Enter: the next one would answer it.
            if (InTheWay(target) is { } inTheWay)
                return presses == 0
                    ? written with { Submitted = false, Reason = InputOutcome.NotSubmitted, Detail = inTheWay }
                    : written with { EnterPresses = presses, Detail = inTheWay };
            target.WriteInput(Enter, policy.FromUser, fromDevice: policy.FromDevice);
            presses++;
            var wait = presses == 1 ? EnterSettle : EnterRetryDelays[Math.Min(presses - 2, EnterRetryDelays.Length - 1)];
            await Task.Delay(wait, Time, ct).ConfigureAwait(false);
            var verdict = target.CurrentActivity(DateTime.UtcNow);
            var check = verdict is null ? SubmitCheckResult.Unknown : JudgeSubmit(target.InputBoxText(), verdict.Busy, line, shown);
            var now = written with { EnterPresses = presses };
            switch (check)
            {
                case SubmitCheckResult.Submitted: return now with { Submitted = true };
                case SubmitCheckResult.Unknown: return now;
            }
            // Still in the box, or nothing proves it left. Another Enter — unless the retries are spent, or the
            // user has started typing beside it, whose line an Enter would send.
            if (presses > policy.EnterRetries || target.Draft.Length > 0)
                return check == SubmitCheckResult.Silent
                    ? now
                    : now with { Submitted = false, Reason = InputOutcome.NotSubmitted };
        }
    }

    /// <summary>Not yet / submitted / no box to read / a box that never showed the line, so its emptiness proves nothing.</summary>
    internal enum SubmitCheckResult { Submitted, NotYet, Unknown, Silent }

    /// <summary>How much of the line, whitespace removed, the box must still show to hold it (a box wraps and scrolls).</summary>
    internal const int SubmitHeadChars = 32;

    /// <summary>How many of the line's last letters and digits stand for its end (agnt's <c>inputTailRunes</c>).</summary>
    internal const int SubmitTailChars = 12;

    /// <summary>
    /// Whether an Enter submitted <paramref name="line"/>: the agent's input box (<paramref name="box"/>, null
    /// when none is on screen) still showing the line — or a paste placeholder standing in for it — is not yet;
    /// a box without it is submitted when the box showed it before the Enter (<paramref name="shown"/>), and
    /// proves nothing when it never did (<see cref="SubmitCheckResult.Silent"/>); the agent's own busy marker is
    /// proof either way; with no box and no marker, unknown.
    /// </summary>
    internal static SubmitCheckResult JudgeSubmit(string? box, bool busyMarker, string line, bool shown = true)
    {
        if (box is not null && HoldsLine(box, line)) return SubmitCheckResult.NotYet;
        if (busyMarker) return SubmitCheckResult.Submitted;
        if (box is null) return SubmitCheckResult.Unknown;
        return shown ? SubmitCheckResult.Submitted : SubmitCheckResult.Silent;
    }

    /// <summary>The box shows the line: its start or its last letters and digits (a long line wraps and scrolls), or a paste placeholder.</summary>
    internal static bool HoldsLine(string box, string line)
    {
        if (box.Contains("[Pasted text", StringComparison.OrdinalIgnoreCase)) return true;
        var squashed = Squash(box);
        var head = Squash(line);
        if (head.Length > SubmitHeadChars) head = head[..SubmitHeadChars];
        if (head.Length > 0 && squashed.Contains(head, StringComparison.Ordinal)) return true;
        var tail = Alnum(line);
        if (tail.Length > SubmitTailChars) tail = tail[^SubmitTailChars..];
        return tail.Length >= 4 && Alnum(box).Contains(tail, StringComparison.Ordinal);

        static string Squash(string s) => string.Concat(s.Where(ch => !char.IsWhiteSpace(ch)));
        static string Alnum(string s) => string.Concat(s.Where(char.IsLetterOrDigit));
    }

    /// <summary>
    /// Whether <paramref name="verdict"/> is a program waiting at its prompt for typed input — the activity
    /// model's own reading, not a second heuristic: idle, needs-input, or working ONLY in the background
    /// (<see cref="ActivityClassifier.Verdict.InBackground"/>: the turn is over and the agent's busy marker is
    /// down, but work it started — a subagent, a shell, a monitor — is still running and will wake it). The
    /// last is "working" to the user (nothing is owed by them yet), but the prompt itself is idle at its input
    /// box and takes a line exactly as an idle one does: Claude Code queues it as the next prompt. Refusing it
    /// held a when-ready message for the whole of a long background run.
    /// </summary>
    internal static bool AtPrompt(ActivityClassifier.Verdict verdict, bool needsInputCounts) =>
        verdict.State == ActivityClassifier.Idle
        || (needsInputCounts && verdict.State == ActivityClassifier.NeedsInput)
        || (verdict is { State: ActivityClassifier.Working, InBackground: true, Busy: false });

    /// <summary>The terminal, activity and agent-prompt checks. Null when the write may go ahead.</summary>
    private static InputOutcome? Gate(ManagedProcess target, InputPolicy policy, out string? state)
    {
        state = null;
        // A read-only terminal (process.createReadonly) takes nothing from anyone, whatever the policy.
        if (target.IsReadOnly) return InputOutcome.Refused(InputOutcome.ReadOnly);
        if (target.IsResting) return InputOutcome.Refused(InputOutcome.Resting);
        if (policy.RequireScreen && !target.HasScreen) return InputOutcome.Refused(InputOutcome.NoTerminal);
        // A paired device's input (RemoteUserKeys): never into a prompt for a secret, and — unless the device has
        // the Full terminal scope — only into an agent CLI. Read on every attempt, so a when-ready message that
        // waited is judged by the screen as it is when it goes in.
        if (policy.RefuseSecretPrompt && target.ShowsSecretPrompt()) return InputOutcome.Refused(InputOutcome.SecretPrompt);
        if (policy.AgentOnly)
        {
            // CurrentActivity refreshes the agent found under a shell (a pwsh tab running claude).
            if (target.CurrentActivity(DateTime.UtcNow) is null) return InputOutcome.Refused(InputOutcome.Exited);
            if (target.DetectedAgent is null) return InputOutcome.Refused(InputOutcome.NotAnAgent);
        }
        if (policy.RequireAgentPrompt && !ProcessTokens.IsIssued(target.Model.Id))
            return InputOutcome.Refused(InputOutcome.NotAnAgent);
        if (policy.Activity == ActivityGate.Unchecked) return null;

        // CurrentActivity first: it is also what refreshes the agent found under a shell.
        if (target.CurrentActivity(DateTime.UtcNow) is not { } verdict) return InputOutcome.Refused(InputOutcome.Exited);
        state = verdict.State;
        if (policy.RequireAgentPrompt)
        {
            if (target.DetectedAgent is not { } agent || verdict.Generic) return InputOutcome.Refused(InputOutcome.NotAnAgent, state);
            // An agent known only by name reads idle when merely quiet, a question on its screen included — unless the
            // agent said where it is itself (agy's OSC 7501, a lifecycle hook), which is no guess.
            if (!ActivityClassifier.HasPromptRules(agent) && !ActivityClassifier.IsOwnWord(verdict))
                return InputOutcome.Refused(InputOutcome.NoPromptRules, state) with { Detail = agent };
        }
        var allowed = policy.Activity switch
        {
            ActivityGate.IdleOnly => state == ActivityClassifier.Idle,
            ActivityGate.IdleOrNeedsInput => AtPrompt(verdict, needsInputCounts: true),
            ActivityGate.TurnOver => AtPrompt(verdict, needsInputCounts: false),
            _ => true,
        };
        // Being handed to another daemon: its screen stands still here, so what is on it now cannot be seen. If that is called off, a line that waits goes in.
        if (target.IsFrozen && policy.Shell == ShellPromptRule.Unchecked && target.DetectedAgent is not null)
            return InputOutcome.Refused(InputOutcome.Busy, state);
        // A question is named as one, though some policies have no business at needs-input at all; an agent in its turn is busy.
        if ((allowed || state == ActivityClassifier.NeedsInput) && policy.Shell == ShellPromptRule.Unchecked
            && target.InTheWayOfALine(verdict) is { } inTheWay)
            return InputOutcome.Refused(InputOutcome.NoInputBox, state) with { Detail = inTheWay };
        if (!allowed) return InputOutcome.Refused(InputOutcome.Busy, state);
        return policy.Shell == ShellPromptRule.Unchecked ? null : ShellRefusal(target, policy, state, writing: false);
    }

    /// <summary>
    /// A line meant for the shell itself, asked again right before the write, with the terminal's input held
    /// (<paramref name="writing"/>): what was a prompt a moment ago may be a question now, or have the user's text after it.
    /// </summary>
    private static InputOutcome? ShellRefusal(ManagedProcess target, InputPolicy policy, string? state, bool writing)
    {
        // Being handed to another daemon: its screen stands still here.
        if (target.IsFrozen) return InputOutcome.Refused(InputOutcome.NotAtPrompt, state) with { Detail = "frozen" };
        if (writing && target.Draft.Length > 0) return InputOutcome.Refused(InputOutcome.DraftPresent, state);
        if (writing && policy.ShellKeys is { } seen && seen != target.Draft.LineSeq)
            return InputOutcome.Refused(InputOutcome.NotAtPrompt, state) with { Detail = "answered" };
        return target.ShellPrompt() switch
        {
            ShellPromptState.AtPrompt => null,
            ShellPromptState.Unproven when policy.Shell == ShellPromptRule.UsersWord => null,
            ShellPromptState.Question => InputOutcome.Refused(InputOutcome.Question, state),
            var at => InputOutcome.Refused(InputOutcome.NotAtPrompt, state) with { Detail = at.ToString() },
        };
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
    /// <summary>
    /// At its prompt: idle, waiting on input, or working only in the background with its turn over
    /// (<see cref="TerminalInputWriter.AtPrompt"/>): a typed message.
    /// </summary>
    IdleOrNeedsInput,
    /// <summary>
    /// Idle, or working only in the background with its turn over (<see cref="TerminalInputWriter.AtPrompt"/>) —
    /// never needs-input, where Enter would answer the highlighted choice: the mailbox ping.
    /// </summary>
    TurnOver,
    /// <summary>Idle only — never needs-input, and not while background work will still wake the agent.</summary>
    IdleOnly,
}

/// <summary>What input needs to know of the shell it goes to.</summary>
internal enum ShellPromptRule
{
    Unchecked,
    /// <summary>Only on proof that the shell itself is at its prompt.</summary>
    Proven,
    /// <summary>The user said it is; refused only where it is known not to be.</summary>
    UsersWord,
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
    /// <summary>
    /// Not waited for: any unsent text of the user's refuses the write at once (<c>draft-present</c>), whatever
    /// the bytes are — a paired device's keys, which must not clobber a line someone left at the computer.
    /// </summary>
    RefuseIfPresent,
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
/// <param name="AgentOnly">Only into a terminal running an agent CLI the daemon recognises (<c>not-an-agent</c>).</param>
/// <param name="RefuseSecretPrompt">Never into a terminal whose cursor row asks for a secret (<c>secret-prompt</c>).</param>
/// <param name="Shell">Only into a shell that is at its prompt (<see cref="ShellPromptProbe"/>), read right before the write
/// (<c>question</c>, <c>not-at-prompt</c>).</param>
/// <param name="HolderMustBeNamed">
/// With <paramref name="CheckOwnership"/>: a held terminal is written only when the caller named its holder in
/// <c>force</c> — no related-terminal pass, no consent question (<see cref="RemoteUserKeys"/>).
/// </param>
/// <param name="FromDevice">The user typed it on a paired device.</param>
internal sealed record InputPolicy(
    bool RequireScreen, ActivityGate Activity, bool RequireAgentPrompt, bool CheckOwnership,
    DraftRule Draft, bool FromUser = false, string? LogName = null, TimeSpan? ReadyWait = null, int EnterRetries = 0,
    bool HolderMustBeNamed = false, bool AgentOnly = false, bool RefuseSecretPrompt = false,
    ShellPromptRule Shell = ShellPromptRule.Unchecked, long? ShellKeys = null, bool FromDevice = false)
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

    /// <summary>
    /// <c>process.input</c> from a paired DEVICE: a REMOTE window (the user's phone, through the web host), or a
    /// window that says <c>device: true</c> for a phone it relays. Typed as they come, but they are not the
    /// desktop draft, and they never go in beside it: any unsent line at the computer refuses them
    /// (<c>draft-present</c>) — an Esc or a Ctrl+C clears an agent's input box as surely as an Enter submits it.
    /// A terminal another client holds — the desktop window included — is written only with that holder named in
    /// <c>force</c>; there is no consent question to ask the user, who is the one typing. Only into an agent CLI
    /// (<c>not-an-agent</c>; <see cref="RemoteFullTerminalKeys"/> lifts it for a device with the Full terminal
    /// scope), and never into a prompt for a secret (<c>secret-prompt</c>). Logged as <c>input.remote</c>, never
    /// the keys.
    /// </summary>
    public static readonly InputPolicy RemoteUserKeys = new(false, ActivityGate.Unchecked, false, true, DraftRule.RefuseIfPresent,
        LogName: "input.remote", HolderMustBeNamed: true, AgentOnly: true, RefuseSecretPrompt: true, FromDevice: true);

    /// <summary><see cref="RemoteUserKeys"/> for a device with the Full terminal scope: plain shells too, every other guard kept.</summary>
    public static readonly InputPolicy RemoteFullTerminalKeys = RemoteUserKeys with { AgentOnly = false };

    /// <summary>
    /// The keys policy for a <c>process.input</c> from <paramref name="client"/>: the local window's own keys, a
    /// device's (a remote window, or a window relaying for a phone with <paramref name="device"/>), or anyone
    /// else's. <paramref name="fullTerminal"/> matters only for a device. A device flag never widens anything:
    /// every device policy is narrower than the local window's.
    /// </summary>
    public static InputPolicy KeysFrom(ServerClient client, bool device = false, bool fullTerminal = false)
    {
        if (!client.IsWindow) return AgentKeys;
        if (client.IsLocalWindow && !device) return UserKeys;
        return fullTerminal ? RemoteFullTerminalKeys : RemoteUserKeys;
    }

    /// <summary>
    /// A paired device's compose box (<c>msg.send</c> typed, when ready, from a device): held until the target is
    /// at its prompt with no unsent line of the user's, then typed under every typed-message guard, its Enter
    /// confirmed — plus the device rules of <see cref="RemoteUserKeys"/>: the holder named, an agent (unless
    /// <paramref name="fullTerminal"/>), never a secret prompt.
    /// </summary>
    public static InputPolicy DeviceMessageWhenReady(TimeSpan timeout, bool fullTerminal) =>
        TypedMessageWhenReady(timeout) with
        {
            LogName = "input.remote", HolderMustBeNamed = true, AgentOnly = !fullTerminal, RefuseSecretPrompt = true, FromDevice = true,
        };

    /// <summary>
    /// A paired device's compose box typed NOW (<c>msg.send</c> typed, not when ready): into the terminal whatever it is
    /// doing with <paramref name="interrupt"/> — a terminal is never queued by BeagleTerm; a TUI that is busy (Claude
    /// Code mid-turn) queues typed input itself — its Enter confirmed, under the device rules of
    /// <see cref="RemoteUserKeys"/>: the holder named, an agent (unless <paramref name="fullTerminal"/>), never a secret
    /// prompt, and never beside an unsent line at the computer (<c>draft-present</c> at once, as the device's keys).
    /// </summary>
    public static InputPolicy DeviceMessage(bool interrupt, bool fullTerminal) =>
        TypedMessage(interrupt) with
        {
            Draft = DraftRule.RefuseIfPresent, LogName = "input.remote", HolderMustBeNamed = true, AgentOnly = !fullTerminal,
            RefuseSecretPrompt = true, FromDevice = true,
        };

    /// <summary>A typed <c>msg.send</c>: at its prompt (any state with <paramref name="interrupt"/>), its Enter sent on its own and confirmed.</summary>
    public static InputPolicy TypedMessage(bool interrupt) =>
        new(true, interrupt ? ActivityGate.Any : ActivityGate.IdleOrNeedsInput, false, true, DraftRule.WaitThenType,
            EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary>
    /// <paramref name="policy"/> for a line that found a dialog in its way and lies in the mailbox meanwhile: typed under the same
    /// guards once the input box is back, for up to <paramref name="wait"/>, and never after a line of the user's.
    /// </summary>
    public static InputPolicy OnceTheBoxIsBack(InputPolicy policy, TimeSpan wait) =>
        policy with { ReadyWait = wait, Draft = DraftRule.WaitThenSkip, LogName = policy.LogName ?? "msg.whenReady" };

    /// <summary>A typed note from BeagleTerm itself, on the user's behalf: idle only, no holder check.</summary>
    public static readonly InputPolicy DaemonNote = new(true, ActivityGate.IdleOnly, false, false, DraftRule.WaitThenType, LogName: "input.daemonNote",
        EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary>The mailbox ping: an agent at its prompt with its turn over, never over the user's unsent text.</summary>
    public static readonly InputPolicy MailboxPing = new(true, ActivityGate.TurnOver, true, false, DraftRule.WaitThenSkip,
        EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary>
    /// The resume line BeagleTerm types into a shell restarted after a server replace, for the Claude that ran in it
    /// (<see cref="Shutdown.ShellAgentResume"/>): a screen, any live state (a shell just drawn is not yet "idle"), no
    /// holder check (the restart is the user's terminal coming back), never over the user's unsent text, and only at the
    /// shell's own prompt: an rc file's passphrase or [Y/n] would take the line as its answer.
    /// </summary>
    public static readonly InputPolicy ShellResume = new(true, ActivityGate.Any, false, false, DraftRule.WaitThenSkip,
        LogName: "input.shellResume", Shell: ShellPromptRule.Proven);

    /// <summary>
    /// The same line when the user presses "Resume now" on its note: they see the terminal, so a prompt BeagleTerm cannot
    /// prove is enough. Still never into a question or a running program, nor after unsent text.
    /// </summary>
    public static readonly InputPolicy ShellResumeNow = ShellResume with { Draft = DraftRule.RefuseIfPresent, Shell = ShellPromptRule.UsersWord };

    /// <summary>
    /// A whole command at the user's press ("Run again"), for a caller whose keys go by <paramref name="keys"/>: its
    /// Enter would run whatever stands before it, so only at a prompt that is proven, with nothing typed at it.
    /// </summary>
    public static InputPolicy CommandAtPrompt(InputPolicy keys) => keys with
    {
        RequireScreen = true, FromUser = false, Draft = DraftRule.RefuseIfPresent, Shell = ShellPromptRule.Proven, LogName = "input.command",
    };

    /// <summary>
    /// Auto-continue (<see cref="AutoContinue"/>): the line BeagleTerm types into an agent resumed after its turn
    /// was cut by a daemon restart. A screen, idle only (never needs-input, where Enter answers a question — a
    /// trust prompt included), an agent CLI at its prompt with prompt rules, no holder check (the user armed it,
    /// and the window that holds it is theirs), never over the user's unsent text, its Enter confirmed.
    /// </summary>
    public static readonly InputPolicy AutoContinue = new(true, ActivityGate.IdleOnly, true, false, DraftRule.WaitThenSkip,
        LogName: "input.autoContinue", EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary>
    /// A key of a press on an answer button (<c>process.answerPrompt</c>): an arrow to the choice the user pressed, or its
    /// Enter. Only the user's window can ask for one, so there is no holder check: another window of theirs may hold the
    /// terminal. The activity is not read here; <see cref="PromptReader"/> reads the question itself off the screen right
    /// before each key. Never beside the user's unsent text, which an Enter would send if the question had just gone.
    /// </summary>
    public static readonly InputPolicy PromptAnswer = new(true, ActivityGate.Unchecked, false, false, DraftRule.RefuseIfPresent,
        LogName: "input.promptAnswer", AgentOnly: true, RefuseSecretPrompt: true);

    /// <summary>
    /// The user pressed Resume for a Claude session that stopped on a limit (<c>claudeacct.resume</c>): any state, since
    /// the limit message can read as a question, but an agent at its prompt and never over the user's unsent text.
    /// </summary>
    public static readonly InputPolicy UserResume = new(true, ActivityGate.Any, true, false, DraftRule.WaitThenSkip,
        LogName: "input.userResume", EnterRetries: TerminalInputWriter.DefaultEnterRetries);

    /// <summary>
    /// A <c>/claude</c> chat's prompt queue (<see cref="ClaudeChatQueueAgent"/>): the daemon writes a queued prompt
    /// (or the interrupt of Interrupt &amp; send) into the chat's stdin on the user's behalf. A pipes process has no
    /// screen, no activity verdict to gate on and no draft; the queue decided the moment (a turn's end), and the
    /// holder rule was applied to the <c>process.queue</c> op that put the prompt there. Logged, never the text.
    /// </summary>
    public static readonly InputPolicy ChatQueue = new(false, ActivityGate.Unchecked, false, false, DraftRule.None,
        LogName: "input.chatQueue");
}

/// <summary>What is written: raw base64 bytes, or one line made safe here.</summary>
internal sealed record InputPayload(string Base64, bool Submits, bool IsTurnStart = false)
{
    /// <summary>A <see cref="Line"/> payload's text, without its Enter (what a confirmed submit types first).</summary>
    public string? Text { get; init; }

    /// <summary>The terminal block of the window that typed it, which gets unread keys back (<see cref="UnreadTyping"/>).</summary>
    public string? Typist { get; init; }

    /// <summary>The only place a key that waited may be typed into (<see cref="ManagedProcess.TypingPlace"/>).</summary>
    public string? Meant { get; init; }

    /// <summary>The program's question this answers, when it is a window's automatic reply (<see cref="AnsweredQuestions"/>).</summary>
    public AnswerName? Answers { get; init; }

    /// <summary>The turn's prompt is in the chat's record already (<see cref="ManagedProcess.RecordPrompt"/>).</summary>
    public bool PromptRecorded { get; init; }

    /// <summary>Called the moment a <see cref="Line"/> that takes a confirmed Enter is in the terminal, before its Enter.</summary>
    public Action? OnTyped { get; init; }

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

/// <summary>A when-ready write that has to wait: the activity state it waits in, and whether the user will be asked once it is ready.</summary>
/// <param name="InTheWay">What stands where the agent's input box would be (<see cref="ManagedProcess.InTheWayOfALine"/>); null: nothing does.</param>
internal readonly record struct WhenReadyQueued(string? State, bool AsksUser, string? InTheWay = null);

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

    /// <summary>
    /// Written, except for its Ctrl+C, Ctrl+\ or Ctrl+Z: the program is stopped and did not get them. A write that was
    /// nothing else is refused as <see cref="ProgramStopped"/>.
    /// </summary>
    public bool SignalKeysDropped { get; init; }

    /// <summary>Written, but the chat's record could not take it (<see cref="ManagedProcess.Saved"/>): a restart would not show it.</summary>
    public bool Unsaved { get; init; }

    public const string NothingToWrite = "nothing-to-write";
    /// <summary>The program is stopped (Ctrl+Z), and nothing but keys it cannot get then was sent.</summary>
    public const string ProgramStopped = InputRefusalCodes.ProgramStopped;
    public const string NoTerminal = "no-terminal";
    /// <summary>A read-only terminal: fed by its creator, never typed into.</summary>
    public const string ReadOnly = "read-only";
    /// <summary>A finished thread the daemon is stopping: a message goes to its queue, which starts it again.</summary>
    public const string Resting = "resting";
    public const string Exited = "exited";
    public const string Busy = "busy";
    /// <summary>An agent shows a dialog or a question, or no input box: the line would answer it. <see cref="Detail"/> says what is there, or nothing.</summary>
    public const string NoInputBox = "no-input-box";
    public const string NotAnAgent = "not-an-agent";
    /// <summary>The cursor's row asks for a secret: a paired device never types into it.</summary>
    public const string SecretPrompt = "secret-prompt";
    /// <summary>The cursor's row asks for something, which the input would have answered.</summary>
    public const string Question = "question";
    /// <summary>The shell is not at its prompt, or nothing proves that it is.</summary>
    public const string NotAtPrompt = "not-at-prompt";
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
    public bool IsOwnershipRefusal => Reason is Held or UserHeld or "user-declined" or "user-no-answer" or "user-no-window" or "user-not-asked";
}

/// <summary>The chat is being stopped as a finished thread, and nothing was written.</summary>
internal sealed class ChatRestingException() : InvalidOperationException("The chat is being stopped.");
