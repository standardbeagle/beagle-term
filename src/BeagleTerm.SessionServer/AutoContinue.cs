using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>What an auto-continue request carries: the line to type, and the cut it continues across.</summary>
/// <param name="Text">The line (one line, control characters removed, at most <see cref="AutoContinue.MaxTextChars"/>).</param>
/// <param name="Cut">
/// The cut's id: the dead daemon's instance id (or a reconnect epoch). Once per (conversation, cut).
/// </param>
internal sealed record AutoContinueRequest(string Text, string Cut);

/// <summary>
/// What was known about the turn at the cut, gathered at spawn time, before the resumed program can write:
/// the turn state, and the conversation it belongs to — Claude Code's session id when known, else the command
/// line and directory — which is what "once per cut" is keyed on (a resume is a new process id every time).
/// </summary>
internal sealed record CutEvidence(TurnAtCut Turn, string ConversationKey, string Source);

/// <summary>
/// The terminal side of auto-continue, as the coordinator sees it. <see cref="ManagedProcessTarget"/> is the
/// real one; tests drive a fake.
/// </summary>
internal interface IAutoContinueTarget
{
    string Id { get; }
    /// <summary>Still running (not exited, still the indexed process).</summary>
    bool IsLive { get; }
    /// <summary>The activity verdict now (null once exited).</summary>
    ActivityClassifier.Verdict? Activity(DateTime utcNow);
    /// <summary>The agent CLI is one the classifier has prompt rules for (an idle of its is the screen's word).</summary>
    bool HasPromptRules { get; }
    DateTime? LastOutputAt { get; }
    /// <summary><see cref="UserDraft.UserInputSeq"/>.</summary>
    long UserInputSeq { get; }
    /// <summary><see cref="UserDraft.OtherInputSeq"/>.</summary>
    long OtherInputSeq { get; }
    /// <summary>The user's unsent text, in characters.</summary>
    int DraftLength { get; }
    /// <summary>Completes at the next change of activity or draft.</summary>
    Task NextChange();
    /// <summary>Types the line under <see cref="InputPolicy.AutoContinue"/>.</summary>
    Task<InputOutcome> WriteAsync(string line, CancellationToken ct);
}

/// <summary>
/// Auto-continue (docs: web-client design, "Auto-continue"): an agent whose turn was cut by a daemon restart
/// or a server replace is resumed by the window, and the daemon types <c>continue</c> into it once it is back
/// at its prompt, so the work it was doing goes on instead of waiting for the user to notice.
///
/// <para>The guardrails, all here:</para>
/// <list type="bullet">
/// <item><b>Once per cut</b>: armed per (conversation, cut id); a fired or settled pair never fires again
/// (in memory: the cut id is the dead daemon's, so a later daemon only ever sees a new cut).</item>
/// <item><b>Only an open turn</b>, or one that ended on an API error (<see cref="TurnAtCut.Open"/>,
/// <see cref="TurnAtCut.EndedError"/>). Ended, interrupted by the user and unknown never send.</item>
/// <item><b>Disarmed by anyone's input</b>: a key of the user's (<see cref="UserDraft.UserInputSeq"/>; a
/// terminal reply is not one), or any write by anyone else (<see cref="UserDraft.OtherInputSeq"/>).</item>
/// <item><b>Disarmed by the agent itself</b>: needs-input (a trust prompt, a question — never answered by an Enter
/// of ours), or its busy marker AFTER it was seen at its prompt (it went back to work on its own). A busy marker
/// before that is the agent coming up — a resumed Claude draws "esc to interrupt" while it loads the conversation
/// and runs its start-up hooks — and is waited through: standing down on it is what left a resumed agent idle at
/// its prompt with nothing typed (the 2026-12-07 replace: armed, then "AgentWorking" 1.5s later, never fired).</item>
/// <item><b>Settled idle</b>, read from the terminal's LIVE state, never from the conversation's last turn (which a
/// cut leaves open by definition): the agent's own lifecycle hook saying it is at its prompt (<see cref="AgentLifecycle"/>
/// — <c>Stop</c>, or <c>SessionStart</c> for a resume) held for <see cref="Settle"/>; or, from an agent that reports no
/// lifecycle, an idle verdict from an agent with prompt rules, quiet past
/// <see cref="ActivityClassifier.QuietBeforeIdle"/> plus <see cref="Settle"/>; up to <see cref="ArmWait"/>, after
/// which it gives up and logs what the screen last said.</item>
/// <item><b>A pending draft skips</b>; <b>turned off</b> for the conversation by the note's action.</item>
/// <item><b>Daemon-wide cap</b>: <see cref="CapCount"/> per <see cref="CapWindow"/>.</item>
/// </list>
/// <para>
/// What happened is told by <see cref="Reported"/> (the daemon's pinned note on the terminal and
/// <c>process.notify {reason:"auto-continued"}</c>), including a line that was typed but not submitted.
/// The typed text is the user's setting, never terminal content; nothing of the terminal is logged.
/// </para>
/// </summary>
internal sealed class AutoContinue
{
    /// <summary><c>off</c> (or 0/false/no) switches auto-continue off for the whole daemon.</summary>
    internal const string EnvVar = "BEAGLE_AUTO_CONTINUE";
    internal const int MaxTextChars = 200;
    internal const int MaxCutChars = 128;
    internal const int CapCount = 20;
    internal static readonly TimeSpan CapWindow = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ArmWait = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan Recheck = TimeSpan.FromSeconds(1);
    /// <summary>Most (conversation, cut) pairs and turned-off conversations remembered; the oldest go first.</summary>
    internal const int MaxRemembered = 1024;

    /// <summary>How an armed request ended.</summary>
    internal enum Outcome
    {
        Fired, NotSubmitted, Off, TurnedOff, AlreadyDone, AlreadyArmed, TurnNotOpen, UserInterrupted, UnknownTurn,
        UserTyped, OtherInput, AgentWorking, NeedsInput, DraftPresent, TimedOut, Exited, RateLimited, WriteRefused,
    }

    internal sealed record Report(string ProcessId, string ConversationKey, string Cut, string Text, Outcome Outcome,
        InputOutcome? Written);

    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Queue<DateTimeOffset> _fires = new();
    private readonly LinkedList<string> _doneOrder = new();
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _offOrder = new();
    private readonly HashSet<string> _off = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Armed> _armed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _conversationOf = new(StringComparer.Ordinal);

    private sealed record Armed(string ConversationKey, CancellationTokenSource Stop, Task<Outcome> Run);

    public AutoContinue(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Daemon-wide switch, from <see cref="EnvVar"/>. Test seam.</summary>
    internal bool Enabled { get; set; } = MailboxPing.IsEnabled(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>Told how every armed request ended that was worth telling (fired, not submitted). Never throws out.</summary>
    internal Action<Report>? Reported { get; set; }

    /// <summary>Parses the spawn's <c>autoContinue {text, cut}</c>; null when absent or malformed.</summary>
    internal static AutoContinueRequest? Parse(System.Text.Json.JsonElement? el)
    {
        if (el is not { ValueKind: System.Text.Json.JsonValueKind.Object } o) return null;
        var text = o.TryGetProperty("text", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;
        var cut = o.TryGetProperty("cut", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() : null;
        if (text is null || cut is null) return null;
        text = TerminalInputWriter.OneLine(text).Trim();
        if (text.Length == 0 || cut.Length is 0 or > MaxCutChars || cut.Any(char.IsControl)) return null;
        return new AutoContinueRequest(text.Length > MaxTextChars ? text[..MaxTextChars] : text, cut);
    }

    /// <summary>
    /// What the conversation a <paramref name="command"/> line resumes was doing at the cut. Read BEFORE the spawn
    /// (<paramref name="spawnUtc"/>): the resumed program may write its own entries, or a new file, once it runs.
    /// </summary>
    internal static CutEvidence Evidence(string projectsRoot, string command, IReadOnlyList<string>? args, string? cwd, DateTime spawnUtc)
    {
        var argv = new List<string> { command };
        if (args is not null) argv.AddRange(args);
        var fallbackKey = "argv:" + (cwd ?? "") + "\u001f" + string.Join('\u001f', argv);
        if (ClaudeTurnTail.FromArgv(argv) is not { } session) return new CutEvidence(TurnAtCut.Unknown, fallbackKey, "unsupported");
        var turn = ClaudeTurnTail.Read(projectsRoot, session, cwd, spawnUtc, out var sessionId);
        return new CutEvidence(turn, sessionId is null ? fallbackKey : "claude:" + sessionId.ToLowerInvariant(), "claude-jsonl");
    }

    /// <summary>Arms auto-continue for <paramref name="target"/>. The result settles when it fires or stands down.</summary>
    internal Task<Outcome> Arm(IAutoContinueTarget target, AutoContinueRequest request, CutEvidence evidence)
    {
        var key = DoneKey(evidence.ConversationKey, request.Cut);
        Outcome? refused = null;
        lock (_lock)
        {
            if (!Enabled) refused = Outcome.Off;
            else if (_off.Contains(evidence.ConversationKey)) refused = Outcome.TurnedOff;
            else if (_done.Contains(key)) refused = Outcome.AlreadyDone;
            else if (_armed.ContainsKey(target.Id)) refused = Outcome.AlreadyArmed;
            else refused = evidence.Turn switch
            {
                TurnAtCut.Open or TurnAtCut.EndedError => null,
                TurnAtCut.Ended => Outcome.TurnNotOpen,
                TurnAtCut.UserInterrupted => Outcome.UserInterrupted,
                _ => Outcome.UnknownTurn,
            };
            if (refused is null && evidence.Turn != TurnAtCut.Unknown)
                Remember(_done, _doneOrder, key); // armed counts: a second resume of the same cut never arms again
        }
        if (refused is { } r)
        {
            ServerLog.Log($"autoContinue: {target.Id} not armed: {r} ({evidence.Source}, turn={evidence.Turn})");
            return Task.FromResult(r);
        }

        // Taken here, not on the loop's thread: the window and the input it compares against start at the arm. Read when
        // the thread pool got round to the loop, a minute of the window could pass first, and so could a keystroke the
        // user typed meanwhile — which then counted as the baseline, and "continue" was typed over them.
        var armed = new ArmedAt(_time.GetUtcNow() + ArmWait, target.UserInputSeq, target.OtherInputSeq);
        var stop = new CancellationTokenSource();
        var tcs = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _armed[target.Id] = new Armed(evidence.ConversationKey, stop, tcs.Task);
        _conversationOf[target.Id] = evidence.ConversationKey;
        ServerLog.Log($"autoContinue: {target.Id} armed (turn={evidence.Turn})");
        _ = Task.Run(async () =>
        {
            Outcome outcome;
            InputOutcome? written = null;
            try { (outcome, written) = await RunAsync(target, request, armed, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { outcome = Outcome.TurnedOff; }
            catch (Exception ex)
            {
                ServerLog.Log($"autoContinue: {target.Id} failed: {ex.GetType().Name}");
                outcome = Outcome.WriteRefused;
            }
            _armed.TryRemove(target.Id, out _);
            stop.Dispose();
            ServerLog.Log($"autoContinue: {target.Id} {outcome}");
            if (outcome is Outcome.Fired or Outcome.NotSubmitted)
            {
                try { Reported?.Invoke(new Report(target.Id, evidence.ConversationKey, request.Cut, request.Text, outcome, written)); }
                catch (Exception ex) { ServerLog.Log($"autoContinue: report failed: {ex.GetType().Name}"); }
            }
            tcs.TrySetResult(outcome);
        });
        return tcs.Task;
    }

    /// <summary>What an arm compares against, as it was at the arm: when it gives up, and the input counters.</summary>
    private readonly record struct ArmedAt(DateTimeOffset Deadline, long UserSeq, long OtherSeq);

    private async Task<(Outcome, InputOutcome?)> RunAsync(IAutoContinueTarget target, AutoContinueRequest request,
        ArmedAt armed, CancellationToken ct)
    {
        var (deadline, userSeq, otherSeq) = armed;
        // Seen at its prompt (idle, quiet past QuietBeforeIdle): from then on its busy marker is a turn of its own.
        var seenAtPrompt = false;
        var last = "no verdict";
        Outcome? Typed() => target.UserInputSeq != userSeq ? Outcome.UserTyped
            : target.OtherInputSeq != otherSeq ? Outcome.OtherInput : null;
        while (true)
        {
            var changed = target.NextChange();
            if (!target.IsLive) return (Outcome.Exited, null);
            if (Typed() is { } typed) return (typed, null);
            var now = _time.GetUtcNow();
            if (target.Activity(now.UtcDateTime) is not { } verdict) return (Outcome.Exited, null);
            if (verdict.State == ActivityClassifier.NeedsInput) return (Outcome.NeedsInput, null);
            var quiet = target.LastOutputAt is { } lastOutput ? now.UtcDateTime - lastOutput : TimeSpan.MaxValue;
            var idle = verdict is { State: ActivityClassifier.Idle, Generic: false } && target.HasPromptRules;
            // The agent's own word says it is at its prompt — a lifecycle hook (Stop, or SessionStart for a resume) or
            // its program status (agy's OSC 7501 idle): that is the word to act on, settled from the report — a
            // repainting footer is never quiet, and need not be. agy has no prompt rules, so without this an agy cut
            // off by a restart was never continued (it gave up after ArmWait: "no prompt rules for this agent").
            if (verdict is { State: ActivityClassifier.Idle, ReportedAt: { } reportedAt, Source: { } source }
                && ActivityClassifier.IsOwnWord(verdict))
            {
                last = $"idle by {source}, settling";
                if (now.UtcDateTime - reportedAt >= Settle)
                {
                    if (await FireAsync(target, request, ct).ConfigureAwait(false) is { Item2: not { Reason: InputOutcome.NoInputBox } } fired) return fired;
                    last = "no input box on its screen";
                }
                seenAtPrompt = true;
            }
            else if (verdict.Busy)
            {
                if (seenAtPrompt) return (Outcome.AgentWorking, null);
                last = "busy (still coming up)";
            }
            else if (idle && quiet >= ActivityClassifier.QuietBeforeIdle + Settle)
            {
                // Idle by its silence, and something other than its input box is on the screen: waited out like the rest.
                if (await FireAsync(target, request, ct).ConfigureAwait(false) is { Item2: not { Reason: InputOutcome.NoInputBox } } fired) return fired;
                seenAtPrompt = true;
                last = "no input box on its screen";
            }
            else
            {
                if (idle && quiet >= ActivityClassifier.QuietBeforeIdle) seenAtPrompt = true;
                last = !target.HasPromptRules ? "no prompt rules for this agent"
                    : verdict.Generic ? "generic prompt"
                    : $"{verdict.State}, quiet {(quiet == TimeSpan.MaxValue ? "never wrote" : $"{quiet.TotalSeconds:0.#}s")}";
            }
            if (now >= deadline)
            {
                // Typed after the look above and before the clock was read: that ended it, not the time.
                if (Typed() is { } late) return (late, null);
                ServerLog.Log($"autoContinue: {target.Id} gave up after {ArmWait.TotalMinutes:0.#} min: never settled at its prompt (last: {last})");
                return (Outcome.TimedOut, null);
            }

            var left = deadline - now;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(left < Recheck ? left : Recheck, _time, linked.Token);
            await Task.WhenAny(changed, delay).ConfigureAwait(false);
            linked.Cancel();
            ct.ThrowIfCancellationRequested();
        }
    }

    private async Task<(Outcome, InputOutcome?)> FireAsync(IAutoContinueTarget target, AutoContinueRequest request, CancellationToken ct)
    {
        if (target.DraftLength > 0) return (Outcome.DraftPresent, null);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            while (_fires.Count > 0 && now - _fires.Peek() >= CapWindow) _fires.Dequeue();
            if (_fires.Count >= CapCount) return (Outcome.RateLimited, null);
            _fires.Enqueue(now);
        }
        var outcome = await target.WriteAsync(request.Text, ct).ConfigureAwait(false);
        if (outcome.Reason == InputOutcome.NoInputBox)
        {
            // Nothing was typed and it is tried again: that is none of the lines the cap counts.
            lock (_lock)
            {
                var others = _fires.ToList();
                others.Remove(now);
                _fires.Clear();
                foreach (var at in others) _fires.Enqueue(at);
            }
        }
        if (!outcome.Written) return (Outcome.WriteRefused, outcome);
        return (outcome.Submitted == false ? Outcome.NotSubmitted : Outcome.Fired, outcome);
    }

    /// <summary>
    /// The user turned auto-continue off for the agent in <paramref name="processId"/> (the note's action): an armed
    /// request stands down, and the conversation is not armed again by this daemon. False when nothing is known of it.
    /// </summary>
    internal bool TurnOff(string processId)
    {
        if (!_conversationOf.TryGetValue(processId, out var conversation)) return false;
        lock (_lock) Remember(_off, _offOrder, conversation);
        if (_armed.TryGetValue(processId, out var armed))
            try { armed.Stop.Cancel(); } catch (ObjectDisposedException) { }
        ServerLog.Log($"autoContinue: turned off for {processId}");
        return true;
    }

    /// <summary>A process left the index: its armed request stands down, and its conversation link is forgotten.</summary>
    internal void Forget(string processId)
    {
        if (_armed.TryGetValue(processId, out var armed))
            try { armed.Stop.Cancel(); } catch (ObjectDisposedException) { }
        _conversationOf.TryRemove(processId, out _);
    }

    /// <summary>Whether a request is armed for <paramref name="processId"/>. Test seam.</summary>
    internal bool IsArmed(string processId) => _armed.ContainsKey(processId);

    private static string DoneKey(string conversation, string cut) => conversation + "\u001e" + cut;

    private static void Remember(HashSet<string> set, LinkedList<string> order, string key)
    {
        if (!set.Add(key)) return;
        order.AddLast(key);
        while (order.Count > MaxRemembered)
        {
            set.Remove(order.First!.Value);
            order.RemoveFirst();
        }
    }
}

/// <summary>A live <see cref="ManagedProcess"/> as an auto-continue target, typed into through the input writer.</summary>
internal sealed class ManagedProcessTarget(ProcessRpcHandler processes, ManagedProcess process) : IAutoContinueTarget
{
    public string Id => process.Id;
    public bool IsLive => processes.TryGetLiveProcess(process.Id, out var live) && ReferenceEquals(live, process);
    public ActivityClassifier.Verdict? Activity(DateTime utcNow) => process.CurrentActivity(utcNow);
    public bool HasPromptRules => ActivityClassifier.HasPromptRules(process.DetectedAgent);
    public DateTime? LastOutputAt => process.LastOutputAt;
    public long UserInputSeq => process.Draft.UserInputSeq;
    public long OtherInputSeq => process.Draft.OtherInputSeq;
    public int DraftLength => process.Draft.Length;
    public Task NextChange() => Task.WhenAny(process.NextActivityChange(), process.Draft.NextChange());
    public Task<InputOutcome> WriteAsync(string line, CancellationToken ct) =>
        processes.Input.WriteAsync(process, InputPayload.Line(line, submit: true, AutoContinue.MaxTextChars),
            InputPolicy.AutoContinue, caller: null, ct);
}
