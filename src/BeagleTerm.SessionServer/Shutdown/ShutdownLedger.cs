using BeagleTerm.SessionServer.LiveUpgrade;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>The kinds of work the ledger records. One ledger, one rule (<see cref="ShutdownLedger"/>): only the way back differs.</summary>
internal static class LedgerKinds
{
    /// <summary>A terminal (<c>process.*</c>): restarted by the window that shows it, or by the daemon when it is an
    /// operation no desktop shows (<see cref="LedgerTerminal.Relaunch"/>).</summary>
    public const string Terminal = "terminal";
    /// <summary>
    /// A command typed into a PowerShell tab (<c>sm.exec</c>), running now. Id <c>exec:&lt;executionId&gt;</c>. Counted
    /// for the user, never recorded: its block says it was cut off and offers "Run again".
    /// </summary>
    public const string Exec = "exec";
    /// <summary>An ACP agent chat. Id <c>acp:&lt;sessionId&gt;</c>; found again by its agent's conversation (<see cref="LedgerTerminal.ConversationKey"/>).</summary>
    public const string Acp = "acp";

    public static string ExecId(string executionId) => "exec:" + executionId;
    public static string ChatId(string kind, string sessionId) => kind + ":" + sessionId;
    public static string Conversation(string kind, string agentSessionId) => kind + ":" + agentSessionId;
}

/// <summary>One live piece of work as the ledger records it when a stop or replace is announced.</summary>
/// <param name="State">Its activity state at the announcement (<see cref="ActivityClassifier"/>'s vocabulary).</param>
/// <param name="Agent">The agent program it runs (<c>ManagedProcess.DetectedAgent</c>), or null for anything else.</param>
/// <param name="CommandLine">What it runs, joined: what the not-re-runnable patterns are matched against. Never logged.</param>
/// <param name="RunOnce">Its spawn said it must not run twice (<c>process.spawn {once}</c>, <c>op start --once</c>).</param>
internal sealed record LedgerTerminal(string ProcessId, string State, string? Agent, string? CommandLine, bool RunOnce = false)
{
    /// <summary>What kind of work it is (<see cref="LedgerKinds"/>).</summary>
    public string Kind { get; init; } = LedgerKinds.Terminal;

    /// <summary>Its starter asked for it to be run again after a stop (<c>process.spawn {rerun}</c>, <c>op start --rerun</c>).</summary>
    public bool Rerun { get; init; }

    /// <summary>Its command only opens a shell (<see cref="Shutdown.PlainShell"/>).</summary>
    public bool PlainShell { get; init; }

    /// <summary>The conversation of the agent it runs is on record (<see cref="ProgramResumeStore"/>), so it can be resumed.</summary>
    public bool KnownConversation { get; init; }

    /// <summary>The conversation an agent chat resumes (<see cref="LedgerKinds.Conversation"/>): how its resume finds the record.</summary>
    public string? ConversationKey { get; init; }

    /// <summary>
    /// An operation no desktop needs to show (<c>bctl op start</c>, <c>run_command</c>): its spawn as it was asked,
    /// which the next daemon runs again by itself when its starter asked for that (<see cref="OperationRelaunch"/>).
    /// Null for everything else.
    /// </summary>
    public System.Text.Json.JsonElement? Relaunch { get; init; }

    /// <summary>The operation ends with its parent (<c>endWithParent</c>): its parent is gone with the daemon, so it is not run alone.</summary>
    public bool EndsWithParent { get; init; }

    /// <summary>The process its exit is reported to (<c>op start --report-to</c>), which hears that it was cut off.</summary>
    public string? ReportTo { get; init; }

    /// <summary>A digest of the command line it was started with (<see cref="TileStarts.DigestOf"/>): who may take its record (<see cref="LedgerDecision.MayBeTakenBy"/>).</summary>
    public string? StartedAs { get; init; }

    /// <summary>Which run of the operation this was: 1, or one more than the run a replace cut off before it.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>The operation ids the earlier runs had, oldest first, so a waiter on any of them finds the newest run.</summary>
    public IReadOnlyList<string>? PriorOperationIds { get; init; }

    /// <summary>
    /// A Claude started inside a shell terminal: the command that resumes its conversation (<c>claude … --resume &lt;id&gt;</c>),
    /// typed into the restarted shell. Null when no conversation id could be found (<see cref="ShellResumeWhy"/> says why).
    /// </summary>
    public IReadOnlyList<string>? ShellResume { get; init; }

    /// <summary>What still holds <see cref="ShellResume"/>. Asked when the record is written: typing may have begun since this was read.</summary>
    public HeldShellResume? Held { get; init; }
    /// <summary>The line may have been typed already, or an agent was started by hand since: only the user's press types it.</summary>
    public bool ResumeByHand => Held?.NextByHand == true;
    /// <summary>A conversation that still waits for this shell behind the agent recorded here.</summary>
    public HandedShellResume? Then { get; init; }

    /// <summary>Why <see cref="ShellResume"/> is null for a shell that ran an agent, for the log.</summary>
    public string? ShellResumeWhy { get; init; }

    /// <summary>
    /// Where its work was at the cut (<see cref="ProcessRpcHandler.WorkCwdOf"/>): the directory its restart starts in
    /// (<see cref="WorkCwd.ForSpawn"/>). A shell that had moved, or had an agent working somewhere else, comes back
    /// there — not where it was first started, which is all a window records.
    /// </summary>
    public string? Cwd { get; init; }

    /// <summary>For work that is no terminal: the folder it works in on this host, for the preview (<see cref="CutItem"/>). Not recorded.</summary>
    public string? Folder { get; init; }

    /// <summary>An agent chat (<c>/acp</c>, a <c>/claude</c> pipes process), never told to park: see <see cref="ShutdownLedger.Restate"/>.</summary>
    public bool Chat { get; init; }

    /// <summary>
    /// Its conversation can be resumed: a <c>/claude</c> with its session id recorded, an ACP agent that advertised
    /// <c>loadSession</c> with its session id known. An idle one comes back ready (<see cref="LedgerDecision.Ready"/>).
    /// </summary>
    public bool Resumable { get; init; }
}

/// <summary>What the next daemon does with one recorded piece of work.</summary>
/// <param name="Restart">Start it again by itself (the window's restart / resume, or the daemon's own re-run).</param>
/// <param name="Continue">Once the restarted agent is idle at its prompt, type the continuation into it.</param>
/// <param name="Why">The reason in a word, for the log and the wire.</param>
/// <param name="Cut">The daemon that recorded it (its instance id): the cut a continue is once per.</param>
internal sealed record LedgerDecision(string ProcessId, bool Restart, bool Continue, string Why, string Cut, string Action)
{
    public string Kind { get; init; } = LedgerKinds.Terminal;
    public string? Agent { get; init; }
    /// <summary>When the server that went recorded it: when it was cut off, to a minute or so.</summary>
    public DateTimeOffset At { get; init; }
    /// <summary>A server has already announced that it was cut off (<see cref="ShutdownLedger.Told"/>).</summary>
    public bool Told { get; init; }
    /// <summary>What a restart would be (<see cref="ComesBack"/>): how <see cref="Restart"/> is carried out, or that nothing comes back.</summary>
    public string Back { get; init; } = ComesBack.No;
    public System.Text.Json.JsonElement? Relaunch { get; init; }
    public int Attempt { get; init; } = 1;
    public IReadOnlyList<string> PriorOperationIds { get; init; } = [];
    /// <summary>It must not run twice by itself (<c>--once</c>), and it was bound to its parent: both still hold for a run the user starts.</summary>
    public bool RunOnce { get; init; }
    public bool EndsWithParent { get; init; }
    /// <summary>The process its exit is reported to, by its id on the server that went.</summary>
    public string? ReportTo { get; init; }
    public string? StartedAs { get; init; }

    /// <summary>
    /// Whether a spawn may go on as this one (<c>process.spawn {continueOf}</c>): the user's window and the daemon itself, or
    /// whoever starts the very same command. Anybody else would put another program behind an operation somebody waits for,
    /// and hand that program the wish to be run again.
    /// </summary>
    public bool MayBeTakenBy(bool windowOrDaemon, string command, IReadOnlyList<string>? args) =>
        windowOrDaemon || (StartedAs is not null && StartedAs == TileStarts.DigestOf(command, args));

    public IReadOnlyList<string>? ShellResume { get; init; }
    /// <summary>Offered at a press, never typed by itself (<see cref="LedgerTerminal.ResumeByHand"/>).</summary>
    public bool ResumeByHand { get; init; }
    /// <summary>A conversation that still waits for this shell behind the agent recorded here.</summary>
    public HandedShellResume? Then { get; init; }
    public string? ShellResumeWhy { get; init; }
    /// <summary>Where its work was at the cut (<see cref="LedgerTerminal.Cwd"/>): where its restart starts.</summary>
    public string? Cwd { get; init; }

    /// <summary>
    /// An idle agent chat whose conversation resumes: the window brings it back by itself, ready, with no continuation
    /// (a live upgrade's class "resumes", <see cref="BeagleTerm.Utilities.LiveUpgradePolicy.ClassifyChat"/>). Never with
    /// <see cref="Continue"/>, which is for a chat the cut stopped mid-turn.
    /// </summary>
    public bool Ready { get; init; }

    /// <summary>
    /// The computer started again since the cut (<see cref="BootIdentity.EndedEverything"/>): no command runs again by itself,
    /// and <see cref="RestartRecord"/> says what the terminal was.
    /// </summary>
    public bool ComputerRestarted { get; init; }

    /// <summary>The run a re-run of this operation is: one more than the one cut off.</summary>
    public int NextAttempt => Attempt + 1;

    /// <summary>
    /// The <c>continuable</c> entry a window reads. <c>cwd</c> is a fact for its "Restart" (it need not ask the user where
    /// to run a terminal the daemon knows the place of); the spawn that names <c>continueOf</c> starts there regardless.
    /// </summary>
    public object Wire() => Kind == LedgerKinds.Terminal && Relaunch is null
        ? new { restart = Restart, @continue = Continue, why = Why, cut = Cut, action = Action, ready = Ready, cwd = Cwd, back = Back }
        : new { restart = Restart, @continue = Continue, why = Why, cut = Cut, action = Action, kind = Kind, attempt = Attempt, ready = Ready, cwd = Cwd, back = Back };
}

/// <summary>
/// Which commands do not run again after a replace cut them off even when their starter asked for it
/// (<see cref="ComesBack.Asked"/>): the ones that said so (<c>op start --once</c>), and the ones that match one of the
/// patterns here — deploys, pushes, publishes, merges. The list is data: the built-ins below, plus
/// <c>BEAGLE_NO_RERUN</c> (patterns separated by <c>;</c>). A pattern is words matched in order at word
/// boundaries anywhere in the command line, with options between them, so <c>fleet-run --name x -- tman push-win</c>
/// matches <c>tman push-win</c> and <c>git -C repo push</c> matches <c>git push</c>. Any word that starts with deploy or
/// publish counts too (<c>./deploy.sh</c>, <c>npm run deploy</c>). It reads the command line only: a script with another
/// name that publishes something is not recognised, which is why a re-run has to be asked for in the first place.
/// </summary>
internal static class RerunPolicy
{
    internal const string ExtraEnvVar = "BEAGLE_NO_RERUN";

    internal static readonly string[] BuiltIn =
    [
        "git push", "git merge", "gh pr merge", "gh release create", "gh workflow run", "tman push-win", "tman install-win",
        "dotnet nuget push", "docker push", "podman push", "gem push", "twine upload", "helm install", "helm upgrade",
        "kubectl apply", "kubectl create", "kubectl delete", "terraform apply", "terraform destroy", "tofu apply", "tofu destroy",
    ];

    /// <summary>What a match of <see cref="ReleaseWord"/> is recorded as.</summary>
    internal const string ReleaseWords = "deploy, publish";
    private static readonly Regex ReleaseWord = new(@"(?<![A-Za-z0-9])(?:deploy|publish)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    /// <summary>Between two words of a pattern: blanks, and options with or without a value.</summary>
    private const string Options = @"(?:\s+-\S+(?:\s+[^\s-]\S*)?)*?\s+";

    /// <summary>The pattern a command line matches, or null when it is safe to run again.</summary>
    internal static string? NotRerunnable(string? commandLine, string? extra = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        extra ??= Environment.GetEnvironmentVariable(ExtraEnvVar);
        var patterns = BuiltIn.Concat((extra ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var pattern in patterns)
        {
            var words = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            var regex = @"(?<![\w.-])" + string.Join(Options, words.Select(Regex.Escape)) + @"(?![\w.-])";
            try
            {
                if (Regex.IsMatch(commandLine, regex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))) return pattern;
            }
            catch (RegexMatchTimeoutException) { return pattern; } // not read to its end: not known to be safe
        }
        return ReleaseWord.IsMatch(commandLine) ? ReleaseWords : null;
    }
}

/// <summary>
/// What a replace (or stop) cut off, kept across it so the next daemon can bring it back by itself
/// (docs/features/shutdown-alerts.md, "What comes back by itself").
///
/// <para>
/// <b>Written by the daemon that is going.</b> When a stop or replace is announced it records every live terminal
/// with its activity state AT THE ANNOUNCEMENT — before the shutdown note makes an agent park and go idle, which is
/// exactly what the screen would say afterwards. A terminal that appears while the plan is pending is recorded when
/// first seen. When the plan proceeds, a recorded terminal that is no longer live is dropped: it exited or was
/// stopped during the wait, and a stopped thing must never come back. A cancelled plan drops its own records. A
/// stop with no plan (<c>server.shutdown {immediately}</c>) records at its final step.
/// </para>
/// <para>
/// <b>Read by the daemon that comes next.</b> Only records stamped with ANOTHER daemon's instance id are its to act
/// on. Restore asks about the casualties it found (<c>continuable</c> beside <c>resumable</c>): what comes back by
/// itself is decided by <see cref="ComesBack"/> — shells, agents' conversations, and operations whose starter asked for
/// it (unless <see cref="RerunPolicy"/> forbids that one); a command never. An agent is told to continue unless it
/// was idle at the announcement (when in doubt — unknown — it continues: a stray "continue" at an idle prompt costs
/// little, a stranded agent is what this exists to end). The restart's spawn names the record it continues
/// (<c>process.spawn {continueOf}</c>) and <see cref="Take"/>s it — once: a taken record answers nothing again.
/// </para>
/// <para>
/// Bounded (<see cref="MaxEntries"/>, oldest out; <see cref="Ttl"/>), written atomically (temp + rename), and the
/// file is deleted when the last record is taken or expires. An unreadable file is empty, never fatal. Per instance:
/// it lives in the instance's data directory.
/// </para>
/// </summary>
internal sealed class ShutdownLedger
{
    internal const string FileName = "shutdown-ledger.json";

    /// <summary>The action a continuation names when the plan was called off rather than carried out.</summary>
    internal const string ActionCancelled = "cancelled";
    internal const int MaxEntries = 512;
    internal static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    /// <summary><c>off</c> (or 0/false/no): nothing comes back by itself; the tombstones offer Restart as before.</summary>
    internal const string AutoRestartEnvVar = "BEAGLE_AUTO_RESTART";

    private readonly string _path;
    private readonly string _instanceId;
    private readonly TimeProvider _time;
    private readonly BootIdentity _boot;
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _entries;
    /// <summary>The stop is final: this daemon's records are its successor's now.</summary>
    private bool _leaving;
    /// <summary>A hand-over is under way (<see cref="HandOver"/>), until <see cref="HandoverFailed"/> or <see cref="HandedOn"/>.</summary>
    private HandoverRecords? _handover;
    /// <summary>The file is the next daemon's: this one writes it no more.</summary>
    private bool _handedOn;
    /// <summary>Why the last save failed, in fixed words: the file is not what <see cref="_entries"/> says. Null when it is.</summary>
    private string? _saveProblem;

    internal const string NotSavedWords = "the list of what to bring back after the upgrade could not be saved";
    /// <summary>
    /// Lines given up once the stop was final, by the terminal whose record carries them (<see cref="PutBack"/>), with the record
    /// they came from: that one is needed after all when the terminal's own goes.
    /// </summary>
    private readonly Dictionary<string, (string Id, Entry Entry)> _givenUp = new(StringComparer.Ordinal);
    /// <summary>The terminals a donor hands to this daemon still running: never run again from a record.</summary>
    private IReadOnlySet<string> _handedHere = new HashSet<string>();

    /// <summary>
    /// What a hand-over that fails has to put back. A stop can record in the middle of one, and what it recorded stays.
    /// </summary>
    /// <param name="Before">This daemon's records from before it. The file no longer holds those of a terminal that moves.</param>
    /// <param name="Moved">The terminals that move.</param>
    private sealed record HandoverRecords(Dictionary<string, Entry> Before, IReadOnlySet<string> Moved)
    {
        /// <summary>This daemon's records as it last wrote them: the next daemon can have taken one, and then be ended.</summary>
        public Dictionary<string, Entry> Written { get; } = new(StringComparer.Ordinal);
        /// <summary>What does not move, recorded by the hand-over.</summary>
        public HashSet<string> CutOff { get; } = new(StringComparer.Ordinal);
        /// <summary>Recorded, or found recorded, by a stop since the hand-over began.</summary>
        public HashSet<string> Stopped { get; } = new(StringComparer.Ordinal);
    }

    public ShutdownLedger(string path, string? instanceId = null, TimeProvider? time = null, BootIdentity? boot = null)
    {
        _path = path;
        _instanceId = instanceId ?? SessionServer.InstanceId;
        _time = time ?? TimeProvider.System;
        _boot = boot ?? BootIdentity.Current;
    }

    public static ShutdownLedger In(string dataDirectory) => new(Path.Combine(dataDirectory, FileName));

    /// <summary>Daemon-wide switch for the automatic restart, from <see cref="AutoRestartEnvVar"/>. Test seam.</summary>
    internal bool AutoRestart { get; set; } = MailboxPing.IsEnabled(Environment.GetEnvironmentVariable(AutoRestartEnvVar));

    /// <summary>The not-re-runnable patterns beyond the built-ins; null reads <see cref="RerunPolicy.ExtraEnvVar"/>. Test seam.</summary>
    internal string? ExtraNoRerun { get; set; }

    /// <summary>Set by the server: another one took its place and keeps the file now, so a save that failed is not tried again.</summary>
    internal Func<bool> FileIsAnothers { get; set; } = static () => false;

    // ---- the daemon that is going ---------------------------------------------------------------------------

    /// <summary>
    /// Records the terminals not recorded yet by THIS daemon (a terminal's state is the one it had when first seen).
    /// <paramref name="action"/> is the plan's (<c>replace</c> / <c>stop</c>), for the words of the continuation.
    /// </summary>
    public void Record(string action, IReadOnlyList<LedgerTerminal> terminals) => Record(action, terminals, handingOver: false);

    private void Record(string action, IReadOnlyList<LedgerTerminal> terminals, bool handingOver)
    {
        if (terminals.Count == 0) return;
        lock (_gate)
        {
            var entries = Load();
            var now = _time.GetUtcNow();
            var added = 0;
            foreach (var t in terminals)
            {
                if (_handover is { } open)
                {
                    (handingOver ? open.CutOff : open.Stopped).Add(t.ProcessId);
                    // The next daemon has taken it to run it again. HandoverFailed puts it back.
                    if (!handingOver && open.CutOff.Contains(t.ProcessId) && !entries.ContainsKey(t.ProcessId)) continue;
                }
                // A stop while it moves can end it: recorded like the rest, as it was when first seen.
                if (_handover is { } moving && moving.Moved.Contains(t.ProcessId) && moving.Before.TryGetValue(t.ProcessId, out var seen)
                    && IsOwnCut(seen) && entries.TryAdd(t.ProcessId, seen))
                {
                    added++;
                    continue;
                }
                if (entries.TryGetValue(t.ProcessId, out var had) && had.Cut == _instanceId && had.Held != true) continue;
                // Just restarted and not holding its line yet: the line is still only in the record.
                var kept = had is { Held: true } && had.Cut == _instanceId && t is { Agent: null, ShellResume: null, Then: null } ? had : null;
                var back = ComesBack.For(t);
                var tooLarge = t.Relaunch is { } spawn && spawn.GetRawText().Length > MaxRelaunchChars;
                var noRerun = NoRerunOf(t, back) ?? (tooLarge && back == ComesBack.Asked ? TooLargeReason : null);
                var line = t.ShellResume is { Count: > 0 and <= Osc7577.MaxArgs } fits ? fits.ToList() : null;
                var noLine = line is null && t.ShellResume is { Count: > 0 } tooLong ? $"its command has {tooLong.Count} arguments, more than {Osc7577.MaxArgs}" : t.ShellResumeWhy;
                // Too large to keep whole: enough of it that whoever waits for the operation is still told.
                var relaunch = tooLarge ? OperationRelaunch.NameOnly(t.Relaunch!.Value) : t.Relaunch?.Clone();
                if (tooLarge) ServerLog.Log($"shutdownLedger: {t.ProcessId}: its spawn is too large to keep; it is not re-run by the daemon");
                entries[t.ProcessId] = new Entry
                {
                    Cut = _instanceId,
                    Boot = _boot,
                    Action = action,
                    State = kept?.State ?? t.State,
                    Agent = kept?.Agent ?? t.Agent,
                    Back = back,
                    NoRerun = noRerun,
                    RecordedAt = now,
                    Kind = t.Kind == LedgerKinds.Terminal ? null : t.Kind,
                    Conversation = t.ConversationKey is { Length: > 0 and <= 300 } c ? c : null,
                    Relaunch = relaunch,
                    Attempt = t.Attempt > 1 ? t.Attempt : null,
                    Once = t.RunOnce ? true : null,
                    EndsWithParent = t.EndsWithParent ? true : null,
                    ReportTo = t.ReportTo is { Length: > 0 and <= 128 } parent ? parent : null,
                    StartedAs = t.StartedAs,
                    PriorOperationIds = t.PriorOperationIds is { Count: > 0 } prior ? prior.TakeLast(MaxPriorOperationIds).ToList() : null,
                    ShellResume = line ?? kept?.ShellResume,
                    ResumeByHand = t.ResumeByHand ? true : kept?.ResumeByHand,
                    Then = t.Then ?? kept?.Then,
                    ShellResumeWhy = noLine,
                    Cwd = t.Cwd is { Length: > 0 and <= MaxCwdChars } cwd && !cwd.Any(char.IsControl) ? cwd : null,
                    Chat = t.Chat ? true : null,
                    Resumable = t.Resumable ? true : null,
                };
                // Given up since the terminal was looked at: PutBack has it, or is about to.
                if (t.Held is { IsOver: true, GivenUpWhy: not null } given) LoseLine(entries[t.ProcessId], given.Argv);
                added++;
                ServerLog.Log($"shutdownLedger: recorded {t.ProcessId} kind={t.Kind} state={t.State} agent={t.Agent ?? "-"} back={back}" +
                    (noRerun is null ? "" : $" not re-runnable ({NoRerunWords(noRerun)})") +
                    (relaunch is null ? "" : $" an operation (attempt {t.Attempt})") +
                    (line is not null ? $" resumes its {t.Agent} in the shell" : noLine is { } why ? $" ({why})" : ""));
            }
            // Nothing new, but what is known may never have reached the file: a stop has no later moment to save it.
            if (added == 0 && (_saveProblem is null || FileIsAnothers())) return;
            Trim(entries);
            Save(entries);
        }
    }

    /// <summary>
    /// The plan proceeds: THIS daemon's records of agent chats take the state each chat has NOW, and whether it can
    /// resume. A chat is never told to park, so a turn that ended during the wait ended on its own: recorded as working
    /// at the announcement, it would be told to continue a turn that is over. (A terminal agent keeps its
    /// announcement-time state: the note is what made it stop.)
    /// </summary>
    public void Restate(IReadOnlyList<LedgerTerminal> chats)
    {
        if (chats.Count == 0) return;
        lock (_gate)
        {
            var entries = Load();
            var changed = 0;
            foreach (var c in chats)
            {
                if (OwnRecord(entries, c.ProcessId) is not { } e) continue;
                var resumable = c.Resumable ? true : (bool?)null;
                var conversation = c.ConversationKey is { Length: > 0 and <= 300 } k ? k : e.Conversation;
                if (e.State == c.State && e.Resumable == resumable && e.Conversation == conversation) continue;
                ServerLog.Log($"shutdownLedger: {c.ProcessId} restated at the cut: {e.State} -> {c.State}" + (c.Resumable ? " (resumable)" : ""));
                e.State = c.State;
                e.Resumable = resumable;
                e.Back = c.Resumable ? ComesBack.Conversation : ComesBack.No;
                e.Conversation = conversation;
                e.Chat = true;
                changed++;
            }
            if (changed > 0) Save(entries);
        }
    }

    /// <summary>
    /// The plan proceeds: THIS daemon's records whose terminal is no longer live are dropped — it exited or was
    /// stopped during the wait, and must not come back.
    /// </summary>
    public void Settle(IReadOnlyCollection<string> liveIds)
    {
        lock (_gate)
        {
            var entries = Load();
            var live = liveIds as IReadOnlySet<string> ?? liveIds.ToHashSet(StringComparer.Ordinal);
            _leaving = true;
            var changed = false;
            // The record of a terminal that ended was to carry a line it gave up: that line goes back where it came from.
            foreach (var id in _givenUp.Keys.Where(id => !live.Contains(id)).ToList())
                if (_givenUp.Remove(id, out var line)) changed |= entries.TryAdd(line.Id, line.Entry);
            if (_handover is { } open)
            {
                // Also those the next daemon has taken out of the file.
                foreach (var id in open.Before.Keys.Concat(open.Written.Keys).Where(id => !live.Contains(id)).ToList())
                {
                    open.Before.Remove(id);
                    open.Written.Remove(id);
                    open.Stopped.Remove(id);
                }
            }
            var gone = entries.Where(e => IsOwnCut(e.Value) && !live.Contains(e.Key)).Select(e => e.Key).ToList();
            if (gone.Count == 0 && !changed) return;
            foreach (var id in gone)
            {
                entries.Remove(id);
                ServerLog.Log($"shutdownLedger: dropped {id}: it ended before the server did (stopped, not cut off)");
            }
            Save(entries);
        }
    }

    /// <summary>
    /// A live upgrade is about to hand on the terminals in <paramref name="moved"/> still running (docs/design/live-upgrade.md):
    /// they are not cut off, so this daemon's records of them go — or the next daemon would restart, and re-run as an
    /// operation, what is still running under it. The rest of <paramref name="work"/> is cut off and recorded.
    /// <see cref="HandoverFailed"/> takes both back. A stop meanwhile records the moving ones again: whether they move is
    /// decided later than this process may be killed. Once they have, <see cref="HandedOn"/> and <see cref="Adopted"/> drop them.
    /// Null when the file says all that; else why it does not, for the user: the upgrade must not go on, or what it ends would be
    /// gone without a trace (tests/Statewalk/models/upgrade-needs-its-record.kdl).
    /// </summary>
    public string? HandOver(string action, IReadOnlyList<LedgerTerminal> work, IReadOnlySet<string> moved)
    {
        lock (_gate)
        {
            var entries = Load();
            // A change from before that never reached the file. From here on the file is read again each time, which would forget it.
            if (_saveProblem is not null) Save(entries);
            if (_saveProblem is not null) return NotSavedNow();
            // Copies: a line that moves between records changes them in place.
            var asBefore = entries.ToDictionary(e => e.Key, e => e.Value.Copy(), StringComparer.Ordinal);
            var givenUpBefore = _givenUp.ToList();
            var own = entries.Where(e => e.Value.Cut == _instanceId).ToDictionary(StringComparer.Ordinal);
            _handover = new HandoverRecords(own, moved);
            var gone = own.Where(e => IsOwnCut(e.Value) && moved.Contains(e.Key)).Select(e => e.Key).ToList();
            foreach (var id in gone)
            {
                entries.Remove(id);
                PutBackGivenUp(entries, id, own[id]);
            }
            if (gone.Count > 0) Save(entries);
            if (_saveProblem is null) Record(action, work.Where(t => !moved.Contains(t.ProcessId)).ToList(), handingOver: true);
            if (NotSavedNow() is not { } why) return null;
            // Undone here and not by HandoverFailed, which goes by the file: what could not be saved is not in it.
            _handover = null;
            _entries = asBefore;
            _givenUp.Clear();
            foreach (var (id, line) in givenUpBefore) _givenUp[id] = line;
            Save(asBefore); // the file may hold the first half
            return why;
        }
    }

    /// <summary>
    /// What an upgrade would be refused over now, for the user, or null. A save that failed is tried again first, so that this goes
    /// away by itself for whoever asks until it does (<c>SessionServer.NotSavedForUpgrade</c>).
    /// </summary>
    public string? NotSaved()
    {
        lock (_gate)
        {
            // During a hand-over the file is the next daemon's too, and HandoverFailed writes it.
            if (_saveProblem is not null && _handover is null && !_handedOn && !FileIsAnothers()) Save(Load());
            return NotSavedNow();
        }
    }

    private string? NotSavedNow() => _saveProblem is { } why ? $"{NotSavedWords}: {why}" : null;

    /// <summary>
    /// The hand-over failed and this daemon carries on: what only the hand-over cut off is not, and the records it took away are
    /// back. What a stop recorded, before it or meanwhile, stays: that stop still ends this daemon.
    /// </summary>
    public void HandoverFailed()
    {
        lock (_gate)
        {
            if (_handover is not { } open) return;
            _handover = null;
            var entries = Reload();
            foreach (var id in open.CutOff)
            {
                if (open.Stopped.Contains(id) || !entries.TryGetValue(id, out var now) || !IsOwnCut(now)) continue;
                if (!open.Before.TryGetValue(id, out var before)) entries.Remove(id);
                // A line still held for it was replaced by the hand-over's record. One a stop recorded before is this very record,
                // with what happened to its line since.
                else if (!IsOwnCut(before)) entries[id] = before;
            }
            // A stop recorded it, and the next daemon took it before it was ended.
            foreach (var id in open.Stopped)
                if (!entries.ContainsKey(id) && open.Written.TryGetValue(id, out var written)) entries[id] = written;
            foreach (var (id, before) in open.Before)
                if (IsOwnCut(before) && !(entries.TryGetValue(id, out var now) && IsOwnCut(now)))
                    entries[id] = open.Written.GetValueOrDefault(id) ?? before;
            ServerLog.Log($"shutdownLedger: the hand-over failed; {entries.Count(e => IsOwnCut(e.Value))} record(s) of a stop kept");
            Trim(entries);
            Save(entries);
        }
    }

    /// <summary>
    /// The next daemon serves the terminals: what a stop recorded of them meanwhile goes, and this daemon writes the file no more.
    /// </summary>
    public void HandedOn()
    {
        lock (_gate)
        {
            if (_handover is { } open && open.Moved.Any(open.Stopped.Contains))
            {
                var entries = Reload();
                foreach (var id in open.Moved)
                    if (entries.TryGetValue(id, out var e) && IsOwnCut(e)) entries.Remove(id);
                Save(entries);
            }
            _handover = null;
            _handedOn = true;
        }
    }

    /// <summary>A donor is about to hand these to this daemon still running: <see cref="PendingRelaunches"/> leaves them out.</summary>
    public void Expect(IReadOnlySet<string> processIds)
    {
        lock (_gate) _handedHere = processIds;
    }

    /// <summary>
    /// These run here now, so no record says they are cut off: a stop of the daemon before this one can have recorded them while
    /// they moved. A line one of them holds stays (<see cref="TakeHeld"/>).
    /// </summary>
    public void Adopted(IReadOnlySet<string> processIds)
    {
        lock (_gate)
        {
            _handedHere = processIds;
            var entries = Reload();
            var gone = processIds.Where(id => entries.TryGetValue(id, out var e) && e.Held != true).ToList();
            if (gone.Count == 0) return;
            foreach (var id in gone) entries.Remove(id);
            ServerLog.Log($"shutdownLedger: {gone.Count} record(s) dropped: their terminals were handed over still running");
            Save(entries);
        }
    }

    /// <summary>
    /// The plan was cancelled: nothing of THIS daemon's is cut off. Returns what each record decided, so an agent
    /// the note made park can be told to carry on (<see cref="ShutdownPlanner"/> does). A hand-over under way keeps its own.
    /// </summary>
    public IReadOnlyList<LedgerDecision> ForgetOwn()
    {
        lock (_gate)
        {
            var entries = Load();
            _leaving = false;
            var own = entries.Where(e => IsOwnCut(e.Value)).ToDictionary(StringComparer.Ordinal);
            if (_handover is { } open)
            {
                foreach (var id in own.Keys.Where(id => !open.Stopped.Contains(id) && !IsStop(open.Before, id)).ToList()) own.Remove(id);
                foreach (var (id, e) in open.Before.Where(e => IsOwnCut(e.Value)).ToList())
                {
                    own[id] = e;
                    open.Before.Remove(id);
                }
                open.Stopped.Clear();
                // What the hand-over cut off stays known: another stop needs it when the next daemon has taken its record.
                foreach (var id in open.Written.Keys.Where(id => !open.CutOff.Contains(id)).ToList()) open.Written.Remove(id);
            }
            if (own.Count == 0) return [];
            foreach (var id in own.Keys.Where(id => _handover?.CutOff.Contains(id) != true)) entries.Remove(id);
            foreach (var (id, e) in own) PutBackGivenUp(entries, id, e);
            ServerLog.Log($"shutdownLedger: the shutdown was cancelled; {own.Count} record(s) dropped");
            Save(entries);
            return own.Select(e => Decide(e.Key, e.Value)).ToList();
        }

        bool IsStop(Dictionary<string, Entry> before, string id) => before.TryGetValue(id, out var e) && IsOwnCut(e);
    }

    /// <summary>Whether the next daemon would find this daemon's record of <paramref name="processId"/> as cut off.</summary>
    internal bool HasOwnRecordForTests(string processId)
    {
        lock (_gate) return Load().TryGetValue(processId, out var e) && IsOwnCut(e);
    }

    /// <summary>The final stop has recorded what runs: from now on those records are the successor's.</summary>
    public void Leaving()
    {
        lock (_gate) _leaving = true;
    }

    private bool IsOwnCut(Entry e) => e.Cut == _instanceId && e.Held != true;
    /// <summary>This daemon's record of it: in the file, or the one a hand-over that fails puts back (<see cref="HandoverFailed"/>).</summary>
    private Entry? OwnRecord(Dictionary<string, Entry> entries, string processId) =>
        entries.TryGetValue(processId, out var e) && e.Cut == _instanceId ? e
        : _handover is { } open ? open.Written.GetValueOrDefault(processId) ?? open.Before.GetValueOrDefault(processId)
        : null;

    /// <summary>Every copy of the record that says it is cut off: the file's, and those a failed hand-over can put back.</summary>
    private IEnumerable<Entry> CutCopies(Dictionary<string, Entry> entries, string processId) =>
        new[] { entries.GetValueOrDefault(processId), _handover?.Written.GetValueOrDefault(processId), _handover?.Before.GetValueOrDefault(processId) }
            .OfType<Entry>().Where(IsOwnCut);

    private void LoseLine(Dictionary<string, Entry> entries, string processId, Entry givenUp)
    {
        foreach (var e in CutCopies(entries, processId)) LoseLine(e, givenUp.ShellResume);
    }

    /// <summary>An agent started by hand in that shell keeps its own line: only what waited behind it goes.</summary>
    private static void LoseLine(Entry e, IReadOnlyList<string>? givenUp)
    {
        e.Then = null;
        if (givenUp is { } line && e.ShellResume?.SequenceEqual(line) == true) (e.Agent, e.ShellResume) = (null, null);
    }

    /// <summary>Its line is not held any more, so a hand-over that fails does not put the record of it back.</summary>
    private void NoLongerHeld(string runningAs)
    {
        if (_handover is { } open && open.Before.TryGetValue(runningAs, out var before) && IsHeldHere(before)) open.Before.Remove(runningAs);
    }

    /// <summary>The record of <paramref name="runningAs"/> goes, and it was to carry a line given up meanwhile: the line goes back where it came from.</summary>
    private void PutBackGivenUp(Dictionary<string, Entry> entries, string runningAs, Entry own)
    {
        if (!_givenUp.Remove(runningAs, out var line)) return;
        LoseLine(own, line.Entry.ShellResume);
        LoseLine(entries, runningAs, line.Entry); // also the hand-over's record of it, which stays when a stop is cancelled
        entries.TryAdd(line.Id, line.Entry);
    }
    private bool IsHeldHere(Entry e) => e.Cut == _instanceId && e.Held == true;

    // ---- the daemon that comes next ----------------------------------------------------------------------------

    /// <summary>What to do with a casualty a previous daemon recorded, or null when it recorded none (or it was taken).</summary>
    public LedgerDecision? Peek(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            return entries.TryGetValue(processId, out var e) && e.Cut != _instanceId ? Decide(processId, e) : null;
        }
    }

    /// <summary>
    /// Set by the server: what is known now of terminals that may still run where it does not hold them. A window starts none
    /// of those by itself either: it is told that nothing comes back, and the user can still press Run again.
    /// </summary>
    internal Func<Func<LedgerDecision, bool>>? MayStillRun { get; set; }

    /// <summary>
    /// Set by the server: waits, briefly, until the daemon that cut a record off (its instance id) is gone. A window asks once
    /// and takes "nothing comes back" as the last word, so an answer is not given in the moment before that is known.
    /// </summary>
    internal Func<string?, CancellationToken, Task>? WhenGone { get; set; }

    /// <summary>Waits as <see cref="WhenGone"/> says for the records among <paramref name="ids"/>.</summary>
    public async Task WhenGoneAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        if (WhenGone is not { } gone) return;
        foreach (var cut in ids.Take(ProgramResumeStore.MaxAsked).Select(id => Peek(id)?.Cut).OfType<string>().Distinct().ToList())
            await gone(cut, ct).ConfigureAwait(false);
    }

    /// <summary>The same for a request's <c>resumeFor</c>.</summary>
    public Task WhenGoneAsync(JsonElement? asked, CancellationToken ct) => WhenGoneAsync(Asked(asked) ?? [], ct);

    /// <summary>The <c>continuable</c> answer for the ids a client asks about: only those a previous daemon recorded.</summary>
    public Dictionary<string, object>? Wire(IEnumerable<string>? ids)
    {
        if (ids is null) return null;
        Dictionary<string, object>? wire = null;
        var mayRun = MayStillRun?.Invoke(); // before the records are read, as the server's own look does
        foreach (var id in ids.Take(ProgramResumeStore.MaxAsked))
            if (Peek(id) is { } decision)
                (wire ??= new(StringComparer.Ordinal))[id] = (mayRun?.Invoke(decision) != true ? decision
                    : decision with { Restart = false, Continue = false, Ready = false, Why = "may-still-run" }).Wire();
        return wire;
    }

    /// <summary>The <c>continuable</c> answer for a request's <c>resumeFor</c> (an array of ids), or null when not asked.</summary>
    public Dictionary<string, object>? Wire(JsonElement? asked) => Wire(Asked(asked));

    /// <summary>The ids of a <c>resumeFor</c>, bounded, or null when it names none.</summary>
    internal static IReadOnlyList<string>? Asked(JsonElement? asked) =>
        asked is { ValueKind: JsonValueKind.Array } ids
            ? ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                .Where(id => id.Length is > 0 and <= 256).Take(ProgramResumeStore.MaxAsked).ToList()
            : null;

    /// <summary>
    /// A restart names the record it continues: the record is taken (once — a second spawn naming it finds nothing)
    /// and its decision returned. Null when there is none to take. A line that resumes an agent in the shell isn't typed
    /// yet: it stays recorded in the same write, as held by <paramref name="heldBy"/>, until <see cref="Release"/>.
    /// <paramref name="heldByShell"/>: that terminal only opened a shell (<see cref="PlainShell"/>), so it may be opened again by itself.
    /// </summary>
    public LedgerDecision? Take(string processId, string? heldBy = null, bool autoContinueOff = false, bool heldByShell = false)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(processId, out var e) || e.Cut == _instanceId) return null;
            var decision = Decide(processId, e);
            entries.Remove(processId);
            if (heldBy is not null && (e.ShellResume is { Count: > 0 } || e.Then is not null))
                entries[heldBy] = new Entry
                {
                    Cut = _instanceId, Boot = _boot, Held = true, Action = e.Action, Agent = e.Agent, RecordedAt = _time.GetUtcNow(),
                    State = autoContinueOff ? ActivityClassifier.Idle : e.State,
                    Back = heldByShell ? ComesBack.Shell : ComesBack.No, ShellResume = e.ShellResume, ResumeByHand = true, Then = autoContinueOff ? e.Then?.NotContinued() : e.Then, Cwd = e.Cwd,
                };
            Save(entries);
            ServerLog.Log($"shutdownLedger: {processId} taken by its restart: continue={decision.Continue} ({decision.Why})");
            return decision;
        }
    }

    /// <summary>
    /// A taken record whose resume line was never typed goes back under its own id: a restart of the lost terminal can
    /// still take it. False when this daemon is going and has recorded <paramref name="runningAs"/>, the terminal that held
    /// the line, for its successor: that record carries it. The record of a stop that may still be cancelled loses the line.
    /// A line only the user may type now (<paramref name="byHand"/>: part of it may be in a terminal) is that in both records.
    /// </summary>
    public bool PutBack(LedgerDecision decision, IReadOnlyList<string> shellResume, string runningAs, bool byHand)
    {
        lock (_gate)
        {
            var entries = Load();
            if (byHand && MarkByHand(entries, runningAs, shellResume, true)) Save(entries);
            var own = OwnRecord(entries, runningAs);
            var lost = new Entry
            {
                Cut = decision.Cut, Action = decision.Action, Agent = decision.Agent, RecordedAt = _time.GetUtcNow(),
                State = decision.Continue ? ActivityClassifier.Working : ActivityClassifier.Idle,
                Back = decision.Back, ShellResume = [.. shellResume], ResumeByHand = byHand ? true : null, Then = decision.Then, Cwd = decision.Cwd,
            };
            if (own is not null && _handover is null && _leaving && IsOwnCut(own) && (own.ShellResume is { Count: > 0 } || own.Then is not null))
            {
                _givenUp[runningAs] = (decision.ProcessId, lost);
                return false;
            }
            // Whether that record stays is not decided yet, by the stop or by the hand-over: the line is in this one alone.
            LoseLine(entries, runningAs, lost);
            if (own is not null && IsHeldHere(own)) entries.Remove(runningAs);
            NoLongerHeld(runningAs);
            entries.TryAdd(decision.ProcessId, lost);
            Trim(entries);
            Save(entries);
            return true;
        }
    }

    /// <summary>
    /// An announced stop has the line of <paramref name="runningAs"/> on record, and that line is being typed: by hand
    /// from before its first byte, so a daemon that dies part way leaves it to the user. Not any more once it was refused
    /// whole, or typed whole: then its agent runs there and is what comes back.
    /// </summary>
    public void Typing(string runningAs, IReadOnlyList<string> shellResume, bool byHand)
    {
        lock (_gate)
        {
            var entries = Load();
            if (MarkByHand(entries, runningAs, shellResume, byHand)) Save(entries);
        }
    }

    /// <summary>True when this daemon's record of a stop has that very line and said otherwise.</summary>
    private bool MarkByHand(Dictionary<string, Entry> entries, string runningAs, IReadOnlyList<string> shellResume, bool byHand)
    {
        var changed = false;
        foreach (var own in CutCopies(entries, runningAs))
        {
            if (own.ShellResume?.SequenceEqual(shellResume) != true || own.ResumeByHand == true == byHand) continue;
            own.ResumeByHand = byHand ? true : null;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// The line a running terminal still holds, on disk while it is held: a daemon that dies without a word leaves it to
    /// the next one. Asked at every look, written only when it isn't there or is getting old. A stop's own record stands:
    /// a line typed during its grace period runs there, and is what the next daemon brings back.
    /// </summary>
    public void Hold(string runningAs, HeldShellResume held, bool shell, bool replace = false)
    {
        lock (_gate)
        {
            if (held.IsOver) return;
            var entries = Load();
            if (replace) NoLongerHeld(runningAs); // the one before it was typed
            var now = _time.GetUtcNow();
            if (entries.TryGetValue(runningAs, out var had) && had.Cut == _instanceId
                && (had.Held != true || !replace && now - had.RecordedAt < HeldRefresh)) return;
            entries[runningAs] = new Entry
            {
                Cut = _instanceId, Boot = _boot, Held = true, Action = held.Decision.Action, Agent = held.Agent, RecordedAt = now,
                State = held.Decision.Continue ? ActivityClassifier.Working : ActivityClassifier.Idle,
                Back = shell ? ComesBack.Shell : ComesBack.No, ShellResume = [.. held.Argv], ResumeByHand = true, Then = held.Decision.Then, Cwd = held.Decision.Cwd,
            };
            Trim(entries);
            Save(entries);
        }
    }

    private static readonly TimeSpan HeldRefresh = TimeSpan.FromHours(1);

    /// <summary>Nothing is held for this terminal any more: the line was typed. An announced stop's own record stands, as in <see cref="Hold"/>.</summary>
    public void Release(string runningAs)
    {
        lock (_gate)
        {
            var entries = Load();
            NoLongerHeld(runningAs);
            if (!entries.TryGetValue(runningAs, out var had) || !IsHeldHere(had)) return;
            entries.Remove(runningAs);
            Save(entries);
        }
    }

    /// <summary>The line a daemon that died held for a terminal this one took over still running. It stays recorded, as held here.</summary>
    public LedgerDecision? TakeHeld(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(processId, out var e) || e.Held != true || e.Cut == _instanceId) return null;
            var decision = Decide(processId, e);
            (e.Cut, e.RecordedAt) = (_instanceId, _time.GetUtcNow());
            Save(entries);
            return decision;
        }
    }

    /// <summary>
    /// The rule, in one place. Restart: on, and something that comes back (<see cref="ComesBack"/>). Continue: an agent that was not idle at the
    /// announcement — working, waiting on the user, or unknown.
    /// </summary>
    private LedgerDecision Decide(string processId, Entry e)
    {
        var agent = e.Agent is not null;
        var idle = e.State == ActivityClassifier.Idle;
        // An orderly end can also be the computer's: it tells every program to go. The user then comes back hours later, and a
        // command that was safe to repeat a second after a replace is not. Only a conversation opens again, with nothing sent.
        // Where the sign-in alone changed, an announced replace is still one (an installer run as administrator).
        var restarted = BootIdentity.CauseOf(e.Boot, _boot) == LossCauses.Machine
            || e.Action != ShutdownPlanner.ActionReplace && BootIdentity.EndedEverything(e.Boot, _boot);
        var chat = e.Kind == LedgerKinds.Acp || e.Chat == true;
        var back = e.Back ?? ComesBack.ForOlderRecord(e);
        var restart = AutoRestart && e.NoRerun is null && back != ComesBack.No && (chat || !restarted);
        var cont = agent && !idle && !restarted;
        var why = !AutoRestart ? "auto-restart-off"
            : restarted ? "computer-restarted"
            : e.NoRerun is not null ? e.NoRerun switch
            {
                "once" => "run-once",
                EndsWithParentReason => "ends-with-parent",
                TooLargeReason => TooLargeReason,
                _ => "not-rerunnable",
            }
            : back == ComesBack.No ? agent ? "conversation-unknown" : "not-run-again"
            : !agent ? "cut-off"
            : idle ? "agent-was-idle"
            : e.State == ActivityClassifier.Working ? "agent-was-working"
            : e.State == ActivityClassifier.NeedsInput ? "agent-was-waiting"
            : "agent-state-unknown";
        return new LedgerDecision(processId, restart, cont, why, e.Cut, e.Action)
        {
            Kind = e.Kind ?? LedgerKinds.Terminal,
            Agent = e.Agent,
            Back = back,
            At = e.RecordedAt,
            Told = e.Told == true,
            Relaunch = e.Relaunch,
            Attempt = e.Attempt ?? 1,
            PriorOperationIds = e.PriorOperationIds ?? [],
            RunOnce = e.Once == true,
            EndsWithParent = e.EndsWithParent == true,
            ReportTo = e.ReportTo,
            StartedAs = e.StartedAs,
            ShellResume = e.ShellResume,
            ResumeByHand = e.ResumeByHand == true || restarted,
            ComputerRestarted = restarted,
            Then = e.Then,
            ShellResumeWhy = e.ShellResumeWhy,
            Cwd = e.Cwd,
            Ready = restart && agent && (idle || restarted) && e.Resumable == true,
        };
    }

    private const string EndsWithParentReason = "ends-with-parent";
    internal const string TooLargeReason = "start-too-large";
    /// <summary>The largest spawn kept for a daemon re-run (an operation's params, its task text included).</summary>
    internal const int MaxRelaunchChars = 64 * 1024;
    internal const int MaxPriorOperationIds = 8;
    /// <summary>The longest directory kept for a restart (a path, not a document).</summary>
    internal const int MaxCwdChars = 4096;

    /// <summary>
    /// Why this must not run again whatever its starter asked, or null. A resumed conversation runs nothing again.
    /// Otherwise: it said so (<c>once</c>), it ends with a parent that is gone, or its line matches a not-re-runnable
    /// pattern (<see cref="RerunPolicy"/>).
    /// </summary>
    private string? NoRerunOf(LedgerTerminal t, string back) =>
        back == ComesBack.Conversation || ComesBack.IsChat(t) ? null
        : t.RunOnce ? "once"
        : t.EndsWithParent && t.Relaunch is not null ? EndsWithParentReason
        : RerunPolicy.NotRerunnable(t.CommandLine, ExtraNoRerun ?? Environment.GetEnvironmentVariable(RerunPolicy.ExtraEnvVar));

    private static string NoRerunWords(string noRerun) => noRerun switch
    {
        "once" => "once",
        EndsWithParentReason => "ends with its parent",
        TooLargeReason => "its start is too large to keep",
        _ => "matches '" + noRerun + "'",
    };

    /// <summary>
    /// A resumed agent chat names its conversation (<c>acp.create {resumeAgentSessionId}</c>): the record a previous daemon kept for that conversation is taken, once. Null when none.
    /// </summary>
    public LedgerDecision? TakeConversation(string conversationKey)
    {
        if (string.IsNullOrEmpty(conversationKey)) return null;
        string? id;
        lock (_gate)
            id = Load().Where(e => e.Value.Cut != _instanceId && e.Value.Conversation == conversationKey)
                .OrderByDescending(e => e.Value.RecordedAt).Select(e => e.Key).FirstOrDefault();
        return id is null ? null : Take(id);
    }

    /// <summary>The user closed what an earlier server recorded here: it does not come back, so nothing says any more that it can.</summary>
    public void Forget(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(processId, out var e) || e.Cut == _instanceId || !entries.Remove(processId)) return;
            Save(entries);
        }
        ServerLog.Log($"shutdownLedger: dropped {processId}: the user closed it");
    }

    /// <summary>
    /// This server took the terminal over from its host: the stop that recorded it never ended it (its server died first). It was
    /// not cut off, so its record goes. A line it still holds stays (<see cref="TakeHeld"/>).
    /// </summary>
    public void DropTakenOver(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(processId, out var e) || e.Cut == _instanceId || e.Held == true) return;
            entries.Remove(processId);
            Save(entries);
        }
        ServerLog.Log($"shutdownLedger: dropped {processId}: it was taken over, the stop that recorded it never ended it");
    }

    /// <summary>The operations a previous daemon recorded with their spawn: run again, or said to be cut off (<see cref="OperationRelaunch"/>).</summary>
    public IReadOnlyList<LedgerDecision> PendingRelaunches()
    {
        lock (_gate)
            return Load().Where(e => e.Value.Cut != _instanceId && e.Value.Relaunch is not null && !_handedHere.Contains(e.Key))
                .OrderBy(e => e.Value.RecordedAt).Select(e => Decide(e.Key, e.Value)).ToList();
    }

    /// <summary>The terminals an earlier server cut off that open again as a shell: what they showed is still wanted (<see cref="RestartScreens"/>).</summary>
    public IReadOnlyCollection<string> ShellsToOpenAgain()
    {
        lock (_gate)
            return [.. Load().Where(e => e.Value.Cut != _instanceId && Decide(e.Key, e.Value).Back == ComesBack.Shell).Select(e => e.Key)];
    }

    /// <summary>These operations were announced as cut off; a later server says so when asked, without announcing it again.</summary>
    public void Told(IEnumerable<string> processIds)
    {
        lock (_gate)
        {
            var entries = Load();
            var changed = false;
            foreach (var id in processIds)
                if (entries.TryGetValue(id, out var e) && e.Told != true) { e.Told = true; changed = true; }
            if (changed) Save(entries);
        }
    }

    /// <summary>How long after a daemon starts the records it has not seen taken are reported (<see cref="ReportUntaken"/>).</summary>
    internal static readonly TimeSpan UntakenReportAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Logs every record a previous daemon left that nothing has taken yet, each with the reason. Called once,
    /// <see cref="UntakenReportAfter"/> after this daemon started: by then every window that was going to restart
    /// what it shows has done so, and a record still here is a terminal that did not come back by itself. The records
    /// stay (a window that opens later may still restart them) until taken or expired. Returns how many were reported.
    /// </summary>
    public int ReportUntaken()
    {
        List<KeyValuePair<string, Entry>> untaken;
        lock (_gate) untaken = Load().Where(e => e.Value.Cut != _instanceId).OrderBy(e => e.Value.RecordedAt).ToList();
        foreach (var (id, e) in untaken)
            ServerLog.Log($"shutdownLedger: {id} not taken {UntakenReportAfter.TotalMinutes:0} min after this server started: {UntakenWhy(id, e)}");
        return untaken.Count;
    }

    /// <summary>Why a record was never taken, in words, for the log: what its decision was and who was to act on it.</summary>
    private string UntakenWhy(string id, Entry e)
    {
        var d = Decide(id, e);
        var what = $"kind={d.Kind} state={e.State} agent={e.Agent ?? "-"}";
        if (!d.Restart) return $"{what}; not started again by rule ({d.Why}), so only a press of Run again or Resume brings it back";
        if (d.Relaunch is not null) return $"{what}; the daemon's own re-run of it did not happen";
        return d.Kind == LedgerKinds.Terminal
            ? $"{what}; restartable ({d.Why}) but no window restarted it — no window has verified the desktop that records it (none open, or it was not restored)"
            : $"{what}; restartable ({d.Why}) but nothing resumed it";
    }

    // ---- storage -------------------------------------------------------------------------------------------------

    private void Trim(Dictionary<string, Entry> entries)
    {
        while (entries.Count > MaxEntries)
            entries.Remove(entries.MinBy(kv => (IsHeldHere(kv.Value), kv.Value.RecordedAt)).Key); // a line still held goes last
    }

    /// <summary>As it is on disk: during a hand-over the next daemon can have written it.</summary>
    private Dictionary<string, Entry> Reload() => Load(again: true);

    /// <param name="again">Read it even when it was read before. Always so during a hand-over (<see cref="Reload"/>).</param>
    private Dictionary<string, Entry> Load(bool again = false)
    {
        if (_entries is null || again || _handover is not null)
        {
            if (_entries is null) RemoveLeftovers();
            try
            {
                _entries = File.Exists(_path)
                    ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? new(StringComparer.Ordinal)
                    : new(StringComparer.Ordinal);
                _entries = new Dictionary<string, Entry>(_entries.Where(e => e.Value.Cut is { Length: > 0 }), StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                // Known from before, it is not empty: saved as such, every record in it would go.
                ServerLog.Log($"shutdownLedger: unreadable ({ex.GetType().Name}); " + (_entries is null ? "starting empty" : "going on with what was read before"));
                _entries ??= new(StringComparer.Ordinal);
            }
        }
        var now = _time.GetUtcNow();
        var expired = _entries.Where(e => now - e.Value.RecordedAt > Ttl && !IsHeldHere(e.Value)).ToList();
        if (expired.Count > 0)
        {
            foreach (var (id, e) in expired)
            {
                _entries.Remove(id);
                ServerLog.Log($"shutdownLedger: {id} expired unclaimed after {Ttl.TotalHours:0}h: {UntakenWhy(id, e)}");
            }
            Save(_entries);
        }
        return _entries;
    }

    /// <summary>What a daemon killed while it saved left behind. A save takes no hour, so one still under way is left alone.</summary>
    private void RemoveLeftovers()
    {
        try
        {
            if (Path.GetDirectoryName(_path) is not { } dir || !Directory.Exists(dir)) return;
            foreach (var left in Directory.EnumerateFiles(dir, Path.GetFileName(_path) + ".*.tmp"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(left) > TimeSpan.FromHours(1)) File.Delete(left);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"shutdownLedger: an unfinished save was not removed ({ex.GetType().Name})");
        }
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        if (_handedOn) return;
        if (_handover is { } open)
            foreach (var (id, e) in entries)
                if (IsOwnCut(e)) open.Written[id] = e;
        // Its own: during a hand-over the next daemon saves too.
        var tmp = $"{_path}.{Environment.ProcessId}.tmp";
        try
        {
            if (entries.Count == 0)
            {
                if (File.Exists(_path)) File.Delete(_path);
                _saveProblem = null;
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries);
                stream.Flush(flushToDisk: true);
            }
            SharedFile.Replace(tmp, _path);
            _saveProblem = null;
        }
        catch (Exception ex)
        {
            // A stop goes on without it, which costs the automatic restart: the tombstones still offer Restart. An upgrade does not (HandOver).
            _saveProblem = ChatQueueService.ProblemOf(ex);
            ServerLog.Log($"shutdownLedger: not saved ({ex.GetType().Name}): {_saveProblem}");
            try { File.Delete(tmp); } catch { }
        }
    }

    internal sealed class Entry
    {
        public string Cut { get; set; } = "";
        /// <summary>The start of the computer it was recorded in. Absent in a record of an older daemon.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BootIdentity? Boot { get; set; }
        public string Action { get; set; } = ShutdownPlanner.ActionReplace;
        public string State { get; set; } = ActivityClassifier.Unknown;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Agent { get; set; }
        /// <summary>What a restart would be (<see cref="ComesBack"/>); null in a record of a server from before that rule.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Back { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NoRerun { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Told { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Kind { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Conversation { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Relaunch { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Attempt { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? PriorOperationIds { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Once { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? EndsWithParent { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReportTo { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedAs { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? ShellResume { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ShellResumeWhy { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ResumeByHand { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HandedShellResume? Then { get; set; }
        /// <summary>Not cut off: a running terminal's line that is not typed yet, kept in case the daemon goes without a word.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Held { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Cwd { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Chat { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Resumable { get; set; }

        public Entry Copy() => (Entry)MemberwiseClone();
    }
}

/// <summary>
/// The continuation of an agent chat a stop or replace cut off (<c>/acp</c>). The window brings a
/// recovered chat back through its Resume (<c>acp.create {resumeAgentSessionId}</c>),
/// and the resume names the conversation the ledger recorded the chat under: the record is taken there, once, and a
/// chat that was working or waiting on the user gets the continuation as its first prompt — sent by the daemon once
/// the resumed session is up, which is when it is idle. A chat that was done is resumed and left alone.
/// </summary>
internal static class ChatContinuation
{
    /// <summary>The prompt to send, or null (no record, or the chat was idle at the announcement). Logged either way.</summary>
    internal static string? Take(ShutdownLedger? ledger, string kind, string? agentSessionId)
    {
        if (ledger is null || string.IsNullOrEmpty(agentSessionId) || agentSessionId.Length > 256) return null;
        if (ledger.TakeConversation(LedgerKinds.Conversation(kind, agentSessionId)) is not { } decision) return null;
        if (!decision.Continue)
        {
            ServerLog.Log($"chatContinuation: {decision.ProcessId} resumed, not continued: {decision.Why}");
            return null;
        }
        ServerLog.Log($"chatContinuation: {decision.ProcessId} resumed and continued ({decision.Why})");
        return ProcessRpcHandler.ContinueText(decision.Action);
    }
}
