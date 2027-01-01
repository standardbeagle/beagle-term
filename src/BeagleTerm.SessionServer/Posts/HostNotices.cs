using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The daemon's own notices about its host (a shutdown it plans, a live upgrade it came from, a notification it had no
/// room for), posted to the host's queue (<see cref="Post.HostProjectKey"/>, <see cref="Post.HostScope"/>) with a
/// demand that says where the window shows each. The daemon decides what each notice is and when it ends; the window
/// renders the post feed and keeps no handler of its own for them. They used to be the window's: it toasted
/// <c>sm:server-busy</c> and its own sighting of an upgrade, so a window that was away heard of neither, and every
/// window decided for itself what the news was worth.
///
/// <para>Each notice has one key (<see cref="Post.Key"/> de-duplicates), so a repeat updates it in place.</para>
/// </summary>
internal sealed class HostNotices
{
    internal const string Category = "beagleterm.server";
    internal const string ShutdownKey = "beagleterm.server.shutdown";
    internal const string UpgradedKey = "beagleterm.server.upgraded";
    internal const string BusyKeyPrefix = "beagleterm.server.busy.";
    internal const string LeftoversReapedKey = "beagleterm.server.leftovers.reaped";
    internal const string LeftoversFoundKey = "beagleterm.server.leftovers.found";

    internal const string MailGivenUpKey = "beagleterm.server.mail.given-up";
    internal const string GivenKeyPrefix = "beagleterm.server.given.";
    internal const string SameIdKey = "beagleterm.server.mail.same-id";
    internal const string AddonKeyPrefix = "beagleterm.server.addon.";
    /// <summary>The same for a service.</summary>
    internal const string ServiceKeyPrefix = "beagleterm.server.service.";
    /// <summary>What an add-on's notice is about, before its name in the key: a name can never be read as another kind.</summary>
    internal const string AddonState = "state.", AddonAdded = "added.", ServiceLeak = "leak.";

    internal const string JobLeftKeyPrefix = "beagleterm.server.job.";

    internal const string TerminalHostKey = "beagleterm.server.terminal-host";
    internal const string DesktopsReplacedKeyPrefix = "beagleterm.server.desktops.replaced.";
    internal const string DesktopsDamagedKey = "beagleterm.server.desktops.damaged";

    internal const string DataOnShareKey = "beagleterm.server.data.on-share";

    internal const string ChoicesKey = "beagleterm.server.choices";
    /// <summary>Its own: a later choice that is saved after all takes the other one back, and must not take this along.</summary>
    internal const string ChoicesLostKey = "beagleterm.server.choices.lost";

    internal const string ActNewId = "new-id";
    internal const string ActKeepId = "keep-id";

    internal const string AgentSetupKeyPrefix = "beagleterm.server.agent-setup.";
    internal const string ActSetUp = "set-up", ActNotNow = "not-now", ActNever = "never";

    internal const string ActNow = "now";
    internal const string ActIdle = "idle";
    internal const string ActCancel = "cancel";

    /// <summary>"Replace anyway", for one question: a press on an earlier one names an action this notice does not have.</summary>
    internal static string ActGoOn(UnsavedQuestion question) => $"go-on-{question.Number}";

    /// <summary>A busy daemon refuses many notifications in a row: one write per method this often, at most.</summary>
    internal static readonly TimeSpan BusyEvery = TimeSpan.FromSeconds(10);

    /// <summary>Methods remembered for <see cref="BusyEvery"/>; a method name comes from a client, so the set is bounded.</summary>
    internal const int MaxBusyMethods = 32;

    private readonly PostStore _store;
    private readonly TimeProvider _time;
    private readonly string _hostName;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _busyAt = new(StringComparer.Ordinal);
    private ShutdownNotice? _plan;

    public HostNotices(PostStore store, TimeProvider? time = null, string? hostName = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        _hostName = hostName ?? PostRpcHandler.HostName();
    }

    /// <summary>What a button on the shutdown notice does: the planner's choice for the plan it names (action, plan id).</summary>
    public Func<string, ShutdownNotice, Task>? ShutdownChoice { get; set; }

    /// <summary>
    /// A shutdown plan began, changed or ended. Pending with a deadline: the user decides (now, when idle, cancel).
    /// Pending until idle: nothing left to decide, so it is ambient. Proceeding or cancelled: the notice is taken back.
    /// </summary>
    public void Shutdown(ShutdownNotice notice)
    {
        lock (_lock)
        {
            if (notice.State != ShutdownPlanner.StatePending)
            {
                if (_plan is not null && _plan.Id != notice.Id) return;
                _plan = null;
            }
            else _plan = notice;
        }
        if (notice.State != ShutdownPlanner.StatePending) { Withdraw(ShutdownKey); return; }

        if (notice.Question is { } question) { AskUnsaved(question); return; }

        var replace = notice.Action == ShutdownPlanner.ActionReplace;
        var what = replace ? (notice.Live ? "upgraded" : "replaced") : "stopped";
        var title = $"Session server will be {what}";
        var body = $"The session server on {_hostName} will be {what}: {notice.Reason}.";
        if (notice.UntilIdle) body += " It waits until no terminal is working or waiting on you.";
        else if (replace && notice.Live) body += " Your terminals keep running on the new server.";
        else body += " Terminals still working are given until the deadline.";
        var actions = new List<PostAction>();
        if (!notice.UntilIdle)
        {
            actions.Add(new PostAction(ActNow, replace ? "Replace now" : "Stop now", "event"));
            if (replace) actions.Add(new PostAction(ActIdle, "When idle", "event"));
            actions.Add(new PostAction(ActCancel, "Cancel", "event"));
        }
        Write(ShutdownKey, "warning", notice.UntilIdle ? "ambient" : "decide", title, body, actions);
    }

    /// <summary>
    /// At start: a plan lives only in its daemon's memory, so a shutdown notice a previous daemon left in the queue is
    /// about a plan that is over. So is every console prompt it posted: a prompt is its command's, and the command died
    /// with that daemon — left in the queue, a phone would draw a prompt nobody can read back or answer.
    /// </summary>
    public void ClearStale()
    {
        WithdrawStalePrompts();
        WithdrawLeftoverQuestion();
        lock (_lock) if (_plan is not null) return;
        Withdraw(ShutdownKey);
    }

    private void WithdrawStalePrompts()
    {
        try
        {
            var ids = _store.List(Post.HostProjectKey, filter: p => p.InQueue && PromptIdOf(p) is not null).Select(p => p.Id).ToList();
            if (ids.Count > 0) _store.Dismiss(ids, null, reason: "withdrawn");
        }
        catch (Exception ex) { ServerLog.Log($"stale prompt notices were not withdrawn: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// This daemon handed its terminals to a newer build, and the handover cut some things off (<paramref name="cut"/>:
    /// one line per kind, <see cref="BeagleTerm.Utilities.UpgradeImpact.Phrases(bool)"/> in the past tense). An upgrade
    /// that cut NOTHING off is never posted: the window's host tag shows it, and that is all (LiveUpgradePolicy). What
    /// was cut has no decision left at the host: each pane that held one marks it with Restart, and an agent chat comes
    /// back with its conversation. So this is an outcome to read, not a question.
    /// </summary>
    public void UpgradedWithCuts(IReadOnlyList<string> cut)
    {
        if (cut.Count == 0) return;
        Write(UpgradedKey, "warning", "outcome", "Session server upgraded — some work restarted",
            $"The session server on {_hostName} was upgraded live; the terminals that could move kept running. Not carried over: "
            + string.Join("; ", cut) + ". Each pane that held one offers Restart.",
            []);
    }

    /// <summary>
    /// The daemon dropped a notification for lack of room (<c>server.busy</c>): lost live state, a keystroke or a
    /// permission answer, that the user has to repeat. One notice per method, written at most every <see cref="BusyEvery"/>.
    /// </summary>
    public bool Busy(string method)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_busyAt.TryGetValue(method, out var last) && now - last < BusyEvery) return false;
            if (_busyAt.Count >= MaxBusyMethods && !_busyAt.ContainsKey(method)) _busyAt.Clear();
            _busyAt[method] = now;
        }
        Write(BusyKeyPrefix + method, "warning", "blocked", "Server busy",
            $"The session server on {_hostName} was too busy and dropped a `{method}` — repeat what it carried (for example, answer the prompt again).",
            []);
        return true;
    }

    internal const string PromptKeyPrefix = "beagleterm.server.prompt.";

    /// <summary>
    /// A console command has been waiting on a prompt (<see cref="ConsolePromptBroker.NoticeAfter"/>): said where every
    /// device sees what waits on the user — a paired phone included. This post is the prompt's record in the shared
    /// model: its key names the prompt (<see cref="PromptKeyPrefix"/> + id), the phone reads what is asked from the
    /// daemon by that id (<c>sm.promptGet</c>) and answers it there (<c>sm.promptAnswer</c>), and whichever client
    /// answers first takes it out of every queue (<see cref="PromptClosed"/>). The post names what is asked, never an
    /// answer: an answer goes to the daemon's prompt, never into a post, so a secret is never stored or pushed.
    /// </summary>
    public void PromptWaiting(string promptId, string question)
    {
        var what = string.IsNullOrWhiteSpace(question) ? "for input" : $"“{Trim(question, 120)}”";
        Write(PromptKeyPrefix + promptId, "info", "blocked", "PowerShell is waiting for input",
            $"A command in a PowerShell console on {_hostName} is asking {what}. Answer it here, or in the command's block on the desktop.",
            []);
    }

    /// <summary>Whether a post says that an add-on or a service does not work: it is taken back when the add-on works again.</summary>
    internal static bool IsAddonFault(Post post) =>
        IsOurs(post) && (post.Key?.StartsWith(AddonKeyPrefix + AddonState, StringComparison.Ordinal) == true
            || post.Key?.StartsWith(ServiceKeyPrefix + AddonState, StringComparison.Ordinal) == true);

    /// <summary>The prompt id a prompt notice's key names, or null for any other post.</summary>
    internal static string? PromptIdOf(Post post) =>
        IsOurs(post) && post.Key is { } key && key.StartsWith(PromptKeyPrefix, StringComparison.Ordinal)
            ? key[PromptKeyPrefix.Length..] : null;

    /// <summary>
    /// The prompt ended: its notice is taken back. Answered or cancelled by the user, it is first resolved as
    /// <c>answered</c> on the client they used (<paramref name="on"/>), so every client's record says where.
    /// </summary>
    public void PromptClosed(string promptId, ConsolePromptBroker.Outcome outcome = ConsolePromptBroker.Outcome.Stopped,
        string? on = null)
    {
        var key = PromptKeyPrefix + promptId;
        if (outcome is ConsolePromptBroker.Outcome.Answered or ConsolePromptBroker.Outcome.Cancelled)
        {
            try
            {
                using var _ = PostStore.ActAs(on);
                var ids = _store.List(Post.HostProjectKey, filter: p => IsOurs(p) && p.Key == key && p.InQueue).Select(p => p.Id).ToList();
                if (ids.Count > 0) _store.Resolve(ids, "answered");
            }
            catch (Exception ex) { ServerLog.Log($"host notice {key} was not resolved: {ex.GetType().Name}"); }
        }
        Withdraw(key);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>
    /// The daemon ended leftover processes of its own terminals' agents (<see cref="Leftovers.LeftoverWatch"/>): an outcome
    /// to read, updated in place, never a question. <paramref name="lines"/> names each (pid, command, whose, why).
    /// </summary>
    public void LeftoversReaped(int total, long bytes, IReadOnlyList<string> lines)
    {
        if (total <= 0) return;
        var mb = bytes / (1024.0 * 1024.0);
        Write(LeftoversReapedKey, "info", "ambient", $"Cleaned up {total} leftover process{(total == 1 ? "" : "es")}",
            $"The session server on {_hostName} ended {total} process{(total == 1 ? "" : "es")} ({mb:0.#} MB) that its "
            + "terminals and their agents left behind. `bctl procs leftover` lists them. Latest:\n"
            + string.Join("\n", lines.Take(8).Select(l => "- " + l)), []);
    }

    /// <summary>
    /// Servers before 31 December 2026 asked Clean up / Keep about processes they could not judge. One that ends in a live upgrade
    /// leaves its question up, and what it lists may be the sessions its successor took over.
    /// </summary>
    public void WithdrawLeftoverQuestion() => Withdraw(LeftoversFoundKey);

    internal const string BranchesKeyPrefix = "beagleterm.server.branches.";

    /// <summary>
    /// A branch of a project was left with work that is not merged (<see cref="Branches.BranchLedger"/>): one notice for each project, which
    /// says all of them. <paramref name="news"/>: those the user has not heard of; with none it is only brought up to date.
    /// </summary>
    /// <param name="lacking">What they lack: "not on main", say.</param>
    public void BranchesLeft(string project, string name, IReadOnlyList<string> left, string lacking, IReadOnlyList<string> news)
    {
        var key = BranchesKeyPrefix + project;
        if (left.Count == 0) { Withdraw(key); return; }
        var title = left.Count == 1 ? $"{name}: work was left on a branch" : $"{name}: work was left on {left.Count} branches";
        var body = $"{char.ToUpperInvariant(lacking[0])}{lacking[1..]}, and nobody works on it: {string.Join(", ", left.Take(8))}{(left.Count > 8 ? $" and {left.Count - 8} more" : "")}.\n\n"
            + "Nothing new starts in this project until each is merged or dropped. Projects lists them, with \"Merge it\" and \"Drop it\".";
        if (news.Count > 0) Write(key, "warning", "outcome", title, body, []);
        else Amend(key, title, body);
    }

    internal const string ClaudeAccountKey = "beagleterm.server.claude-account";
    internal const string ActSwitchClaude = "switch-claude";

    /// <summary>Asks the user's window to switch; false when none is attached.</summary>
    public Func<bool>? ClaudeSwitch { get; set; }
    private (string Title, string Body, string Button)? _claudeLow;

    /// <summary>
    /// A Claude account is running out (docs/features/claude-accounts.md). The window backend words it; posted here so the
    /// Inbox and a paired phone have it. Its button opens the sign-in page on the computer: the notice says so.
    /// </summary>
    public void ClaudeAccountLow((string Title, string Body, string Button)? notice)
    {
        lock (_lock)
        {
            if (notice is not null && _claudeLow == notice) return;
            _claudeLow = notice;
        }
        if (notice is not { } n) { Withdraw(ClaudeAccountKey); return; }
        Write(ClaudeAccountKey, "warning", "decide", n.Title, n.Body, [new PostAction(ActSwitchClaude, n.Button, "event")]);
    }

    private void ClaudePressed()
    {
        (string Title, string Body, string Button)? low;
        lock (_lock) low = _claudeLow;
        if (ClaudeSwitch?.Invoke() == true || low is not { } n) return;
        Write(ClaudeAccountKey, "warning", "decide", n.Title,
            "BeagleTerm is not open on your computer, so the sign-in page could not be opened there. Open it, then press the button again.\n\n" + n.Body,
            [new PostAction(ActSwitchClaude, n.Button, "event")]);
    }

    private readonly List<string> _givenUp = [];

    /// <summary>
    /// Messages to other hosts waited for 90 days and will not be sent any more. Their senders get a message, and most of those have ended by
    /// now, so the user is told as well: one notice, updated in place, with the latest.
    /// </summary>
    public void MailGivenUp(IReadOnlyList<MessageRpcHandler.GivenUp> messages)
    {
        if (messages.Count == 0) return;
        string body;
        int total;
        lock (_lock)
        {
            foreach (var m in messages)
            {
                var line = $"- {TimeLink.To(m.SentAt)}, {m.From} to {m.To}: {m.Begins}";
                if (!_givenUp.Contains(line)) _givenUp.Add(line);
            }
            total = _givenUp.Count;
            body = $"Messages sent from {_hostName} to terminals on other hosts waited 90 days, and nobody confirmed that they arrived. They will not be sent any more. Latest:\n"
                + string.Join("\n", _givenUp.TakeLast(8));
            if (_givenUp.Count > MaxGivenUp) _givenUp.RemoveRange(0, _givenUp.Count - MaxGivenUp);
        }
        Write(MailGivenUpKey, "warning", "outcome", total == 1 ? "A message was never delivered" : $"{total} messages were never delivered", body, []);
    }

    private const int MaxGivenUp = 500;

    /// <summary>Gives this host an id of its own; false when that could not be saved.</summary>
    public Func<bool>? NewId { get; set; }
    private bool _sameIdAsked;

    /// <summary>
    /// A window is connected to this host and to another machine with the same BeagleTerm id: its disk was copied. Nobody can say which
    /// of the two a message is for, so none goes to or from either, until the user gives one of them its own id. Asked on both, once per
    /// daemon; taken back when the two differ. <paramref name="label"/>: what the window calls it, null when no other has the id.
    /// </summary>
    public void SameId(string? label)
    {
        lock (_lock)
        {
            if (label is not null == _sameIdAsked) return;
            _sameIdAsked = label is not null;
        }
        if (label is null) { Withdraw(SameIdKey); return; }
        Write(SameIdKey, "warning", "decide", "Two machines have the same BeagleTerm id",
            $"{_hostName} and another machine you are connected to share one BeagleTerm id, because a disk was copied (a cloned machine or an exported WSL distro). "
            + $"Messages between hosts wait, to and from both. Press the button on one of the two, best the copy: {_hostName} then gets an id of its own, and what waits is sent.",
            [new PostAction(ActNewId, $"Give {Trim(_hostName, 40)} its own id", "event"), new PostAction(ActKeepId, "Not here", "event")]);
    }

    /// <summary>What a button on an agent's setup card does (the agent, the action): <see cref="Addons.AgentSetupOffer"/>.</summary>
    public Func<string, string, Task>? AgentSetupChoice { get; set; }

    /// <summary>
    /// An agent that reads BeagleTerm's tools only from its own settings runs here for the first time: may they be written there?
    /// The card shows the file and every word that goes into it. False when it could not be posted.
    /// </summary>
    public bool AskAgentSetup(Addons.AgentIntegration agent) =>
        Write(AgentSetupKeyPrefix + agent.Agent, "info", "decide", $"Give {agent.Title} BeagleTerm's tools?",
            $"With them {agent.Title} can ask you questions on cards like this one, show charts and reports, and use the browser panel. "
            + $"It reads them only from its own settings, so BeagleTerm would change a file on {_hostName}.\n\n"
            + $"**Yes** adds this to `{agent.File}`:\n\n```\n{agent.Adds?.TrimEnd()}\n```\n\n"
            + "and puts BeagleTerm's skills in `~/.agents/skills`. A file that was there is kept beside the new one. "
            + $"{agent.Title} has the tools from its next start. Settings > Add-ons takes them out again.",
            [new PostAction(ActSetUp, "Yes", "event"), new PostAction(ActNotNow, "Not now", "event"), new PostAction(ActNever, $"Never for {Trim(agent.Title, 40)}", "event")]);

    /// <summary>It was answered somewhere else, or there is nothing left to ask.</summary>
    public void AgentSetupSettled(string agent) => Withdraw(AgentSetupKeyPrefix + agent);

    public void AgentSetupFailed(string agent, string why) =>
        Write(PressFailedKey, "error", "outcome", $"{AgentCatalog.Find(agent)?.Name ?? agent} was not set up",
            $"BeagleTerm could not add its tools on {_hostName}: {why}\n\nTo try again, run `{CliTool.Name} agents setup --agent {agent}` there.", []);

    /// <summary>A change to an agent's own settings is agreed to at the computer, never from a phone: as the same switch in Settings > Add-ons.</summary>
    internal static string? OnlyOnThisComputer(Post post, string action, Caller caller) =>
        IsOurs(post) && action == ActSetUp && post.Key?.StartsWith(AgentSetupKeyPrefix, StringComparison.Ordinal) == true
            && caller is not { IsLocalWindow: true, ProcessId: null }
            ? "This changes a settings file, so say yes in the BeagleTerm window on your computer." : null;

    /// <summary>A button on one of these notices was pressed. True when it was this daemon's own notice.</summary>
    public bool OnPressed(Post post)
    {
        if (IsOurs(post) && post.Key == ClaudeAccountKey && post.Pressed is not null) { ClaudePressed(); return true; }
        if (IsOurs(post) && post.Key == SameIdKey && post.Pressed is { } idPress)
        {
            if (idPress.ActionId == ActNewId && NewId?.Invoke() == false)
                Write(SameIdKey, "error", "decide", "The new BeagleTerm id could not be saved",
                    $"{_hostName} still has the same id as another machine, and messages between hosts wait. The session server's log says why it could not be saved.",
                    [new PostAction(ActNewId, "Try again", "event"), new PostAction(ActKeepId, "Not here", "event")]);
            return true;
        }
        if (IsOurs(post) && post.Pressed is { } setup && post.Key?.StartsWith(AgentSetupKeyPrefix, StringComparison.Ordinal) == true)
        {
            if (AgentSetupChoice is { } decide)
                _ = Task.Run(async () =>
                {
                    try { await decide(post.Key[AgentSetupKeyPrefix.Length..], setup.ActionId).ConfigureAwait(false); }
                    catch (Exception ex) { PressFailed(post, setup.ActionId, ex); }
                });
            return true;
        }
        if (IsOurs(post) && post.Key == LeftoversFoundKey && post.Pressed is not null) { WithdrawLeftoverQuestion(); return true; }
        if (!IsOurs(post) || post.Key != ShutdownKey || post.Pressed is not { } pressed) return false;
        ShutdownNotice? plan;
        lock (_lock) plan = _plan;
        if (plan is null || ShutdownChoice is not { } choose) return true;
        _ = Task.Run(async () =>
        {
            try { await choose(pressed.ActionId, plan).ConfigureAwait(false); }
            catch (Exception ex) { PressFailed(post, pressed.ActionId, ex); }
        });
        return true;
    }

    /// <summary>The plan's question, where a phone sees it too. To wait is to press nothing: the server goes on trying to save.</summary>
    private void AskUnsaved(UnsavedQuestion question)
    {
        const int named = 5;
        var names = string.Join(", ", question.Shells.Take(named).Select(t => t.Cwd is { } cwd ? $"{t.Name} in {cwd}" : t.Name));
        if (question.Shells.Count > named) names += $" and {question.Shells.Count - named} more";
        var again = question.Shells.Count == 1 ? "The shell reopens in the same folder" : "Shells reopen in the same folders";
        Write(ShutdownKey, "warning", "decide", $"{_hostName}: replace the server and lose unsaved output?",
            $"On {_hostName}, BeagleTerm could not save the earlier output of {names}. If you replace the server now, that output is lost. {again}. " +
            (question.CutsWork ? "Work that is still running and cannot move to the new server ends too. " : "") +
            "BeagleTerm keeps trying and replaces the server once the output is saved.",
            [new PostAction(ActGoOn(question), "Replace and lose output", "event"), new PostAction(ActCancel, "Keep older server", "event")]);
    }

    internal const string PressFailedKey = "beagleterm.server.press-failed";

    /// <summary>What a button started failed after the press was accepted: the user is told, not only the log.</summary>
    private void PressFailed(Post post, string actionId, Exception ex)
    {
        ServerLog.Log($"host notice: {post.Key} {actionId} failed: {ex.GetType().Name}");
        var label = post.Actions.FirstOrDefault(a => a.Id == actionId)?.Label ?? actionId;
        Write(PressFailedKey, "error", "outcome", $"\"{label}\" failed",
            $"You pressed \"{label}\" on \"{post.Title}\", and it did not finish ({ex.GetType().Name}). The session server's log on {_hostName} has the time.", []);
    }

    /// <summary>The daemon's own notice: no terminal posted it (a terminal cannot use the reserved prefix).</summary>
    internal static bool IsOurs(Post post) => post.From.ProcessId is null && post.Category == Category;

    /// <summary>
    /// What the user gave for another host did not arrive, or may not have: said once per item, and taken back when it arrived after all
    /// (<paramref name="title"/> is null). False when it could not be written: it is said again.
    /// </summary>
    public bool GivenEnded(string id, string? title, string body)
    {
        if (title is not null) return Write(GivenKeyPrefix + id, "warning", "outcome", title, body, []);
        Withdraw(GivenKeyPrefix + id);
        return true;
    }

    /// <summary>
    /// An add-on cannot run (<see cref="Addons.AddonSupervisor"/>: its command is missing, or it crashed three times in ten
    /// minutes): one notice per add-on, updated in place; a null <paramref name="title"/> takes it back (it runs again, it
    /// was removed, the user started it over). A problem the user must act on, never silent.
    /// </summary>
    public void Addon(string name, string? title, string body, string about = AddonState, string prefix = AddonKeyPrefix, bool amend = false)
    {
        var key = prefix + about + Addons.AddonRules.Key(name);
        if (title is null) { Withdraw(key); return; }
        if (amend) { Amend(key, title, body); return; }
        Write(key, about == ServiceLeak ? "warning" : "error", "outcome", title, body, []);
    }

    /// <summary>What a job left could not be cleared away, and that is our fault. Null: it is gone after all.</summary>
    public void JobLeft(string processId, string name, string? problem)
    {
        var key = JobLeftKeyPrefix + processId;
        if (problem is null) { Withdraw(key); return; }
        Write(key, "warning", "outcome", $"What {name} left could not be cleared away",
            $"BeagleTerm tried {Jobs.JobKeeper.Tries.Count} times: {problem}.\n\nWhen nothing uses it any more, run: bctl op repaired op-{processId}", []);
    }

    /// <summary>What the notice says now; null when it could not be written, so that the next report writes it.</summary>
    private string? _terminalHostSaid;
    /// <summary>The last write failed: the store may hold a post that nobody was shown.</summary>
    private bool _terminalHostUnsaid;

    /// <summary>
    /// New terminals would not survive this server (<see cref="PtyHost.PtyHostTrouble"/>): said once for each cause until they do
    /// again, however many terminals are opened and servers started meanwhile. Null: they do again. It is taken back, a dismissed one
    /// forgotten with it, so the next time is said. One caller at a time (<see cref="PtyHost.PtyHostRouting.ReportTo"/>).
    /// </summary>
    public void TerminalHost(string? trouble)
    {
        if (trouble is null)
        {
            (_terminalHostSaid, _terminalHostUnsaid) = (null, false);
            Withdraw(TerminalHostKey);
        }
        else if (trouble != _terminalHostSaid)
        {
            var already = _terminalHostUnsaid ? false : AlreadySaid(TerminalHostKey, trouble);
            if (already is null) return;
            _terminalHostUnsaid = already is false
                && !Write(TerminalHostKey, "warning", "outcome", "New terminals won't outlive an update or a crash", trouble, [], standing: true);
            _terminalHostSaid = _terminalHostUnsaid ? null : trouble;
        }
    }

    /// <summary>
    /// This server has not looked yet. A previous one's notice may no longer hold, so it is taken back; one the user dismissed
    /// is kept, or the same cause would be said again after every start.
    /// </summary>
    public void TerminalHostNotLooked() => Withdraw(TerminalHostKey, dismissedToo: false);

    /// <summary>
    /// Choices of the user that are not on disk (<see cref="UnsavedChoices"/>): said once until they are, however often a write fails
    /// meanwhile, and again when it is about others or for another reason. None: it is taken back.
    /// </summary>
    /// <param name="keepsTrying">False once another server has the files: what is chosen here is never saved.</param>
    public void ChoicesNotSaved(IReadOnlyList<ChoiceFile> behind, bool keepsTrying)
    {
        if (behind.Count == 0) { Withdraw(ChoicesKey); return; }
        var body = $"BeagleTerm could not save these on {_hostName}: {behind[0].Problem}.\n\n"
            + string.Join("\n", behind.Select(f => ChoiceLine + f.What))
            + (keepsTrying
                ? "\n\nWhat you chose applies now, and BeagleTerm keeps trying to save it. If its session server restarts first, your last change is lost."
                : "\n\nWhat you chose applies only until this session server ends. Choose it again in a new BeagleTerm window.");
        if (AlreadySaid(ChoicesKey, body) is false)
            Write(ChoicesKey, "warning", "outcome", "A choice you made isn't saved yet", body, [], standing: true);
    }

    private const string ChoiceLine = "- ";

    /// <summary>
    /// Once this server serves: a notice that choices were not saved, dismissed or not, was never taken back, so the server before this
    /// one ended with them. What is written here is an outcome to read, and stays until it was.
    /// </summary>
    public void ChoicesMayBeLost()
    {
        Post? left;
        try { left = _store.List(Post.HostProjectKey, filter: p => IsOurs(p) && p.Key == ChoicesKey && p.State != Post.Withdrawn).FirstOrDefault(); }
        catch (Exception ex) { ServerLog.Log($"host notice {ChoicesKey} was not looked up: {ex.GetType().Name}"); return; }
        if (left is null) return;
        var lines = (left.Body ?? "").Split('\n').Where(l => l.StartsWith(ChoiceLine, StringComparison.Ordinal));
        Withdraw(ChoicesKey);
        Write(ChoicesLostKey, "warning", "outcome", "A choice you made may be lost",
            $"The session server on {_hostName} restarted before it could save your last change to these. Look whether they are as you want them:\n\n" + string.Join("\n", lines), []);
    }

    /// <summary>
    /// The file with the desktops was damaged and has been put aside (<see cref="BeagleTerm.Store.SessionStoreOpener"/>). One notice for
    /// each time: a second one must not hide where the first file went.
    /// </summary>
    /// <param name="damagedFile">Null when the file was gone.</param>
    /// <param name="copyFrom">When the copy now in use was made; null when there was none.</param>
    /// <returns>False when it was not written, so that it can be said later.</returns>
    public bool DesktopsReplaced(string? damagedFile, DateTimeOffset? copyFrom, IReadOnlyList<string> desktops)
    {
        var was = damagedFile is null ? "gone" : "damaged";
        var kept = damagedFile is null ? "" : $"\n\nThe damaged file was kept: {damagedFile}";
        var key = DesktopsReplacedKeyPrefix + (damagedFile is null ? $"gone-{copyFrom?.UtcTicks}" : Path.GetFileName(damagedFile));
        Withdraw(DesktopsDamagedKey);
        if (copyFrom is not { } at)
            return Write(key, "warning", "outcome", "Your saved desktops could not be recovered",
                $"The file they were kept in was {was}, and there was no good copy of it."
                + " BeagleTerm started with no saved desktops; "
                + $"make the ones you need again. From now on a copy is made every day.{kept}", []);
        const int named = 8;
        var list = desktops.Count == 0 ? "" : "\n\nThese desktops may be out of date: " + string.Join(", ", desktops.Take(named))
            + (desktops.Count > named ? $" and {desktops.Count - named} more" : "") + ".";
        return Write(key, "warning", "outcome", "Your desktops were restored from a copy",
            $"The file they were kept in was {was}. BeagleTerm went back to the copy from {ViewerFormatsBook.Here.DayClock(at, _time.GetUtcNow())}. "
            + $"What you changed after that is missing: look through your desktops and open again what you need.{list}{kept}", []);
    }

    /// <summary>The file opened and was found sound: nothing is left to do about it.</summary>
    public void DesktopsSound() => Withdraw(DesktopsDamagedKey);

    /// <summary>The daily check found damage in the file while it is in use. It still works; the next start puts it right.</summary>
    public void DesktopsDamaged(string file) =>
        Write(DesktopsDamagedKey, "warning", "outcome", "The file with your desktops is damaged",
            "Your terminals keep working, but changes to your desktops may not be saved. When it suits you, restart this computer or stop "
            + $"BeagleTerm's session server: at the next start BeagleTerm goes back to the last good copy and keeps the damaged file.\n\n{file}", []);

    /// <summary>
    /// The data folder is on a network share, where the databases can be damaged. Said once for a folder: a user who keeps it there
    /// on purpose and dismissed this isn't told at every start. One taken back by the server counts as not said. Null <paramref name="share"/>: it is on this computer, so taken back.
    /// </summary>
    /// <param name="howToSet">The step that makes <paramref name="suggested"/> the folder (<see cref="DataFolderPlace.HowToSet"/>).</param>
    public void DataOnShare(string? share, string folder, string suggested, string howToSet)
    {
        if (share is null) { Withdraw(DataOnShareKey); return; }
        var body = $"BeagleTerm keeps your desktops and history in {folder}, on the network share {share}. If the connection drops while it saves, or "
            + "BeagleTerm runs on two computers with this folder, the files can be damaged. BeagleTerm goes back to its daily copy then, and what came after is lost.\n\n"
            + "To keep them on this computer: sign out of Windows and in again, so that nothing uses the folder. Before you open BeagleTerm, copy the folder to "
            + $"{suggested}. Then {howToSet}\n\n"
            + "If your company clears this computer's own folders when you sign out, leave it on the share and dismiss this.";
        if (AlreadySaid(DataOnShareKey, body) is false)
            Write(DataOnShareKey, "warning", "outcome", "Your desktops are kept on a network share", body, [], standing: true);
    }

    /// <summary>Whether a <see cref="Post.Standing"/> notice with these words is there, dismissed or not. Null when that could not be read.</summary>
    private bool? AlreadySaid(string key, string body)
    {
        try { return _store.List(Post.HostProjectKey, filter: p => IsOurs(p) && p.Key == key && p.Body == body && p.State != Post.Withdrawn).Count > 0; }
        catch (Exception ex) { ServerLog.Log($"host notice {key} was not looked up: {ex.GetType().Name}"); return null; }
    }

    /// <summary>The same trouble in newer words: no news, and nothing for one the user has dismissed.</summary>
    private void Amend(string key, string title, string body)
    {
        try
        {
            foreach (var id in _store.List(Post.HostProjectKey, filter: p => IsOurs(p) && p.Key == key && p.InQueue).Select(p => p.Id).ToList())
                _store.Update(id, p => p with { Title = title, Body = body });
        }
        catch (Exception ex) { ServerLog.Log($"host notice {key} was not changed: {ex.GetType().Name}"); }
    }

    private bool Write(string key, string severity, string demand, string title, string body, IReadOnlyList<PostAction> actions, bool standing = false)
    {
        try
        {
            _store.Add(new Post("", Post.HostProjectKey, _hostName, actions.Count > 0 ? "action" : "update", severity, Category, key,
                title, body, null, actions, new PostFrom(null, "BeagleTerm", null), default, default, null, null,
                Scope: Post.HostScope, Demand: demand, Standing: standing));
            return true;
        }
        catch (Exception ex) { ServerLog.Log($"host notice {key} was not written: {ex.GetType().Name}"); return false; }
    }

    /// <param name="dismissedToo">A <see cref="Post.Standing"/> one the user dismissed goes as well: it is no longer so, and the next time is news.</param>
    private void Withdraw(string key, bool dismissedToo = true)
    {
        try
        {
            var ids = _store.List(Post.HostProjectKey, filter: p => IsOurs(p) && p.Key == key && (p.InQueue || (dismissedToo && p.Standing))).Select(p => p.Id).ToList();
            if (ids.Count > 0) _store.Dismiss(ids, null, reason: "withdrawn");
        }
        catch (Exception ex) { ServerLog.Log($"host notice {key} was not withdrawn: {ex.GetType().Name}"); }
    }
}
