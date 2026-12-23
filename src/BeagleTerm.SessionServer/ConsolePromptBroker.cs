using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.PowerShell.Prompts;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The prompts of commands running in console blocks: <c>Read-Host</c>, <c>Get-Credential</c>, <c>-Confirm</c>, a
/// missing mandatory parameter (<see cref="BeagleHostUserInterface"/>).
///
/// <para>
/// <b>The wire.</b> A prompt opens with an <c>sm.promptOpened</c> notification to the manager's client
/// (<c>{ sessionId, executionId, prompt }</c> — what is asked, never an answer), and closes with
/// <c>sm.promptClosed</c> (<c>{ sessionId, executionId, promptId, outcome, display }</c>). The window answers with the
/// request <c>sm.promptAnswer { sessionId, promptId, values | choices | cancel }</c>, which is unordered
/// (<see cref="DispatchOrdering"/>): the command it answers holds its manager's chain while it waits. A window that
/// reloaded asks <c>sm.prompts { sessionId }</c> for the ones still open.
/// </para>
/// <para>
/// <b>Who may answer.</b> Only the client the manager's commands run for (its owner: the window's bridge), and only a
/// command that client ran from a console block, which said so on <c>sm.exec</c> (<c>prompts: true</c>). Everything
/// else — <c>ps.execute</c> (MCP <c>powershell_exec</c>, <c>bctl exec</c>), an older window that does not draw
/// prompts, a runspace host — has no answerer, and its prompts fail at once with
/// <see cref="BeagleHostUserInterface.NoAnswererMessage"/> instead of hanging a caller that cannot answer.
/// </para>
/// <para>
/// <b>Deadlines.</b> A prompt waits for a person, so it has a person's budget (<see cref="AnswerBudget"/>, ten minutes
/// by default, <c>BEAGLE_CONSOLE_PROMPT_TIMEOUT</c> seconds), not a request's. It survives the window going away: it
/// stays open, and a reattached window is shown it again. Silence for the whole budget stops the command, as a cancel
/// does, saying why.
/// </para>
/// <para>
/// <b>Secrets.</b> A masked field's value is in this process only as long as it takes to hand it to the host, which
/// makes it a <c>SecureString</c>. It is never logged, never sent back, and never recorded: the console timeline (and
/// so a recovered transcript) and <c>sm.promptClosed</c> say <c>[hidden input]</c>.
/// </para>
/// </summary>
internal sealed class ConsolePromptBroker
{
    internal const string TimeoutEnvVar = "BEAGLE_CONSOLE_PROMPT_TIMEOUT";
    internal static readonly TimeSpan DefaultAnswerBudget = TimeSpan.FromMinutes(10);
    /// <summary>Open prompts across the daemon. One per running command at most (the pipeline blocks on it).</summary>
    internal const int MaxOpen = 256;
    /// <summary>One answered value. Generous for a pasted key or certificate; a bound, not a format.</summary>
    internal const int MaxValueChars = 64 * 1024;
    internal const string HiddenInput = "[hidden input]";
    internal const string CancelledMessage = "Cancelled by user at the prompt.";

    internal static string TimedOutMessage(TimeSpan budget) =>
        $"Nobody answered the prompt within {Describe(budget)}; the command was stopped.";

    /// <summary>How a prompt ended (<c>sm.promptClosed</c>'s <c>outcome</c>).</summary>
    internal enum Outcome { Answered, Cancelled, TimedOut, Stopped }

    internal sealed class OpenPrompt(string promptId, string sessionId, string executionId, ConsolePromptRequest request,
        DateTime openedAt, DateTime expiresAt)
    {
        public string PromptId { get; } = promptId;
        public string SessionId { get; } = sessionId;
        public string ExecutionId { get; } = executionId;
        public ConsolePromptRequest Request { get; } = request;
        public DateTime OpenedAt { get; } = openedAt;
        public DateTime ExpiresAt { get; } = expiresAt;
        private Outcome? _ending;
        /// <summary>How it ended; null while it can still be answered. Read under <c>lock</c> on this prompt.</summary>
        public Outcome? Ending => _ending;

        /// <summary>
        /// Ends the prompt as <paramref name="outcome"/> unless it has already ended, and returns how it ended. The
        /// answer, the timeout and a stop race for this, and only the first decides: what the answerer is told, what
        /// is recorded and what the command gets all follow it.
        /// </summary>
        public Outcome End(Outcome outcome)
        {
            lock (this) return _ending ??= outcome;
        }

        /// <summary>The answer, or null for a cancel. Set once, by the answer that ended the prompt.</summary>
        public TaskCompletionSource<ConsolePromptAnswer?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The client the answer (or cancel) came from (<see cref="ClientKinds"/>), set with it.</summary>
        public string? AnsweredOn { get; set; }
    }

    /// <summary>What one execution's prompts report through: all of it the execution's own reporting.</summary>
    internal sealed record Reporter(
        Func<string, Task> Notify,
        Action<string> RecordTranscript,
        Action<string> StopExecution);

    private readonly ConcurrentDictionary<string, OpenPrompt> _open = new(StringComparer.Ordinal);
    private TimeProvider _time;

    /// <summary>Puts prompts opened from now on under the test's clock.</summary>
    internal void UseClockForTest(TimeProvider time) => _time = time;

    public ConsolePromptBroker(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        AnswerBudget = int.TryParse(Environment.GetEnvironmentVariable(TimeoutEnvVar), out var s) && s > 0
            ? TimeSpan.FromSeconds(s)
            : DefaultAnswerBudget;
    }

    /// <summary>How long a person has to answer. Tests shorten it.</summary>
    public TimeSpan AnswerBudget { get; set; }

    /// <summary>
    /// How long a prompt waits before it is also said as a host notice (<see cref="Waiting"/>): one answered at the desk
    /// right away is never posted anywhere.
    /// </summary>
    public TimeSpan NoticeAfter { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A prompt has waited <see cref="NoticeAfter"/> (its id, what it asks). The daemon posts a host notice.</summary>
    public Action<string, string>? Waiting { get; set; }

    /// <summary>
    /// A prompt that was said by <see cref="Waiting"/> closed: its id, how it ended, and the client it was answered on
    /// (<see cref="ClientKinds"/>; null when nobody answered it through a client).
    /// </summary>
    public Action<string, Outcome, string?>? Closed { get; set; }

    /// <summary>How many ended prompts are remembered, so a second answer hears where the first came from.</summary>
    internal const int MaxEnded = 256;

    /// <summary>How a prompt ended and the client it was answered on, kept for <see cref="MaxEnded"/> prompts.</summary>
    internal sealed record Ending(Outcome Outcome, string? On, DateTime At);

    private readonly ConcurrentDictionary<string, Ending> _ended = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _endedOrder = new();

    /// <summary>
    /// How <paramref name="promptId"/> ended, from the moment that is decided and while it is remembered; null when it can
    /// still be answered or is unknown.
    /// </summary>
    public Ending? Ended(string promptId)
    {
        if (_ended.TryGetValue(promptId, out var ended)) return ended;
        if (_open.TryGetValue(promptId, out var open))
        {
            // Decided, and not recorded yet.
            lock (open) return open.Ending is { } outcome ? EndingOf(open, outcome) : null;
        }
        // It may have been recorded and left the open set between the two looks above.
        return _ended.TryGetValue(promptId, out ended) ? ended : null;
    }

    private Ending EndingOf(OpenPrompt open, Outcome outcome) =>
        new(outcome, outcome is Outcome.Answered or Outcome.Cancelled ? open.AnsweredOn : null, _time.GetUtcNow().UtcDateTime);

    private void RememberEnded(string promptId, Ending ending)
    {
        if (!_ended.TryAdd(promptId, ending)) return;
        _endedOrder.Enqueue(promptId);
        while (_endedOrder.Count > MaxEnded && _endedOrder.TryDequeue(out var old)) _ended.TryRemove(old, out _);
    }

    /// <summary>
    /// Whether an answer to it carries a secret: a credential, or any masked field. From a remote window (the phone,
    /// through the web host) such an answer is taken only with the web host's word that the device's user verified
    /// for it (<c>approvedBy</c>, a fresh WebAuthn assertion).
    /// </summary>
    internal static bool Sensitive(ConsolePromptRequest request) =>
        request.Kind == ConsolePromptKind.Credential || request.Fields.Any(f => f.Secure);

    /// <summary>The one line a notice names a prompt by: its caption, message, or first field.</summary>
    internal static string Question(ConsolePromptRequest r) =>
        (r.Message ?? r.Caption ?? r.Fields.Select(f => f.Label).FirstOrDefault(l => l.Length > 0) ?? "")
            .ReplaceLineEndings(" ").Trim();

    /// <summary>The prompts still waiting on <paramref name="sessionId"/>'s commands, oldest first.</summary>
    public IReadOnlyList<OpenPrompt> OpenFor(string sessionId) =>
        _open.Values.Where(p => p.SessionId == sessionId).OrderBy(p => p.OpenedAt).ToArray();

    public bool TryGet(string promptId, out OpenPrompt prompt) => _open.TryGetValue(promptId, out prompt!);

    /// <summary>The answerer for one execution's prompts.</summary>
    public IConsolePromptHandler For(string sessionId, string executionId, Reporter reporter) =>
        new Handler(this, sessionId, executionId, reporter);

    /// <summary>
    /// The user's answer (null: they cancelled), given on <paramref name="on"/> (<see cref="ClientKinds"/>). False when
    /// the prompt is no longer open, or another answer got there first: the first answer wins.
    /// </summary>
    public bool TryAnswer(string promptId, ConsolePromptAnswer? answer, string? on = null)
    {
        if (!_open.TryGetValue(promptId, out var open)) return false;
        lock (open)
        {
            if (open.Ending is not null) return false;
            open.End(answer is null ? Outcome.Cancelled : Outcome.Answered);
            open.AnsweredOn = on;
            return open.Answer.TrySetResult(answer);
        }
    }

    /// <summary>
    /// Checks a window's answer against what was asked, before it reaches the host. Null when it fits, else why not
    /// (a reply the client sees; it names no value).
    /// </summary>
    internal static string? Validate(ConsolePromptRequest request, IReadOnlyDictionary<string, string>? values,
        IReadOnlyList<int>? choices)
    {
        if (request.Kind == ConsolePromptKind.Choice)
        {
            var count = request.Choices?.Count ?? 0;
            if (choices is null || choices.Count == 0) return "A choice is required.";
            if (!request.MultipleChoice && choices.Count != 1) return "Exactly one choice is required.";
            if (choices.Any(c => c < 0 || c >= count)) return "The answer is not one of the choices.";
            return null;
        }
        values ??= new Dictionary<string, string>();
        foreach (var (name, value) in values)
        {
            if (!request.Fields.Any(f => f.Name == name)) return "The answer names a field that was not asked.";
            if (value.Length > MaxValueChars) return $"An answer is limited to {MaxValueChars} characters.";
        }
        return null;
    }

    /// <summary>The wire shape of what is asked (<c>sm.promptOpened</c>'s <c>prompt</c>, <c>sm.prompts</c>' entries).</summary>
    internal static object Wire(OpenPrompt p) => new
    {
        promptId = p.PromptId,
        sessionId = p.SessionId,
        executionId = p.ExecutionId,
        kind = p.Request.Kind switch
        {
            ConsolePromptKind.Credential => "credential",
            ConsolePromptKind.Choice => "choice",
            _ => "fields",
        },
        caption = p.Request.Caption,
        message = p.Request.Message,
        fields = p.Request.Fields.Select(f => new
        {
            name = f.Name,
            label = f.Label,
            secure = f.Secure,
            helpMessage = f.HelpMessage,
            // A masked field's default is never sent: it may be a secret too.
            defaultValue = f.Secure ? null : f.DefaultValue,
            isList = f.IsList,
        }).ToArray(),
        choices = p.Request.Choices?.Select(c => new { label = c.Label, helpMessage = c.HelpMessage }).ToArray(),
        defaultChoices = p.Request.DefaultChoices,
        multipleChoice = p.Request.MultipleChoice,
        // An answer carries a secret: a remote window answers it only with a verified device (Sensitive).
        sensitive = Sensitive(p.Request),
        openedAt = p.OpenedAt.ToString("O"),
        expiresAt = p.ExpiresAt.ToString("O"),
    };

    /// <summary>
    /// What the block (and the transcript a reload rebuilds it from) shows for a closed prompt. A masked field is always
    /// <see cref="HiddenInput"/>; a plain one shows what was typed, as a console echoes it.
    /// </summary>
    internal static string Display(ConsolePromptRequest request, ConsolePromptAnswer? answer, Outcome outcome)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(request.Caption)) sb.AppendLine(request.Caption);
        if (!string.IsNullOrEmpty(request.Message)) sb.AppendLine(request.Message);
        var ended = outcome switch
        {
            Outcome.Cancelled => "(cancelled)",
            Outcome.TimedOut => "(no answer)",
            Outcome.Stopped => "(stopped)",
            _ => null,
        };
        if (request.Kind == ConsolePromptKind.Choice)
        {
            var labels = request.Choices ?? [];
            var picked = answer?.Choices is { } c
                ? string.Join(", ", c.Where(i => i >= 0 && i < labels.Count).Select(i => labels[i].Label.Replace("&", "")))
                : null;
            sb.Append("> ").Append(ended ?? picked ?? "");
            return sb.ToString();
        }
        for (var i = 0; i < request.Fields.Count; i++)
        {
            var f = request.Fields[i];
            if (i > 0) sb.AppendLine();
            if (f.Label.Length > 0) sb.Append(f.Label).Append(": ");
            if (ended is not null) { sb.Append(ended); continue; }
            if (f.Secure) { sb.Append(HiddenInput); continue; }
            var value = answer?.Values.GetValueOrDefault(f.Name) ?? "";
            sb.Append(f.IsList ? value.Replace("\r", "").Replace('\n', ',') : value);
        }
        return sb.ToString();
    }

    /// <summary>An outcome's wire word (<c>sm.promptClosed</c>, <c>sm.promptGet</c>).</summary>
    internal static string OutcomeWord(Outcome outcome) => outcome switch
    {
        Outcome.Answered => "answered",
        Outcome.Cancelled => "cancelled",
        Outcome.TimedOut => "timed-out",
        _ => "stopped",
    };

    private static string Describe(TimeSpan t) =>
        t.TotalMinutes >= 1 && t.TotalSeconds % 60 == 0 ? $"{t.TotalMinutes:0} minute{(t.TotalMinutes == 1 ? "" : "s")}"
        : $"{t.TotalSeconds:0.#} seconds";

    private sealed class Handler(ConsolePromptBroker broker, string sessionId, string executionId, Reporter reporter)
        : IConsolePromptHandler
    {
        public async Task<ConsolePromptAnswer> AskAsync(ConsolePromptRequest request, CancellationToken cancellationToken)
        {
            if (broker._open.Count >= MaxOpen)
                throw new InvalidOperationException("Too many prompts are open on this host; answer or cancel one first.");
            var now = broker._time.GetUtcNow().UtcDateTime;
            var budget = broker.AnswerBudget;
            var open = new OpenPrompt(Guid.NewGuid().ToString("N"), sessionId, executionId, request, now, now + budget);
            broker._open[open.PromptId] = open;

            var outcome = Outcome.Stopped;
            ConsolePromptAnswer? answer = null;
            // Both under lock(open): a notice that fires as the prompt ends is either posted before the ending reads
            // `noticed` (and withdrawn by it) or not posted at all, never posted after the withdraw.
            var noticed = false;
            var over = false;
            try
            {
                await reporter.Notify(JsonRpcProtocol.SerializeNotification("sm.promptOpened", new
                {
                    sessionId,
                    executionId,
                    prompt = Wire(open),
                })).ConfigureAwait(false);

                using var notice = broker.Waiting is { } waiting
                    ? broker._time.CreateTimer(_ =>
                    {
                        lock (open)
                        {
                            if (over || open.Ending is not null) return;
                            noticed = true;
                            try { waiting(open.PromptId, Question(request)); }
                            catch (Exception ex) { ServerLog.Log($"prompt {open.PromptId}: notice failed: {ex.GetType().Name}"); }
                        }
                    }, null, broker.NoticeAfter, Timeout.InfiniteTimeSpan)
                    : null;
                using var timeout = new CancellationTokenSource(budget, broker._time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                try
                {
                    await open.Answer.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
                {
                    outcome = Outcome.TimedOut;
                }
                catch (OperationCanceledException)
                {
                    outcome = Outcome.Stopped;
                }
            }
            finally
            {
                // An answer that was accepted first is the ending, whatever this wait saw; one that comes now is refused.
                outcome = open.End(outcome);
                if (outcome == Outcome.Answered) answer = await open.Answer.Task.ConfigureAwait(false);
                // Remembered before it leaves the open set, so no answer in between hears "unknown".
                var ending = broker.EndingOf(open, outcome);
                var on = ending.On;
                broker.RememberEnded(open.PromptId, ending);
                broker._open.TryRemove(open.PromptId, out _);
                bool wasNoticed;
                lock (open)
                {
                    over = true;
                    wasNoticed = noticed;
                }
                var display = Display(request, answer, outcome);
                try { reporter.RecordTranscript(display); }
                catch (Exception ex) { ServerLog.Log($"prompt {open.PromptId}: transcript record failed: {ex.GetType().Name}"); }
                _ = reporter.Notify(JsonRpcProtocol.SerializeNotification("sm.promptClosed", new
                {
                    sessionId,
                    executionId,
                    promptId = open.PromptId,
                    outcome = OutcomeWord(outcome),
                    display,
                    on,
                }));
                ServerLog.Log($"prompt {open.PromptId} for {sessionId}/{executionId} ({request.Kind}) closed: {outcome}");
                // The notice is taken back AFTER the answer is on its way, never before: withdrawing it writes the post
                // store (resolve, delete its page), which on a busy disk took 1.8 s while the command sat blocked on a
                // prompt the phone had already been told was answered (#478). Nothing waits on it: the phone's card
                // already reads the prompt's ending (Ended), and the window's block closes on sm.promptClosed.
                if (wasNoticed && broker.Closed is { } closed)
                {
                    var promptId = open.PromptId;
                    _ = Task.Run(() =>
                    {
                        try { closed(promptId, outcome, on); }
                        catch (Exception ex) { ServerLog.Log($"prompt {promptId}: notice withdraw failed: {ex.GetType().Name}"); }
                    });
                }
            }

            switch (outcome)
            {
                case Outcome.Answered:
                    return answer!;
                case Outcome.Cancelled:
                    reporter.StopExecution(CancelledMessage);
                    break;
                case Outcome.TimedOut:
                    reporter.StopExecution(TimedOutMessage(budget));
                    break;
            }
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
