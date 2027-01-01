using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tells an idle agent it has mail: types one line — <c>[beagleterm] 1 unread message from %9 claude (m1):
/// read it with message_read</c> — into its terminal and presses Enter (docs/features/process-messaging.md,
/// "Idle ping").
///
/// <para>
/// A mailbox message is only seen by an agent that calls <c>message_read</c>, and an agent sitting at its
/// prompt calls nothing: a message from a teammate sat unread for fourteen hours. The ping is what wakes
/// it. It rides the typed-message rules (<see cref="MessageRpcHandler"/>), tightened for a line nobody
/// asked for at that moment:
/// </para>
/// <list type="bullet">
/// <item><b>An agent at its prompt, nothing else.</b> The terminal has a screen and a process token (it can
/// read its own mailbox), the daemon recognises an agent CLI in it (<see cref="ManagedProcess.DetectedAgent"/>
/// — the classifier's own rule), and the verdict comes from that agent's rules, not the generic
/// stdin match. A plain shell never qualifies: there the line would run as a command. Nor does an agent
/// the classifier knows only by name (<see cref="ActivityClassifier.HasPromptRules"/>): its idle is just
/// "quiet", and a question on its screen reads the same, so the Enter could answer it.</item>
/// <item><b>Its turn is over.</b> <c>idle</c>, or <c>working</c> only because of a background job it left running
/// (<see cref="TerminalInputWriter.AtPrompt"/>): it sits at its prompt either way, and the job may run for hours.
/// Never in the middle of a turn; never <c>needs-input</c>, where the Enter would answer whatever the prompt has
/// highlighted; never while its input box is not on the screen (<see cref="ManagedProcess.InTheWayOfALine"/>).</item>
/// <item><b>Never over the user's line.</b> It waits for the user's unfinished line like a typed send
/// (<see cref="UserDraft"/>), but where a typed send goes in once the draft window passes, a ping does
/// not: any unsent text left in the terminal skips this ping, and the end of the next turn tries again.</item>
/// <item><b>No consent question for a terminal the user's window holds.</b> The ping is the daemon's, on
/// the user's behalf, in a terminal that is idle and has no draft: asking Allow / Deny for every mail
/// would be a worse interruption than the line it guards. A client cannot direct it — its text is fixed
/// and names only addresses and message ids, never a body.</item>
/// <item><b>Once per batch.</b> The gate lives on the mailbox (<see cref="ProcessMailboxes.TakePing"/>): a
/// ping disarms it, and only a new pingable message — or the agent reading or acking — re-arms it. An agent
/// that ignores the ping is not pinged again for the same mail; a message read before the agent goes idle
/// is not pinged at all.</item>
/// <item><b>One agent at a time.</b> Pings start turns, so a message to many agents types its lines
/// <see cref="Spacing"/> apart. Every guard is asked again when a ping's turn comes.</item>
/// </list>
/// <para>
/// Two triggers, no polling of its own: a message arriving while the agent is at its prompt
/// (<see cref="Trigger"/> from <c>msg.send</c>), and the agent's activity changing to that with mail owed
/// (<see cref="Observe"/>, from the activity tick that already classifies every terminal). Off for a
/// sender with <c>noPing</c>, and for the whole daemon with <c>BEAGLE_MAILBOX_PING=off</c>.
/// </para>
/// </summary>
internal sealed class MailboxPing
{
    /// <summary><c>off</c> (or 0/false/no) switches the ping off for the whole daemon; anything else is on.</summary>
    internal const string EnvVar = "BEAGLE_MAILBOX_PING";

    internal const int MaxSendersNamed = 3;
    internal const int MaxIdsNamed = 5;

    internal enum Outcome { Pinged, Off, NotAnAgent, NoPromptRules, NotIdle, NothingOwed, AlreadyPinging, DraftOpen, Exited }

    private readonly ProcessMailboxes _mailboxes;
    private readonly ProcessRpcHandler _processes;
    private readonly ConcurrentDictionary<string, Task<Outcome>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<ManagedProcess, StrongBox<string>> _lastState = new();
    private readonly object _slotLock = new();
    private long? _lastSlot; // a monotonic timestamp: a wall clock set back must not hold pings

    public MailboxPing(ProcessMailboxes mailboxes, ProcessRpcHandler processes)
    {
        _mailboxes = mailboxes;
        _processes = processes;
    }

    /// <summary>Daemon-wide switch, from <see cref="EnvVar"/>. Test seam.</summary>
    internal bool Enabled { get; set; } = IsEnabled(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>The least time between two pings of this daemon, so a burst to many agents does not start them all at once. Test seam.</summary>
    internal TimeSpan Spacing { get; set; } = TimeSpan.FromSeconds(2);

    internal static bool IsEnabled(string? setting) =>
        setting?.Trim().ToLowerInvariant() is not ("off" or "0" or "false" or "no");

    /// <summary>
    /// The activity tick's verdict for one live process. A change TO idle, or to working only in the background,
    /// pings when mail is owed; staying there does not (a ping that was skipped waits for the next change).
    /// </summary>
    internal void Observe(MessageRpcHandler.Peer peer, ActivityClassifier.Verdict verdict)
    {
        var pingable = !TerminalInputWriter.AtPrompt(verdict, needsInputCounts: false) ? ""
            : verdict.State == ActivityClassifier.Idle ? "became idle" : "only background work left";
        var previous = _lastState.TryGetValue(peer.Process, out var box) ? box.Value : null;
        if (box is null) _lastState.AddOrUpdate(peer.Process, new StrongBox<string>(pingable));
        else box.Value = pingable;
        if (pingable.Length > 0 && previous != pingable) _ = Trigger(peer, pingable);
    }

    /// <summary>
    /// Pings <paramref name="peer"/> if it is owed one and can take it now. Returns at once with the
    /// attempt (which may wait on the user's draft); a ping already under way absorbs this one.
    /// </summary>
    internal Task<Outcome> Trigger(MessageRpcHandler.Peer peer, string why)
    {
        if (!Enabled) return Task.FromResult(Outcome.Off);
        if (!_mailboxes.PingDue(peer.Address)) return Task.FromResult(Outcome.NothingOwed);
        if (Refusal(peer.Process) is { } refused)
        {
            if (refused.Reason == InputOutcome.NoInputBox) LookAgain(peer);
            if (refused.Reason == InputOutcome.NoPromptRules)
                ServerLog.Log($"msg.ping: {peer.Address} ping skipped: no prompt rules for {refused.Detail}");
            return Task.FromResult(OutcomeOf(refused));
        }

        var attempt = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlight.TryAdd(peer.Id, attempt.Task))
            return Task.FromResult(Outcome.AlreadyPinging);
        _ = RunAsync(peer, why, attempt);
        return attempt.Task;
    }

    /// <summary>
    /// What a sender is told of a message just put in the mailbox of an agent that is not in a turn: the agent's
    /// state and, in words, whether it is woken. Null for one that is working (its turn picks the mail up) or that
    /// is no agent.
    /// </summary>
    internal (string State, string Note)? OutlookFor(ManagedProcess process, bool ping)
    {
        var refused = Refusal(process);
        if (refused is { Reason: not (InputOutcome.Busy or InputOutcome.NoPromptRules or InputOutcome.NoInputBox) }) return null;
        if (refused is { Reason: InputOutcome.NoInputBox, State: not ActivityClassifier.NeedsInput })
            return (refused.State ?? ActivityClassifier.Unknown, "its input box is not on its screen: " +
                (ping && Enabled ? "it is told of the message when the box is back" : "it is not told of the message"));
        if (refused is { State: ActivityClassifier.NeedsInput })
            return (ActivityClassifier.NeedsInput, "it is waiting for the user's answer, which this does not disturb: " +
                (ping && Enabled && refused.Reason != InputOutcome.NoPromptRules
                    ? "it is told of the message when it is back at its prompt" : "it is not told of the message"));
        if (refused is { Reason: InputOutcome.Busy } or { State: not ActivityClassifier.Idle }) return null;
        return (ActivityClassifier.Idle, "it is idle: " +
            (!ping ? "no ping was asked for, so it sees the message only when something else starts a turn"
            : !Enabled ? "pings are off on its host, so it sees the message only when something else starts a turn"
            : refused is not null ? "BeagleTerm cannot wake this kind of agent, so it sees the message only when it reads its mailbox"
            : process.Draft.Length > 0 ? "the user has an unsent line there, so it is told once that line is sent or cleared, or after its next turn"
            : "BeagleTerm now types a line that it has mail, which starts a turn"));
    }

    /// <summary>A dialog was in the way. Its going may be no change of the agent's state, so the next tick looks as if it were one.</summary>
    private void LookAgain(MessageRpcHandler.Peer peer) => _lastState.AddOrUpdate(peer.Process, new StrongBox<string>(""));

    /// <summary>Test seam: the ping under way for a process, or a finished task.</summary>
    internal Task WhenSettled(string processId) =>
        _inFlight.TryGetValue(processId, out var t) ? t : Task.CompletedTask;

    private async Task RunAsync(MessageRpcHandler.Peer peer, string why, TaskCompletionSource<Outcome> attempt)
    {
        Outcome outcome;
        try { outcome = await PingAsync(peer, why).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ServerLog.Log($"msg.ping: {peer.Address} failed: {ex.GetType().Name}");
            outcome = Outcome.Exited;
        }
        _inFlight.TryRemove(new KeyValuePair<string, Task<Outcome>>(peer.Id, attempt.Task));
        attempt.TrySetResult(outcome);
    }

    private async Task<Outcome> PingAsync(MessageRpcHandler.Peer peer, string why)
    {
        if (TakeSlot() is { Ticks: > 0 } wait) await Task.Delay(wait, _processes.Input.Time).ConfigureAwait(false);

        // Every guard is the input writer's (InputPolicy.MailboxPing): an agent with prompt rules, its turn over,
        // after the user's draft and never over unsent text, decided again after any wait. The line is
        // made only then, so it counts what is unread at the moment it is typed — and taking it is what
        // disarms the gate, so a read meanwhile leaves nothing to say.
        IReadOnlyList<ProcessMailboxes.Message>? unread = null;
        var written = await _processes.Input.WriteAsync(peer.Process, () =>
            {
                unread = _mailboxes.TakePing(peer.Address);
                return unread is { Count: > 0 } ? InputPayload.Line(PingLine(unread), submit: true) : null;
            },
            InputPolicy.MailboxPing, caller: null, CancellationToken.None).ConfigureAwait(false);

        if (!written.Written)
        {
            if (unread is { Count: > 0 }) _mailboxes.Rearm(peer.Address); // taken, but the write failed
            if (written.Reason == InputOutcome.NoInputBox) LookAgain(peer);
            if (written.Reason == InputOutcome.DraftPresent)
                ServerLog.Log($"msg.ping: {peer.Address} skipped: the user has an unsent line");
            return OutcomeOf(written);
        }
        _mailboxes.Pinged(unread!);
        // Who and how many, never what: bodies are the mailbox's.
        ServerLog.Log($"msg.ping: {peer.Address} ({why}) {unread!.Count} unread " +
                      $"[{string.Join(',', unread.Select(m => m.Id))}] from {string.Join(',', unread.Select(m => m.From.Address).Distinct())}" +
                      (written.Draft.Held ? $" after {(long)written.Draft.Waited.TotalMilliseconds}ms of the user's draft" : ""));
        return Outcome.Pinged;
    }

    /// <summary>Books the next free moment for a ping, and says how long it is until then.</summary>
    private TimeSpan TakeSlot()
    {
        lock (_slotLock)
        {
            var time = _processes.Input.Time;
            var now = time.GetTimestamp();
            var slot = _lastSlot is { } last ? Math.Max(now, last + (long)(Spacing.TotalSeconds * time.TimestampFrequency)) : now;
            _lastSlot = slot;
            return time.GetElapsedTime(now, slot);
        }
    }

    /// <summary>Why this terminal cannot take a ping right now, or null when it can.</summary>
    private static InputOutcome? Refusal(ManagedProcess process) =>
        TerminalInputWriter.Precheck(process, InputPolicy.MailboxPing);

    private static Outcome OutcomeOf(InputOutcome o) => o.Reason switch
    {
        InputOutcome.NoTerminal or InputOutcome.NotAnAgent => Outcome.NotAnAgent,
        InputOutcome.NoPromptRules => Outcome.NoPromptRules,
        InputOutcome.Busy or InputOutcome.NoInputBox => Outcome.NotIdle,
        InputOutcome.DraftPresent => Outcome.DraftOpen,
        InputOutcome.NothingToWrite => Outcome.NothingOwed,
        _ => Outcome.Exited,
    };

    /// <summary>
    /// <c>[beagleterm] 2 unread messages from %9 claude, %4 lead (m1, m3): read them with message_read
    /// (or bctl msg recv)</c>. One line, no control characters, addresses and ids only.
    /// </summary>
    internal static string PingLine(IReadOnlyList<ProcessMailboxes.Message> unread)
    {
        var senders = unread.Select(m => SenderLabel(m.From)).Distinct().ToList();
        var who = string.Join(", ", senders.Take(MaxSendersNamed))
                  + (senders.Count > MaxSendersNamed ? $" and {senders.Count - MaxSendersNamed} more" : "");
        var ids = string.Join(", ", unread.Take(MaxIdsNamed).Select(m => m.Id))
                  + (unread.Count > MaxIdsNamed ? ", …" : "");
        var (noun, it) = unread.Count == 1 ? ("message", "it") : ("messages", "them");
        var line = $"[beagleterm] {unread.Count} unread {noun} from {who} ({ids}): read {it} with message_read (or bctl msg recv)";
        line = MessageRpcHandler.SanitizeTyped(line);
        return line.Length > MessageRpcHandler.MaxTypedChars ? line[..MessageRpcHandler.MaxTypedChars] : line;
    }

    private static readonly System.Text.RegularExpressions.Regex PingTitle = new(
        @"^\W*beagleterm\]\s*\d+\s+unread\s+messages?\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether <paramref name="title"/> is a <see cref="PingLine"/>: an agent CLI titles its terminal from the prompt it
    /// was given, and the ping is typed in as one, so the delivery notice became the terminal's name and stayed there
    /// long after the mail was read. A notice is never a name (<see cref="TerminalNaming.CleanTitle"/>); the mail mark
    /// is what says a terminal has mail, and it goes when the mail is read or acked.
    /// </summary>
    internal static bool IsPingTitle(string? title) => title is { Length: > 0 } t && PingTitle.IsMatch(t);

    private static string SenderLabel(ProcessMailboxes.Sender from)
    {
        var address = from.PaneId ?? from.ProcessId ?? (from.Address.StartsWith("client:", StringComparison.Ordinal) ? CliTool.Name : from.Address);
        var name = from.Name is { Length: > 0 } n && n != address ? " " + Short(n) : "";
        return address + name;
    }

    private static string Short(string name)
    {
        var clean = MessageRpcHandler.SanitizeTyped(name);
        return clean.Length > 40 ? clean[..40] + "…" : clean;
    }
}
