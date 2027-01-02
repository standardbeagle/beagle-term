using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The line that resumes an agent in its restarted shell, until it is typed: held while the shell is not proven to be at
/// its prompt. It ends one way only, typed or given up with a note, and once: the hold and the user's press both claim it.
/// </summary>
internal sealed class HeldShellResume(LedgerDecision decision, IReadOnlyList<string> argv)
{
    private const int Waiting = 0, Claimed = 1, Over = 2;
    private int _state;
    private int _started;

    public LedgerDecision Decision { get; } = decision;
    public IReadOnlyList<string> Argv { get; } = argv;
    public string Agent => Decision.Agent ?? "claude";
    /// <summary>An agent was started in the shell by hand meanwhile: only the user's press types the line now.</summary>
    public volatile bool ByHandOnly = decision.ResumeByHand;
    /// <summary>From now on only the user's press types it. A note closed while it would have been typed by itself comes back.</summary>
    public void LeaveToUser()
    {
        if (TypesByItself) NoteClosed = false;
        ByHandOnly = true;
    }
    /// <summary>Taken over from a record that may be older than the write: typing it again by itself could be the second time.</summary>
    public bool MayBeTyped { get; init; }
    /// <summary>The user closed the note: it is not put back, the line stays held.</summary>
    public volatile bool NoteClosed;

    public bool TypesByItself => !ByHandOnly && !MayBeTyped;
    /// <summary>A record made now must leave the line to the user: it may already be in the terminal.</summary>
    public bool NextByHand => !TypesByItself || Volatile.Read(ref _state) == Claimed;
    public bool IsOver => Volatile.Read(ref _state) == Over;
    /// <summary>Why it was given up, in words; null while held and once typed.</summary>
    public volatile string? GivenUpWhy;
    public bool TryStart() => Interlocked.Exchange(ref _started, 1) == 0;
    public bool TryClaim() => Interlocked.CompareExchange(ref _state, Claimed, Waiting) == Waiting;
    public void Release() => Interlocked.CompareExchange(ref _state, Waiting, Claimed);
    /// <summary>True for the one that ended it.</summary>
    public bool End() => Interlocked.Exchange(ref _state, Over) != Over;

    /// <summary>For the next daemon. Being typed right now: it may not type it by itself.</summary>
    public HandedShellResume? Hand() => Volatile.Read(ref _state) switch
    {
        Over => null,
        Claimed => Handed().LeftToUser(),
        _ => Handed(),
    };

    /// <summary>What it holds, whatever became of it.</summary>
    public HandedShellResume Handed() => new()
    {
        MayBeTyped = MayBeTyped, Then = Decision.Then,
        ProcessId = Decision.ProcessId, Agent = Decision.Agent, Continue = Decision.Continue, Why = Decision.Why, Cut = Decision.Cut,
        Action = Decision.Action, Cwd = Decision.Cwd, ByHandOnly = ByHandOnly, NoteClosed = NoteClosed, Argv = [.. Argv],
    };

    public static HeldShellResume? From(HandedShellResume? handed) => handed is not { Argv.Count: > 0 } h ? null
        : new(new LedgerDecision(h.ProcessId, Restart: true, h.Continue, h.Why, h.Cut, h.Action)
            { Agent = h.Agent, Cwd = h.Cwd, ShellResume = h.Argv, Then = h.Then }, h.Argv) { ByHandOnly = h.ByHandOnly, MayBeTyped = h.MayBeTyped, NoteClosed = h.NoteClosed };

    /// <summary>The hold a crashed daemon's record names: it may be typed already, so it is the user's.</summary>
    public static HeldShellResume? Recorded(LedgerDecision? decision) =>
        decision?.ShellResume is { Count: > 0 } argv ? new(decision, argv) { MayBeTyped = true } : From(decision?.Then?.LeftToUser());
}

internal sealed partial class ProcessRpcHandler
{
    /// <summary>How long a Claude typed into a restarted shell is given to come up at its prompt before the continuation.</summary>
    internal static readonly TimeSpan ShellAgentStartWait = TimeSpan.FromSeconds(60);
    /// <summary>What the wait for a restarted shell's prompt runs on.</summary>
    internal TimeProvider ShellResumeClock { get; set; } = TimeProvider.System;

    internal const string ShellResumeNoteId = AutoContinueNotePrefix + "resume";
    internal const string ShellResumeNowAction = "resume-now";

    /// <summary>
    /// Types <c>claude … --resume &lt;id&gt;</c> into the restarted shell once the shell is proven to be at its prompt
    /// (<see cref="ShellPromptProbe"/>), however long that takes, waits for that Claude to be up and idle, then arms the
    /// continuation as for any agent. While the line is held, a note on the terminal says why and offers it at one press.
    /// </summary>
    internal async Task ResumeAgentInShellAsync(ManagedProcess managed, HeldShellResume held)
    {
        if (!held.TryStart()) return;
        managed.HeldResume = held;
        try
        {
            if (await HoldUntilTypedAsync(managed, held).ConfigureAwait(false))
                await ContinueResumedAgentAsync(managed, held.Decision).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"autoContinue: {managed.Id}: resuming its {held.Agent} in the shell failed: {ex.GetType().Name}");
            GiveUpResume(managed, held, "Something went wrong while BeagleTerm waited for the shell.");
        }
    }

    /// <summary>The holds a live upgrade or a crash handed over. Only once this daemon serves: the donor may take its terminals back until then. A shell that has ended since is given up there, with its note.</summary>
    internal void StartHeldResumes()
    {
        foreach (var managed in _processIndex.Values)
        {
            // None handed over, but the record says one was held: the crash came before the hold reached the crash note.
            managed.HeldResume ??= managed.HasScreen ? HeldShellResume.Recorded(Ledger?.TakeHeld(managed.Id)) : null;
            if (managed.HeldResume is { IsOver: false } held) _ = ResumeAgentInShellAsync(managed, held);
        }
    }

    /// <summary>True when this wait typed the line; false when the user's press did, or it was given up.</summary>
    private async Task<bool> HoldUntilTypedAsync(ManagedProcess managed, HeldShellResume held)
    {
        var clock = ShellResumeClock;
        var start = clock.GetUtcNow();
        DateTimeOffset? promptSince = null;
        long promptKeys = 0;
        string? told = null;
        var notified = false;
        var postFrom = start + ShellAgentResume.ReadyWait;
        while (!held.IsOver)
        {
            var now = clock.GetUtcNow();
            if (!managed.IsFrozen) // a live upgrade is taking it over: its successor holds the line
            {
                if (!managed.IsRunning)
                {
                    GiveUpResume(managed, held, "The shell ended before the command could be typed.");
                    return false;
                }
                Ledger?.Hold(managed.Id, held, IsPlainShell(managed));
                var keys = managed.Draft.LineSeq; // before the look at the shell: a key after it is seen by the write
                var state = managed.ShellPrompt();
                string? refused = null;
                if (state != ShellPromptState.AtPrompt) promptSince = null;
                else if (promptSince is null || keys != promptKeys) (promptSince, promptKeys) = (now, keys);
                else if (now - promptSince >= ShellAgentResume.Quiet && held.TypesByItself && managed.Draft.Length == 0)
                {
                    var outcome = await TypeResumeAsync(managed, held, InputPolicy.ShellResume with { ShellKeys = keys }).ConfigureAwait(false);
                    if (outcome is { Written: true }) return true;
                    refused = outcome?.Reason;
                    promptSince = null;
                }
                if (state == ShellPromptState.Busy && RunsAnAgent(managed))
                {
                    if (ShellAgentResume.Runs(managed.Model.Pid ?? 0, managed.ProcessTable(), held.Argv))
                    {
                        EndTyped(managed, held);
                        return false;
                    }
                    if (!held.ByHandOnly) held.LeaveToUser();
                }
                if (now >= postFrom && WhyHeld(managed, held, state, refused) is { } why && why != told)
                {
                    if (PostHeldNote(managed, held, why, tell: !notified)) told = why;
                    else postFrom = now + NoteRetry;
                    notified = true;
                }
            }
            var waited = now - start;
            await Task.Delay(waited < ShellAgentResume.ReadyWait ? TimeSpan.FromMilliseconds(150)
                : waited < TimeSpan.FromMinutes(1) ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(1), clock).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>How long until a note the full note store refused is offered to it again.</summary>
    private static readonly TimeSpan NoteRetry = TimeSpan.FromSeconds(30);

    private static bool RunsAnAgent(ManagedProcess managed)
    {
        managed.CurrentActivity(DateTime.UtcNow); // looks again for the agent under the shell
        return managed.DetectedAgent is not null;
    }

    /// <summary>What a shell was started with; a test names another. What its own start-up files set is not in it.</summary>
    internal Func<int, IReadOnlyDictionary<string, string>> ShellEnvironment { get; set; } = ClaudeTerminalToChat.EnvironmentOf;

    /// <summary>Why the claude of the line must not start in this shell now (<see cref="ClaudeAccountMount"/>); null when it may.</summary>
    private string? WhyNotMounted(ManagedProcess managed, HeldShellResume held) =>
        ClaudeResumeArgv.IsClaude(held.Argv[0]) && managed.Model.Pid is { } pid and > 0 ? ClaudeAccountMount.WhyNot(ShellEnvironment(pid), held.Decision.Cwd) : null;

    /// <summary>
    /// The one place the line is typed, through the one input writer: its guards read the shell's prompt again right before
    /// the write. Null when the other of the hold and the press is typing it.
    /// </summary>
    private async Task<InputOutcome?> TypeResumeAsync(ManagedProcess managed, HeldShellResume held, InputPolicy policy)
    {
        if (WhyNotMounted(managed, held) is not null) return InputOutcome.Refused(InputOutcome.Held);
        if (!held.TryClaim()) return null;
        if (managed.IsFrozen) // claimed first, then looked: the handover sees the claim or this sees the freeze
        {
            held.Release();
            return null;
        }
        var line = ShellAgentResume.CommandLine(held.Argv, managed.Model.Command);
        InputOutcome outcome;
        try
        {
            Ledger?.Typing(managed.Id, held.Argv, byHand: true);
            outcome = await Input.WriteAsync(managed, InputPayload.Line(line, submit: true), policy, caller: null, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            held.LeaveToUser(); // still claimed: nobody types it before the caller gives it up
            throw;
        }
        if (!outcome.Written)
        {
            // Part of it may be in the terminal: never typed a second time, so the claim is kept until it is given up.
            if (outcome.Reason is InputOutcome.DeliveryUncertain or InputOutcome.Failed)
            {
                held.LeaveToUser();
                GiveUpResume(managed, held, "Typing the command failed part of the way.");
            }
            else
            {
                // Before the release: a press that claims the line next marks it by hand, and this must not undo that.
                Ledger?.Typing(managed.Id, held.Argv, byHand: !held.TypesByItself);
                held.Release();
            }
            return outcome;
        }
        EndTyped(managed, held);
        return outcome;
    }

    private static bool IsPlainShell(ManagedProcess managed) => PlainShell.Is(managed.Model.Command, managed.Model.Args);

    private void EndTyped(ManagedProcess managed, HeldShellResume held)
    {
        held.End();
        Ledger?.Typing(managed.Id, held.Argv, byHand: false);
        _autoContinueNotes?.Remove(managed.Id, ShellResumeNoteId, "resumed");
        ServerLog.Log($"autoContinue: {managed.Id} (restart of {held.Decision.ProcessId}): resumed its {held.Agent} in the shell");
        var next = HeldShellResume.From(held.Decision.Then?.Waiting());
        managed.HeldResume = next;
        if (next is null) Ledger?.Release(managed.Id);
        else
        {
            Ledger?.Hold(managed.Id, next, IsPlainShell(managed), replace: true);
            _ = ResumeAgentInShellAsync(managed, next);
        }
    }

    private async Task ContinueResumedAgentAsync(ManagedProcess managed, LedgerDecision decision)
    {
        if (!decision.Continue)
        {
            ServerLog.Log($"autoContinue: {managed.Id} (restart of {decision.ProcessId}) not armed: {decision.Why}");
            return;
        }
        var deadline = DateTime.UtcNow + ShellAgentStartWait;
        while (DateTime.UtcNow < deadline)
        {
            if (!managed.IsRunning) return;
            var verdict = managed.CurrentActivity(DateTime.UtcNow);
            if (managed.DetectedAgent == (decision.Agent ?? "claude") && verdict is { State: ActivityClassifier.Idle, Generic: false }) break;
            await Task.Delay(500).ConfigureAwait(false);
        }
        ArmFromLedger(managed, decision);
    }

    /// <summary>The note's "Resume now".</summary>
    private async Task ResumeNowAsync(ManagedProcess managed, HeldShellResume held)
    {
        try
        {
            var outcome = await TypeResumeAsync(managed, held, InputPolicy.ShellResumeNow).ConfigureAwait(false);
            if (outcome is { Written: true }) await ContinueResumedAgentAsync(managed, held.Decision).ConfigureAwait(false);
            else if (outcome is not null && !held.IsOver)
                PostHeldNote(managed, held, "Not typed just now. " + (WhyHeld(managed, held, managed.ShellPrompt(), outcome.Reason) ?? "Try again."), tell: false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"autoContinue: {managed.Id}: resuming its {held.Agent} at the user's press failed: {ex.GetType().Name}");
            GiveUpResume(managed, held, "Typing the command failed.");
        }
    }

    /// <summary>
    /// The end of a line that was never typed: the note keeps the command, and the ledger the record, so a restart of the
    /// lost terminal can still resume it.
    /// </summary>
    private void GiveUpResume(ManagedProcess managed, HeldShellResume held, string why)
    {
        held.GivenUpWhy = why;
        if (!held.End())
        {
            held.GivenUpWhy = null; // it was typed after all
            return;
        }
        managed.HeldResume = null;
        ServerLog.Log($"autoContinue: {managed.Id} (restart of {held.Decision.ProcessId}): its {held.Agent} was not resumed: {why}");
        // This daemon is going, and its successor has the record already: nothing is lost, nothing to tell.
        if (Ledger?.PutBack(held.Decision, held.Argv, managed.Id, held.NextByHand) == false) return;
        var posted = PostResumeNote(managed, held, why, press: false);
        // Refused by a full note store, there is no later try: the notification is where the command is then.
        if (posted) Notify(managed.Id, NotResumed(held), why, "resume-held");
        else Notify(managed.Id, NotResumed(held), $"{why} To resume it: {string.Join(" ; ", CommandsOf(managed, held))}", "resume-held",
            eventBody: ShortLinesOf(held) is { Count: > 0 } lines ? $"{why} To resume it: {string.Join(" ; ", lines)}" : why);
    }

    /// <summary>False when the note store took no more: the reason is not told yet.</summary>
    private bool PostHeldNote(ManagedProcess managed, HeldShellResume held, string why, bool tell)
    {
        if (held.NoteClosed) return true;
        ServerLog.Log($"autoContinue: {managed.Id} (restart of {held.Decision.ProcessId}): the line that resumes its {held.Agent} is held: {why}");
        var posted = PostResumeNote(managed, held, why, press: true);
        if (held.IsOver) // while this was written
        {
            if (held.GivenUpWhy is { } gone) PostResumeNote(managed, held, gone, press: false);
            else _autoContinueNotes?.Remove(managed.Id, ShellResumeNoteId, "resumed");
        }
        else if (tell) Notify(managed.Id, NotResumed(held), why, "resume-held");
        return posted;
    }

    /// <summary>In words, and never anything the terminal shows: its line may be a question, with what was typed at it.</summary>
    private string? WhyHeld(ManagedProcess managed, HeldShellResume held, ShellPromptState state, string? refused) =>
        WhyNotMounted(managed, held) is { } account ? $"{account} The command waits until then."
        : state == ShellPromptState.Question ? "The shell looks like it is asking something. Answer it in the terminal; the command waits until the shell is at its prompt. If this is its prompt, copy the command there."
        : !held.TypesByItself ? "An agent was started here meanwhile, or the command was already typed once. If you still want it, press Resume now at the shell's prompt."
        : state == ShellPromptState.Busy ? "The shell is still busy with something else. The command is typed once it is at its prompt."
        : managed.Draft.Length > 0 || refused == InputOutcome.DraftPresent
            ? "There may be unsent text in this terminal. Press Enter there, or clear the text, and the command is typed."
        : state == ShellPromptState.Unproven ? "BeagleTerm can't tell whether this shell is at its prompt. If it is, and nothing is typed there, press Resume now."
        : refused is not null ? "The terminal did not take the command yet." : null;

    private static string NotResumed(HeldShellResume held) => (held.Agent == "agy" ? "Antigravity" : "Claude") + " was not resumed";

    private static List<string> ShortLinesOf(HeldShellResume held)
    {
        var lines = new List<string>();
        for (var h = held.Handed(); h is not null; h = h.Then)
            if (ShellAgentResume.ShortLine(h.Argv) is { } line) lines.Add(line);
        return lines;
    }

    private static IEnumerable<string> CommandsOf(ManagedProcess managed, HeldShellResume held)
    {
        for (var h = held.Handed(); h is not null; h = h.Then)
            yield return TerminalInputWriter.OneLine(ShellAgentResume.CommandLine(h.Argv, managed.Model.Command));
    }

    private bool PostResumeNote(ManagedProcess managed, HeldShellResume held, string why, bool press)
    {
        // With the press, the note is about the one line it types; the last note names every conversation that was waiting.
        var lines = press ? CommandsOf(managed, held).Take(1).ToList() : CommandsOf(managed, held).ToList();
        var fence = new string('`', Math.Max(3, 1 + Regex.Matches(string.Join('\n', lines), "`+").Select(m => m.Length).DefaultIfEmpty(0).Max()));
        var markdown = $"{why}\n\nThe command that resumes it:\n\n{fence}\n{lines[0]}\n{fence}";
        if (lines.Count > 1) markdown += $"\n\nAlso waiting for this shell:\n\n{fence}\n{string.Join('\n', lines.Skip(1))}\n{fence}";
        return PutAutoContinueNote(ShellResumeNoteId, managed.Id, NotResumed(held), markdown,
            press ? [new SurfaceAction(ShellResumeNowAction, "Resume now", null, new SurfaceEffect("event", null, null), null)] : []);
    }

    /// <summary>The user's answer to the note: the press types the line, closing it only closes it.</summary>
    private bool AnswerResumeNote(SurfaceStore store, string processId, string? actionId)
    {
        var held = _processIndex.TryGetValue(processId, out var managed) ? managed.HeldResume : null;
        if (actionId is null)
        {
            if (held is not null) held.NoteClosed = true;
            store.Remove(processId, ShellResumeNoteId, "dismissed");
            return true;
        }
        if (actionId != ShellResumeNowAction || managed is null || held is null) return false;
        _ = ResumeNowAsync(managed, held);
        return true;
    }
}
