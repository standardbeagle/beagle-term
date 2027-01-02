using BeagleTerm.Layout;
using BeagleTerm.Terminal;
using Db = BeagleTerm.Capabilities.DbCapabilityMethods;
using G = BeagleTerm.Capabilities.GitCapabilityMethods;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Decides which requests must stay in order relative to each other.
///
/// <para>
/// The key is the RESOURCE a request acts on, not its method: two <c>process.input</c> frames for
/// the same PTY must not reorder, while the same two for different PTYs have no relationship at
/// all. A request that touches no stream — <c>health</c>, a file read — is unordered and runs
/// immediately.
/// </para>
/// <para>
/// Every method the daemon serves has an entry in <see cref="Policies"/>, written out by name.
/// The defects this class has had were all one class, found one method at a time: a method that
/// fell through a prefix rule onto the wrong resource — <c>process.spawn</c> onto one chain for
/// every desktop, <c>db.connect</c> onto a chain per stray id, <c>file.write</c> unordered,
/// <c>filetree.watch</c> racing its unwatch, <c>sm.connect</c> and <c>sm.stop</c> for one desktop
/// on two unrelated chains, <c>ps.*</c> and <c>sm.*</c> for one runspace on two. A method with no
/// entry fails <c>DispatchOrderingPolicyTests</c> in the fast gate, so a new one has to say what
/// it touches before it ships.
/// </para>
/// </summary>
internal static class DispatchOrdering
{
    /// <summary>
    /// What one method's requests are ordered by: a chain key, or null for "touches no stream".
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="indexKeyOfManager">See <see cref="KeyFor"/>.</param>
    internal delegate string? Policy(JsonRpcRequest request, Func<string, string?>? indexKeyOfManager);

    /// <summary>
    /// Ordering key for a request, or null when it may run concurrently with everything.
    /// </summary>
    /// <param name="authenticated">
    /// Pre-auth requests all share one key. Authentication is a state change every later request
    /// reads, so letting it race them would let a method be rejected by an auth check that was
    /// about to pass.
    /// </param>
    /// <param name="indexKeyOfManager">
    /// Maps a live session manager id to the reattach key it was published under, or null
    /// (<see cref="SessionManagerRegistry.IndexKeyOf"/>). A manager's requests chain on that key,
    /// so they are ordered with the <c>sm.connect</c> / <c>sm.stop</c> that name the key rather
    /// than the id.
    /// </param>
    public static string? KeyFor(JsonRpcRequest request, bool authenticated,
        Func<string, string?>? indexKeyOfManager = null)
    {
        if (!authenticated) return "auth";
        // A method nobody registered is answered MethodNotFound at once; it touches nothing.
        return Policies.TryGetValue(request.Method, out var policy)
            ? policy(request, indexKeyOfManager)
            : null;
    }

    /// <summary>Whether <paramref name="method"/> has an explicit ordering policy.</summary>
    internal static bool HasPolicy(string method) => Policies.ContainsKey(method);

    /// <summary>Every method with a policy. The gate test checks this against what is registered.</summary>
    internal static IEnumerable<string> PolicyMethods => Policies.Keys;

    // ---- the policies ----------------------------------------------------------------------

    /// <summary>Touches no stream and no per-client state: runs at once.</summary>
    private static readonly Policy Unordered = (_, _) => null;

    /// <summary>
    /// A session manager's runspace and command queue. <c>ps.*</c> and <c>sm.*</c> drive the same
    /// one, so they are ONE chain per manager, not one per method family: namespacing by family
    /// let a <c>ps.execute</c> and an <c>sm.exec</c> for one manager reorder. Two execs submitted
    /// in order must run in that order, and nothing may touch one runspace concurrently. An absent
    /// id is the client's default session — still a stream, so still ordered (two unnamed
    /// <c>ps.resolveCommand</c> calls racing on one runspace failed as "Internal error").
    /// </summary>
    private static readonly Policy Manager = (r, indexKeyOf) =>
        ManagerChain(r.GetStringParam("sessionId") ?? r.GetStringParam("sessionManagerId"), indexKeyOf);

    /// <summary>
    /// A reattach key. <c>sm.connect</c> builds or reattaches the manager published under it, and
    /// every request for that manager resolves to the same chain (<see cref="ManagerChain"/>), so
    /// connect, stop, disconnect, exec and the rest for one desktop are one chain. On the client's
    /// default chain instead, a stop could overtake a connect still queued for its key — find
    /// nothing, delete the key's transcript, answer found:false — and the connect then built a
    /// runspace for a desktop whose layout was gone; and every desktop's cold connect (the GUI
    /// bridge is ONE client) waited for every other desktop's. A new tab's connect is kept clear
    /// of a stuck agent by being a different resource from acp.*.
    /// </summary>
    private static readonly Policy Connect = (r, _) => KeyChain(SessionManagerRegistry.IndexKeyFor(
        r.GetStringParam("sessionKey"), r.GetStringParam("connectionUri")));

    /// <summary>
    /// <c>sm.stop</c> names exactly one of: a child process (that process's stream, so a stop is
    /// ordered after keystrokes already sent to it), a persisted key (the key's chain, as
    /// <see cref="Connect"/>), or a manager id (<see cref="Manager"/>).
    /// </summary>
    private static readonly Policy Stop = (r, indexKeyOf) =>
        r.GetStringParam("processId") is { Length: > 0 } processId ? "process:" + processId
        : r.GetStringParam("sessionKey") is { Length: > 0 } sessionKey
            ? KeyChain(SessionManagerRegistry.IndexKeyFor(sessionKey, null))
        : Manager(r, indexKeyOf);

    /// <summary>
    /// <c>sm.cancel</c> of a named execution runs at once. The command typed after a running one waits for the runspace on
    /// the manager's chain while it is routed (<c>sm.execRouted</c>, up to 30s), and a Stop behind it waited too: for the
    /// very command it was to stop. The daemon mints the id and says it once the command is queued, so there is nothing
    /// for the cancel to overtake. Without an id it means "what runs now" and keeps its place behind an exec sent before it.
    /// Model: tests/Statewalk/models/checked/stop-behind-routing.kdl.
    /// </summary>
    private static readonly Policy Cancel = (r, indexKeyOf) =>
        r.GetStringParam("executionId") is { Length: > 0 } ? null : Manager(r, indexKeyOf);

    /// <summary>
    /// One agent conversation: a turn stuck on a rate-limited or unresponsive agent holds up only
    /// that conversation.
    /// </summary>
    private static Policy Conversation(string family) => (r, _) => Scoped(family, r.GetStringParam("sessionId"));

    /// <summary>A PTY / pipe byte stream and its geometry: input order IS the user's typing.</summary>
    private static readonly Policy Process = (r, _) => Scoped("process", r.GetStringParam("processId"));

    /// <summary>The legacy <c>session.*</c> PTY id-space — separate from <c>process.*</c>.</summary>
    private static readonly Policy Session = (r, _) => Scoped("session", r.GetStringParam("sessionId"));

    /// <summary>
    /// A spawn names no process — it creates one — so it used to fall to "process:&lt;default&gt;",
    /// and the GUI bridge is ONE client for every desktop: a spawn parked behind another manager's
    /// slow work stalled every new tile in every desktop. Spawns into one manager stay ordered
    /// against each other and against that manager's process list; spawns into different managers
    /// do not wait on each other.
    /// <para>
    /// An agent program's spawn is the exception: it may wait in tman's queue for an agent slot for
    /// as long as the fleet is full (ProcessRpcHandler.Fleet), and on the manager's chain that wait
    /// would hold every other spawn and list into the same manager. It runs on no chain; the program
    /// does not exist until it is admitted, so nothing it could be ordered against can see it. The same goes for a terminal
    /// on another computer, which may take a minute and a half to answer.
    /// </para>
    /// </summary>
    private static readonly Policy SpawnInto = (r, _) =>
        r.Method == "process.spawn" && (ProcessRpcHandler.AsksForRemoteTerminal(r)
            || ActivityClassifier.IsAgentProgram(ActivityClassifier.ProgramName(r.GetStringParam("command"))?.ToLowerInvariant()))
            ? null
            : "process-sm:" + (r.GetStringParam("sessionManagerId") ?? "<default>");

    /// <summary>
    /// A database connection. DbRpcHandler keeps one SqliteConnection per connectionId and it is
    /// not thread-safe: two queries racing on it corrupt each other's state, and one query's
    /// timeout <c>sqlite3_interrupt</c>s whichever statement the OTHER is running. A request that
    /// omits the id shares the client's default chain.
    /// </summary>
    private static readonly Policy DbConnection = (r, _) => Scoped("db", r.GetStringParam("connectionId"));

    /// <summary>
    /// <c>db.connect</c> is ALWAYS the default chain, whatever it carries: it opens a connection, it
    /// does not use one, so a connectionId on it is noise — and honouring that noise gave each such
    /// connect its own chain, running N connects in parallel against the per-client cap. The cost,
    /// stated so it is not rediscovered: every unnamed db.* request — connect included — serialises
    /// on that one key, so a slow query on an unnamed connection delays a new connect until it
    /// finishes. Safe, and bounded by the query timeout.
    /// </summary>
    private static readonly Policy DbConnect = (_, _) => Scoped("db", null);

    /// <summary>
    /// watch/unwatch mutate the handler's per-client watch table: a fast expand/collapse sends
    /// watch then unwatch, and unwatch running FIRST leaks the watcher until the client
    /// disconnects — eating the 64-per-client cap until live updates stop. One chain per
    /// (session, path).
    /// </summary>
    private static readonly Policy FileTreeWatch = (r, _) =>
        "filetree-watch:" + (r.GetStringParam("sessionId") ?? "") + ":" + (r.GetStringParam("path") ?? "");

    /// <summary>
    /// net.watch/net.unwatch mutate the handler's one-poller-per-client table: a watch then an
    /// immediate unwatch must apply in that order, or the poller the unwatch missed lives until the
    /// client disconnects. One chain (the scheduler is already per client).
    /// </summary>
    private static readonly Policy NetWatch = (_, _) => "net-watch";

    /// <summary>
    /// Mutating git operations serialize per worktree: stage-then-commit issued together must not
    /// race (index.lock, or the commit landing before the stage it should include).
    /// </summary>
    private static readonly Policy GitWrite = (r, _) => "git:" + (r.GetStringParam("cwd") ?? "<default>");

    /// <summary>
    /// A fetch or a push may go on for two hours, and stage and commit must not wait for it. It changes no file, index or
    /// local branch. A pull does, and stays with the writes. The panel offers no push while its commit is on the way.
    /// </summary>
    private static readonly Policy GitTransfer = (r, _) => "git-transfer:" + (r.GetStringParam("cwd") ?? "<default>");

    /// <summary>
    /// Pushes a named commit and touches no file, index or branch here, so a commit need not wait for a
    /// <c>pre-push</c> hook that runs a test suite.
    /// </summary>
    private static readonly Policy GitLeasedPush = (r, _) => "git-push:" + (r.GetStringParam("cwd") ?? "<default>");

    /// <summary>
    /// A write is a mutation of one file, so two of them to one path must land in the order they
    /// were sent: unordered, a quick save-then-save could run the older content last. Keyed by the
    /// RESOLVED path, exactly as file.write resolves it, so <c>a.txt</c> relative to /home/u and
    /// <c>/home/u/a.txt</c> are one chain; writes to different files stay concurrent.
    /// </summary>
    private static readonly Policy FileWrite = (r, _) =>
        "file:" + FileWriteKey(r.GetStringParam("path"), r.GetStringParam("cwd"));

    private static readonly IReadOnlyDictionary<string, Policy> Policies = Build();

    private static Dictionary<string, Policy> Build()
    {
        var p = new Dictionary<string, Policy>(StringComparer.Ordinal);
        void Add(Policy policy, params string[] methods)
        {
            foreach (var m in methods)
                if (!p.TryAdd(m, policy)) throw new InvalidOperationException($"duplicate ordering policy: {m}");
        }

        // Daemon-level. auth is ordered pre-auth by KeyFor itself; once authenticated it is a no-op.
        Add(Unordered, "health", "auth", "server.shutdown", SessionServer.ClientSupersedeMethod, ServerCapabilities.Method);
        // An in-memory counter read-and-reset: no stream, nothing to order behind.
        Add(Unordered, TelemetryRpcHandler.DrainMethod);
        // One window's reports in the order it made them; a read waits for nothing.
        Add((_, _) => "formats", FormatsRpcHandler.ReportMethod);
        Add(Unordered, FormatsRpcHandler.GetMethod);
        // A read of this daemon's build and a small file beside it: no stream, nothing to order behind.
        Add(Unordered, BuildStatus.BuildStatusRpcHandler.Method);
        // The hub step guard (HubGuard/HubStepGuard): reads /proc and tman's config; a step waits on its answer.
        Add(Unordered, HubGuard.HubStepGuard.Method);
        // What answering a paused agent costs: a read of what is kept in memory; the threshold keeps the order it was set in.
        Add(Unordered, PromptCache.PromptCacheRpcHandler.ListMethod);
        Add((_, _) => "prompt-cache", PromptCache.PromptCacheRpcHandler.SetMethod);
        // Command approval: a judgement and a read are of what is in memory, and a command waits on the first; the changes keep their order.
        Add(Unordered, CommandPolicy.CommandPolicyRpcHandler.JudgeMethod, CommandPolicy.CommandPolicyRpcHandler.GetMethod);
        Add((_, _) => "commandPolicy", CommandPolicy.CommandPolicyRpcHandler.SetMethod);
        // Leftover processes: a list reads the process table; ending them and the setting keep the order they were sent in.
        Add(Unordered, Leftovers.LeftoverRpcHandler.ListMethod);
        Add((_, _) => "leftover", Leftovers.LeftoverRpcHandler.ReapMethod, Leftovers.LeftoverRpcHandler.ModeMethod);
        // Whose a worktree is: a look reads small files; a record and its end keep the order they were sent in.
        Add(Unordered, Lifetimes.LifetimeRpcHandler.ShowMethod);
        Add((_, _) => "lifetime", Lifetimes.LifetimeRpcHandler.RecordMethod, Lifetimes.LifetimeRpcHandler.ForgetMethod);
        // Containers: a list looks at the host; a start waits for a health check, and holds up nothing else its client asks.
        Add(Unordered, Containers.ContainerRpcHandler.ListMethod, Containers.ContainerRpcHandler.StartMethod);
        Add((_, _) => "container", Containers.ContainerRpcHandler.StopIdleMethod, Containers.ContainerRpcHandler.SettingMethod);
        // Clean-up: a list goes through the disk; a pass, an undo and a setting keep the order they were asked in.
        Add(Unordered, Cleanup.CleanupRpcHandler.ListMethod, Conversations.ConversationRpcHandler.ListMethod);
        Add((_, _) => "cleanup", Cleanup.CleanupRpcHandler.RunMethod, Cleanup.CleanupRpcHandler.UndoMethod, Cleanup.CleanupRpcHandler.SettingMethod);
        // After a merge: a list answers from the last look; an undo and a setting keep the order they were asked in.
        Add(Unordered, Branches.MergedCleanupRpcHandler.ListMethod);
        Add((_, _) => "mergedCleanup", Branches.MergedCleanupRpcHandler.UndoMethod, Branches.MergedCleanupRpcHandler.SettingMethod);
        // Proof of finished work: a list and a read go through small files; the parts of a file, and what is done to one task's proof, keep their order.
        Add(Unordered, Proof.ProofRpcHandler.ListMethod, Proof.ProofRpcHandler.ReadMethod, Proof.ProofRpcHandler.SettingsMethod);
        Add((_, _) => "proof", Proof.ProofRpcHandler.BeginMethod, Proof.ProofRpcHandler.PartMethod, Proof.ProofRpcHandler.SkipMethod, Proof.ProofRpcHandler.AcceptMethod, Proof.ProofRpcHandler.SetMethod, Proof.ProofRpcHandler.WriteMethod);
        // May wait until the agent's terminal is open again.
        Add(Unordered, Proof.ProofRpcHandler.SendBackMethod);
        // Whether terminals' screens are saved: the changes keep the order they were made in.
        Add(Unordered, Shutdown.SavedScreensRpcHandler.GetMethod);
        Add((_, _) => "savedScreens", Shutdown.SavedScreensRpcHandler.SetMethod);
        // Add-ons: a list reads; a change rewrites addons.kdl, so one client's changes apply in the order it sent them
        // (the supervisor's own gate orders them across clients).
        Add(Unordered, "addon.list", "addon.hooked", "addon.offers");
        Add((_, _) => "addon", "addon.add", "addon.switch", "addon.remove", "addon.enable", "addon.disable", "addon.restart");
        // Services: the same, over services.kdl.
        Add(Unordered, "service.list");
        Add((_, _) => "service", "service.add", "service.remove", "service.start", "service.stop", "service.restart", "service.attach");
        // A pending shutdown is one state: starting, joining, answering and ending it keep the order they were sent in. The answer
        // (GoOn) tries to save once more before it goes on, so what the same client sends after it waits for that.
        Add((_, _) => "server:shutdown", Shutdown.ShutdownRpcHandler.Announce, Shutdown.ShutdownRpcHandler.GoOn, Shutdown.ShutdownRpcHandler.Cancel,
            SessionServer.UpgradeMethod);
        Add(Unordered, Shutdown.ShutdownRpcHandler.Status, Shutdown.ShutdownRpcHandler.PreviewMethod);

        // Session managers (SmRpcHandler, SmRuntimeRpcHandler, PsRpcHandler).
        Add(Connect, "sm.connect");
        Add(Stop, "sm.stop");
        Add(Cancel, "sm.cancel");
        Add(Manager,
            "sm.attach", "sm.reconnect", "sm.cancelReconnect", "sm.reconcile", "sm.exec", "sm.execRouted", "sm.getHistory", "sm.clearOutput", "sm.mergeShell", "sm.markCleared", "sm.markExecutionsCleared",
            "sm.listProcesses", "sm.get-env", "sm.disconnect", "sm.getCompletions", "sm.getChildren", "sm.commandHelp", "sm.historySearch", SmRpcHandler.LaunchCheckMethod,
            "sm.jobs.list", "sm.jobs.output", "sm.jobs.stop", "sm.jobs.seen", "sm.jobs.remove", "sm.variable.get",
            "sm.widget.get", "sm.status", "sm.modules.list", "sm.modules.installed",
            "sm.grid.select", "sm.grid.editable", "sm.grid.editPlan", "sm.grid.styled", "sm.grid.details", "sm.form.read", "sm.form.build", "sm.form.explain",
            "sm.modules.import", "sm.modules.remove", "sm.modules.addPath", "sm.modules.install", "sm.modules.upload", "sm.modules.dropUpload",
            "ps.execute", "ps.cancel", "ps.getCompletions", "ps.getChildren", "ps.resolveCommand", "ps.resolveLaunch",
            "ps.getEnvironment", "ps.getEnvVars", "ps.setEnvVar", "ps.deleteEnvVar");
        // Read a typed line and the session's alias table (without waiting for its runspace); they change nothing.
        Add(Unordered, SmRpcHandler.EnhancePreviewMethod, SmRpcHandler.EnhanceRulesMethod);
        // Read an environment (the named session's SessionEnvironment store, else the daemon's) or
        // the PSReadLine history file; never a session's runspace or per-client state.
        Add(Unordered, "ps.resolveEditor", "ps.getHistory");
        // Asks a remote host which disconnected PowerShell sessions it holds: no manager, no stream.
        Add(Unordered, "sm.remoteSessions");
        // Ends every manager, each under its own key's lock; only a test instance's daemon has it.
        Add(Unordered, SmRpcHandler.ResetForTestsMethod);
        // A console prompt's answer, and the list of open ones: the command that asked holds its manager's chain while
        // it waits, so an answer queued on that chain would wait for itself (ConsolePromptBroker).
        Add(Unordered, SmRpcHandler.PromptAnswerMethod, SmRpcHandler.PromptsMethod, SmRpcHandler.PromptGetMethod);

        // PTY processes (ProcessRpcHandler).
        Add(SpawnInto, "process.spawn", "process.list", "process.createReadonly");
        // A read-only terminal's feed: its chunks stay in order, and a feed throttled behind a full buffer
        // holds only that terminal's feed chain — never the process chain its attach and kill ride.
        Add((r, _) => Scoped("feed", r.GetStringParam("processId")), "process.feed");
        // Clear, Ignore and its undo of one terminal happen in the order pressed; never behind the terminal's own stream.
        Add((r, _) => Scoped("attention", r.GetStringParam("processId")), "process.setAttention");
        Add(Process,
            "process.transcript", "process.kill", "process.input", "process.resize",
            // What was typed and never read, asked for after the last key.
            "process.takeUnread",
            // What a key typed now would do: read after the keys before it.
            ProcessRpcHandler.TypingMethod,
            "process.background", "process.foreground", "process.detach", "process.attach",
            "process.resume",
            // A /claude chat's prompt queue (§6.1): its conversation IS the process's stream.
            "process.queue",
            // ...and its handover to a terminal and back (D8), in order against the chat's input and queue.
            "process.handover");
        // The fake tmux's panes (ProcessRpcHandler.Panes). A split creates a terminal and a list reads
        // the registry: neither owns a stream. Changes to one pane stay in order against each other.
        // new-window creates a terminal too, and list-windows reads. Layout commands, break, join and
        // rename change one pane (or window) and stay in order with its other changes.
        Add(Unordered, "pane.split", "pane.list", "pane.newWindow", "pane.windows");
        // "New terminal here" (a phone): creates a terminal no client holds, like a split; owns no stream.
        Add(Unordered, "process.spawnInProject");
        // A page of a chat's record, read from its file: the chat goes on while somebody scrolls.
        Add(Unordered, "chat.history");
        // Agent templates: reads files on this host; no stream, no per-client state.
        Add(Unordered, "template.list");
        // The host's Windows shells: a probe of the host, no stream, no per-client state.
        Add(Unordered, "shell.list");
        Add((r, _) => Scoped("pane", r.GetStringParam("target")), "pane.respawn", "pane.kill", "pane.setTitle",
            "pane.break", "pane.join", "pane.layout", "pane.renameWindow");
        // Operation records (OperationRpcHandler). A wait owns no stream and can last an hour, so none of
        // these may sit on a manager or process chain: that would block sm.exec / process.input for as
        // long as a client chose to wait.
        Add(Unordered, "events.subscribe", "events.unsubscribe", "events.emit", "events.query");
        // The fleet's leases: one table under its own lock, no stream to order; a renew long-polls,
        // so it must never queue anything behind it.
        Add(Unordered, "fleet.lease", "fleet.renew", "fleet.release", "fleet.status", "fleet.resources",
            "fleet.addResource", "fleet.removeResource", "fleet.forwardResult", "fleet.home", "fleet.leaseRows",
            // Fleet allocation: a snapshot read, a subscription, and holds under FleetHolds' own lock;
            // a reserve may wait for tman's admission, so it must queue nothing behind it.
            "fleet.allocation", "fleet.subscribe", "fleet.unsubscribe", "fleet.reserve", "fleet.unreserve", "fleet.cancel",
            // A retry polls tman and may re-book a hold: unordered for the same reasons. The run
            // history's stats read a copy taken under the history's own lock; no stream either.
            "fleet.retry", "fleet.stats");
        // One bounded read of this host's tman, shared by whoever asks at once.
        Add(Unordered, "fleet.hostRead");
        // One small file, made under its name or not at all: whichever offer comes first has it.
        Add(Unordered, "fleet.windowKey");
        // An agent's answer to an over-use incident: one field set under the check's own lock. The queue
        // controls (start-now, prio) are one tman call on another machine each: no stream of ours to order.
        Add(Unordered, "fleet.overuseReply", "fleet.startNow", "fleet.prio");
        Add(Unordered, "operation.get", "operation.list", "operation.wait", "operation.cancel", "operation.subscribe", "operation.repaired",
            // Stateless label on a process: must not queue behind that process's own input chain.
            "process.reportActivity", "process.listActivity", "process.preview", "process.settleOutcome",
            // A window's facts about what terminals wait on: a store with its own lock, no stream.
            "process.reportWaits",
            // A press on an answer button: it takes the terminal's own typing lock, and watches the screen for seconds.
            "process.answerPrompt",
            // A window's look: a fact handed to InboxFollow under its own lock; its seq orders one viewer's reports.
            "process.look",
            // The user pressed a badge: an event on the bus, nothing of the process's stream.
            "process.pressBadge",
            // A watch is a registration: its lines go out through the watcher's own writer task, so it
            // must never sit on the process's chain (an input or attach queued there would wait on it).
            "process.watch", "process.unwatch",
            // Reads the process index and the desktop rows; owns no stream.
            "process.unplaced",
            // A rule over a command line and the config on disk: no stream.
            "process.describeWork",
            "process.threadDiff",
            // Starts a chat nobody holds yet and waits for its CLI to answer; one conversation's starts exclude each other by themselves.
            "process.claudeResume",
            // Asks a model about text not sent yet: on the process's chain it would hold the chat's own input for seconds.
            "process.threadHint",
            // A display name set under the process's own volatile field and the desktop's lock: no stream of its.
            "process.rename",
            "process.resolvePath",
            // A label on the daemon's side of a process; it touches nothing the process's chain orders.
            "process.tag",
            // A wait reads activity for up to an hour: queued on the process's chain it would hold its input.
            "process.waitActivity",
            // A request to the window, not to the process: nothing of the process's own is touched.
            "process.openUrl", "process.followUrl",
            // Flow control acts on the reader, not the stream: an ack must never queue behind the
            // process's own chain (an input or attach stuck there would hold the reader).
            "process.ackOutput");
        // Desktops (DesktopRpcHandler). One layout store per daemon, so every write is one chain; the list is a read.
        // The chain is also what orders desktop.changed: a revision is minted inside the write.
        Add(Unordered, "desktop.list", "desktop.resolve", "desktop.layouts");
        Add((_, _) => "desktop:layout",
            "desktop.create", "desktop.detach", "desktop.reattach", "desktop.shutdown", "desktop.rename", "desktop.setHomeHost", "desktop.reorder",
            "desktop.addProcess", "desktop.removeProcess", "desktop.setForeground", "desktop.updateProcess",
            "desktop.recordAttachment", "desktop.forgetAttachment", "desktop.changePaneTabs", "desktop.moveProcess", "desktop.setPlacement",
            "desktop.setDockColumns", "desktop.openLayout", "desktop.startWaiting");
        // Writes a file of a repository and no row: a slow disk holds up the next save, not the desktops.
        Add((_, _) => "desktop:layoutFile", "desktop.saveLayout");
        // The CLI's ops (ConsoleOps): the same layout chain, so two windows' accepts share one order and an
        // accept is ordered after the add that made its machine (docs/features/cli.md).
        Add((_, _) => "desktop:layout", ConsoleOps.All.Select(op => "desktop." + op).ToArray());
        // Not writes to the store: a subscription, requests to windows, and a forward that waits up to 30s
        // for a window — which must never hold the layout chain (the window's edit may land on it).
        Add(Unordered,
            "desktop.subscribe", "desktop.focus", "desktop.split", "desktop.directory", "desktop.forward",
            "desktop.forwardResult");
        // Window calls (WindowCallRpcHandler): a request to the window that waits up to 120s for its
        // answer and owns no stream of this daemon's; its answer must never queue behind it.
        Add(Unordered, "window.call", "window.callResult");
        // Browser panel watches (BrowserWatchRpcHandler): a watch waits on a window call and owns no stream of
        // this daemon's. A window's telemetry for one panel must land in the order it was sent: one chain per panel.
        Add(Unordered, "browser.watch", "browser.unwatch");
        Add((r, _) => Scoped("browser-panel", r.GetStringParam("panelId")), "browser.telemetry");
        // Process messaging (MessageRpcHandler). A sender's messages stay in the order it sent them, one
        // chain per sender; different senders never wait on each other. A typed delivery writes the target's
        // terminal directly — never through the target's own process chain, which belongs to the client
        // holding it. Everything else is a read, a store operation that is already thread-safe, or a wait that
        // must never block another request.
        // What a phone's user types has no chain: it can be held for a terminal that is still to be taken over, and TakeOverHold has to
        // see what is sent after it. The terminal's own injection lock keeps two that are typed apart.
        Add((r, _) => r.GetParam("device") is { ValueKind: System.Text.Json.JsonValueKind.True }
            ? null : Scoped("msg-from", r.GetStringParam("from")), "msg.send");
        // An emitter's posts apply in order; a wait never holds anything up.
        Add((r, _) => Scoped("surface-owner", r.GetStringParam("as") ?? r.GetStringParam("ownerProcessId")),
            "surface.post", "surface.publish", "surface.update", "surface.close");
        // check.*: reads and reports against the check store, which locks for itself; no stream to order.
        Add(Unordered, "check.list", "check.get", "check.report");
        // Status-bar items: one small store under its own lock; a configured run is a task of its own, never a chain.
        Add(Unordered, "status.set", "status.clear", "status.list", "status.configure", "status.run");
        // UI actions (docs/features/ui-actions.md): no stream of their own; action.get waits on a run and must hold no chain.
        Add(Unordered, "action.register", "action.remove", "action.list", "action.run", "action.get", "action.result");
        // A page's parts come in order from the one program that sends it: a chain per upload. A read owns no stream.
        Add((r, _) => Scoped("page-upload", r.GetStringParam("page")), "page.part");
        Add(Unordered, "page.begin", "page.read");
        Add(Unordered, "surface.list", "surface.action", "surface.waitEvent", "surface.waitPick", "surface.usePick", "surface.cancelPick", "surface.ack", "surface.archiveList", "surface.archiveGet");
        // project.*: the registry locks for itself; an identify reads files through the shared cache. No stream.
        Add(Unordered, "project.identify", "project.list", "project.pin", "project.forget", "project.config");
        // backlog.*: the service locks for itself and a start runs on its own loop, never on the request (backlog.reopen: under the loop's lock). No stream.
        Add(Unordered, "backlog.add", "backlog.list", "backlog.plan", "backlog.graph", "backlog.remove", "backlog.reorder", "backlog.update",
            "backlog.pause", "backlog.resume", "backlog.limit", "backlog.retry", "backlog.clear", "backlog.choseHost", "backlog.fit", "backlog.files", "backlog.unassigned", "backlog.takeHere",
            "backlog.setPlan", "backlog.releaseFiles", "backlog.planNow", "backlog.start", "backlog.hold", "backlog.finish", "backlog.stayOpen", "backlog.reopen", "backlog.planSettings",
            "backlog.sources", "backlog.addSource", "backlog.updateSource", "backlog.removeSource",
            // Git and the ledger's own locks, and what is dropped is judged at the commit the caller names.
            "backlog.branches", "backlog.mergeBranch", "backlog.settleBranches", "backlog.dropBranch");
        // project.summary reads stores that lock for themselves; turn.report writes the turn ledger, which does too.
        Add(Unordered, "project.summary", "turn.report");
        // project.work waits for GitHub: one shared read per repository, under its own lock. No stream.
        Add(Unordered, "project.work");
        Add(Unordered, "project.attention");
        Add(Unordered, "project.overview");
        // Reads what the others read last, and starts nothing.
        Add(Unordered, "project.talk.options", "project.talk.launch");
        // The user's goals. What they click holds in the order they clicked it; a suggestion waits for git and is judged by the store.
        Add(Unordered, "project.goals", "goal.records", "goal.history", "goal.suggest");
        Add((_, _) => "goals", "goal.create", "goal.edit", "goal.delete", "goal.restore", "goal.link", "goal.unlink", "goal.merge", "goal.take", "goal.refuse", "piece.correct");
        // machines.outlook reads a snapshot, or measures this computer. No stream.
        Add(Unordered, "machines.outlook");
        // accounts.outlook waits for one shared read of the providers, under its own lock. No stream.
        Add(Unordered, "accounts.outlook");
        // notice.* / post.* (one handler): the store locks for itself; a wait holds its reply for a press, so it must not
        // stand in front of anything. No stream.
        Add(Unordered, "notice.post", "notice.list", "notice.get", "notice.read", "notice.snooze", "notice.dismiss",
            "notice.action", "notice.answer", "notice.withdraw", "notice.waitAction", "notice.owner", "notice.takeOver",
            "post.post", "post.list", "post.get", "post.read", "post.snooze", "post.dismiss", "post.action", "post.answer", "post.withdraw", "post.wait",
            "post.roundDiff");
        Add(Unordered, "msg.directory", "msg.recv", "msg.waiting", "msg.ack", "msg.signal", "msg.waitFor", "msg.lock", "msg.unlock");
        // The cross-host bridge (MessageRpcHandler.Bridge): a relay is one enqueue, a forward result settles a
        // pending forward (it must never queue behind the window's other requests), a status read and an inbox
        // registration touch only thread-safe stores.
        Add(Unordered, "msg.relay", "msg.forwardResult", "msg.status", "msg.registerInbox");
        // Messages between hosts (MessageRpcHandler.Delivery): the store and the accept lock order them; the receiver checks the
        // order of a conversation itself. A courier's settle must never queue behind its other requests.
        Add(Unordered, "delivery.courier", "delivery.pending", "delivery.accept", "delivery.claim", "delivery.settle");
        // What the user gave for another host (MessageRpcHandler.Given): the same store, its own lock.
        Add(Unordered, "delivery.give", "delivery.takeBack", "delivery.given", "delivery.cancelDevice");
        // Provenance (Provenance/ProvenanceRpcHandler): reads of /proc and lookups relayed through the window; a forward
        // result settles a pending lookup and must never queue behind the window's other requests. No stream.
        Add(Unordered, "provenance.of", "provenance.describe", "provenance.bySocket", "provenance.forwardResult");
        // The smart cd across hosts (SmartCd/SmartCdRpcHandler): a lookup reads thread-safe stores (and maybe runs zoxide);
        // a forward result settles a pending lookup and must never queue behind the window's other requests. No stream.
        Add(Unordered, "smartcd.lookup", "smartcd.forwardResult");
        // A one-shot command owns no stream: it runs a child to completion and returns its output.
        Add(Unordered, "process.run");

        // Legacy PTY sessions (SessionRpcHandler).
        Add(Session,
            "session.create", "session.attach", "session.detach", "session.close", "session.list",
            "session.resize", "session.input");

        // Agent conversations.
        Add(Conversation("acp"),
            "acp.create", "acp.input", "acp.close", "acp.abort", "acp.permissionResponse",
            "acp.setConfigOption", "acp.setPermission", "acp.queue", "acp.list", "acp.attach", "acp.detach", "acp.watch", "acp.terminalKill");
        // Ending a watch (AgentSurface.Watch) touches only the surface's thread-safe watch table, and names no session.
        Add(Unordered, "acp.unwatch");
        // The user's standing answers to BeagleTerm's reviews: a store of their own, no stream.
        Add(Unordered, "acp.reviewRule", "acp.reviewRules", "acp.removeReviewRule");
        // A read of one agent terminal's screen, under that screen's own lock: polled, and never queued behind a turn.
        Add(Unordered, "acp.terminalRead");
        // A chat's place (ChatPlaces): reads the journaled cwd or a process's directory and runs a bounded git status
        // in that tree. No stream, no per-client state — and never queued behind a turn, a create or a replay.
        Add(Unordered, "acp.place", "process.place");
        // What bare /acp offers in a project (D10): a read of the registry and the last-agent store, which locks for
        // itself. It names no conversation, so it must never queue behind one.
        Add(Unordered, "acp.agents");
        // The agent's own earlier conversations: one question to the running agent, which answers it beside a turn.
        Add(Unordered, "acp.conversations");
        // The legacy Copilot SDK transcript reader: one read-only file load, no stream of its own.
        Add(Unordered, "copilot.transcript");

        // Files.
        Add(FileWrite, "file.write", "file.place", "file.placeTree");
        Add(Unordered, "file.stat", "file.read", "file.serve", "file.complete");
        Add(FileTreeWatch, "filetree.watch", "filetree.unwatch");
        Add(Unordered, "filetree.list", "filetree.stat");

        // Databases.
        Add(DbConnect, Db.Connect);
        Add(DbConnection, Db.Query, Db.Schema, Db.Close);

        // Network listeners.
        Add(NetWatch, "net.watch", "net.unwatch");
        Add(Unordered, "net.listeners");

        // Secrets (docs/design/secrets/SPEC.md §8.2): vault writes in one chain, so two puts of one
        // name land in order; leases in another, so a revoke is never overtaken by the lease before it.
        // Reads own no stream. None is cancellable — every write is a mutation.
        Add((_, _) => "secret-vault", "secret.put", "secret.update", "secret.delete", "secret.leasesFor");
        Add((_, _) => "secret-lease", "secret.lease", "secret.revoke");
        Add(Unordered, "secret.list", "secret.status", "secret.resolve", "secret.usage", "secret.credential");
        // secret.store and secret.setDelivery wait minutes for the user's answer in the window on a host without a vault, and
        // for a terminal (a restore, a backup folder and a backup hook too, below); the window's take/answer and the vault's writes must never queue behind it.
        Add(Unordered, "secret.store", "secret.setDelivery", "secret.takeStore", "secret.answerStore");
        // The recovery key changes the vault's own files: in the vault's chain. Backups serialise themselves
        // and may wait on a slow cloud folder; a restore on a host without a vault waits minutes for the
        // window, and on the vault's host takes the vault's lock: none of them may hold up a put.
        Add((_, _) => "secret-vault", "secret.recovery.create", "secret.recovery.confirm", "secret.recovery.cancel");
        Add(Unordered, "secret.backup.status", "secret.backup.configure", "secret.backup.now", "secret.backup.hook.set",
            "secret.backup.hook.clear", "secret.backup.hook.test", "secret.backup.hook.log", "secret.restore.inspect", "secret.restore");
        // webdevice.ask waits up to two minutes for the user; the answer must never queue behind it.
        Add(Unordered, WebDeviceRpcHandler.Ask, WebDeviceRpcHandler.Pending, WebDeviceRpcHandler.Answer);
        // webhost.call waits on the web host's reply, which arrives as that host's webhost.reply: never behind it.
        Add(Unordered, WebDeviceRpcHandler.HostRegister, WebDeviceRpcHandler.HostList, WebDeviceRpcHandler.HostCall,
            WebDeviceRpcHandler.HostReply);

        // Git: writes per worktree, reads unordered (they own no state).
        Add(GitWrite,
            G.Stage, G.Unstage, G.StageHunk, G.Commit,
            G.StashPush, G.StashPop, G.StashDrop, G.StashApply,
            G.TagCreate, G.TagDelete,
            G.BisectStart, G.BisectGood, G.BisectBad, G.BisectSkip, G.BisectReset,
            G.Pull,
            G.Merge, G.MergeAbort, G.MergeContinue,
            G.Rebase, G.RebaseContinue, G.RebaseAbort, G.RebaseSkip, G.RebaseEditTodo,
            G.CherryPick, G.CherryPickAbort, G.CherryPickContinue,
            G.ResolveFile, G.CheckoutConflict,
            G.WorktreeAdd, G.WorktreeRemove, G.BranchCreate, G.BranchDelete,
            G.HistoryApply, G.HistoryRequestApply, G.HistoryGoBack, G.HistoryForget);
        Add(GitTransfer, G.Fetch, G.Push);
        Add(GitLeasedPush, G.HistoryPush);
        Add(Unordered,
            G.Version, G.Status, G.Diff, G.Blame, G.StashList, G.StashShow, G.Reflog, G.TagList,
            G.CommitDetail, G.BisectStatus, G.Branches, G.Log, G.MergeState, G.RebaseState,
            G.ConflictFile, G.DiffSinceBase, G.ChangesSinceBase, G.WorktreeList, G.WorktreeStatus, G.Dag,
            // A draft edit names the version it was made on, which decides the order.
            G.HistoryPreview, G.HistoryChanges, G.HistoryTry, G.HistoryPropose, G.HistorySettle, G.HistoryEdit, G.HistoryGoTo, G.HistoryRestorePoints,
            G.HistoryTest, G.HistoryRequestTest, G.HistoryTestStop, G.HistoryTestResults);

        // Stateless capability reads.
        Add(Unordered,
            BeagleTerm.Capabilities.CapabilityMethods.List,
            BeagleTerm.Capabilities.ProcessInfoCapabilityMethods.Sample,
            BeagleTerm.Capabilities.ProcessInfoCapabilityMethods.ClaudeSessionCwd,
            BeagleTerm.Capabilities.ProcessInfoCapabilityMethods.Host,
            BeagleTerm.Capabilities.ClaudeConversationMethods.List,
            BeagleTerm.Capabilities.ClaudeConversationMethods.Preview,
            BeagleTerm.Capabilities.AgentCommandCapabilityMethods.List,
            // A few named config reads in one folder, and a bounded wait on a terminal's ports: no stream.
            BeagleTerm.Capabilities.ServeCapabilityMethods.Detect,
            BeagleTerm.Capabilities.ServeCapabilityMethods.WaitListening,
            // A look at this computer's files and registry, and a bounded wait for its next change: no stream.
            BeagleTerm.Capabilities.StartCapabilityMethods.Found,
            // One fact that only ever becomes true.
            FirstTask.FirstTaskRpcHandler.Get, FirstTask.FirstTaskRpcHandler.NoteMethod);

        // Two names for one conversation: the later one stays.
        Add((r, _) => Scoped("claude-name", r.GetStringParam("id")), BeagleTerm.Capabilities.ClaudeConversationMethods.Rename);

        // Claude accounts: one login per folder is ClaudeLogins' own rule, under its lock; a wait lasts as long as the user
        // takes, so nothing may queue behind it.
        Add(Unordered,
            BeagleTerm.Capabilities.ClaudeAccountMethods.State, BeagleTerm.Capabilities.ClaudeAccountMethods.Usage,
            BeagleTerm.Capabilities.ClaudeAccountMethods.Login, BeagleTerm.Capabilities.ClaudeAccountMethods.LoginWait,
            BeagleTerm.Capabilities.ClaudeAccountMethods.LoginCancel, BeagleTerm.Capabilities.ClaudeAccountMethods.Resume,
            BeagleTerm.Capabilities.ClaudeAccountMethods.Announce);

        // Code intelligence: reads of a provider's index. Which index server serves a root is the
        // provider's state, shared by every client and safe for concurrent use, so none of these
        // owns a stream. Chaining them would put a slow summary of one project ahead of a search in
        // another.
        Add(Unordered,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Status,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Search,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Symbols,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Outline,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Definition,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.References,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Summary,
            BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Modules);

        // Each save writes a file under a fresh name and touches nothing shared: no chain.
        Add(Unordered, BeagleTerm.Capabilities.PasteCapabilityMethods.SaveImage);
        // An attached file: a begin reserves a fresh upload (nothing shared); its chunks, its end and its abort are
        // one chain per upload, so they land in the order sent (the handler also refuses a chunk out of step).
        Add(Unordered, BeagleTerm.Capabilities.PasteFileMethods.Begin);
        Add((r, _) => Scoped("paste-file", r.GetStringParam("uploadId")),
            BeagleTerm.Capabilities.PasteFileMethods.Append,
            BeagleTerm.Capabilities.PasteFileMethods.Status,
            BeagleTerm.Capabilities.PasteFileMethods.End,
            BeagleTerm.Capabilities.PasteFileMethods.Abort);

        // HTTP client: a send owns no stream (each is its own request; the history is locked), and
        // parse/format/list are pure or locked reads. Saves and deletes of the host's collection and
        // environment files are one chain, so one client's two saves land in the order sent (the
        // store's lock keeps clients from interleaving inside a write).
        Add(Unordered,
            BeagleTerm.Capabilities.HttpCapabilityMethods.Send,
            BeagleTerm.Capabilities.HttpCapabilityMethods.History,
            BeagleTerm.Capabilities.HttpCapabilityMethods.Parse,
            BeagleTerm.Capabilities.HttpCapabilityMethods.Format,
            // bctl http / MCP http_request: parse, maybe send, maybe open a panel; owns no stream.
            BeagleTerm.Capabilities.HttpCapabilityMethods.Request,
            BeagleTerm.Capabilities.HttpCapabilityMethods.CollectionsList,
            BeagleTerm.Capabilities.HttpCapabilityMethods.EnvironmentsList);
        Add((_, _) => Scoped("http-store", null),
            BeagleTerm.Capabilities.HttpCapabilityMethods.CollectionsSave,
            BeagleTerm.Capabilities.HttpCapabilityMethods.CollectionsSaveRequest,
            BeagleTerm.Capabilities.HttpCapabilityMethods.CollectionsDelete,
            BeagleTerm.Capabilities.HttpCapabilityMethods.EnvironmentsSave,
            BeagleTerm.Capabilities.HttpCapabilityMethods.EnvironmentsDelete);

        return p;
    }

    // ---- key shapes --------------------------------------------------------------------------

    /// <summary>The chain of a reattach key (<see cref="SessionManagerRegistry.IndexKeyFor"/>).</summary>
    private static string KeyChain(string indexKey) => "sm-key:" + indexKey;

    /// <summary>
    /// The chain of a session manager: its reattach key's when it was published under one, so a
    /// connect or stop naming the key and a request naming the id are ordered together; its own
    /// id's otherwise; the client's default session's when no id is given.
    /// </summary>
    private static string ManagerChain(string? managerId, Func<string, string?>? indexKeyOfManager)
    {
        if (string.IsNullOrEmpty(managerId)) return "sm:<default>";
        return indexKeyOfManager?.Invoke(managerId) is { Length: > 0 } indexKey
            ? KeyChain(indexKey)
            : "sm:" + managerId;
    }

    /// <summary>
    /// Namespaces a key by id-space so the same id in two id-spaces cannot share a chain.
    ///
    /// <para>
    /// A MISSING id does not mean "no stream" — it means the client's default one. The scheduler
    /// is already per-client, so one sentinel names "this client's default" without needing the
    /// client id itself.
    /// </para>
    /// </summary>
    private static string Scoped(string space, string? id)
        => space + ":" + (string.IsNullOrEmpty(id) ? "<default>" : id);

    private static string FileWriteKey(string? path, string? cwd)
    {
        if (string.IsNullOrEmpty(path)) return "<none>";
        string resolved;
        // A path the handler will refuse (traversal, an escape) still gets a deterministic key:
        // its own text. It is refused either way; it only has to stay ordered with its twins.
        try { resolved = FileRpcHandler.ResolveRemotePath(path, cwd); }
        catch (Exception) { resolved = path; }
        // One file, one chain, on a case-insensitive filesystem too.
        return OperatingSystem.IsWindows() ? resolved.ToUpperInvariant() : resolved;
    }

    /// <summary>
    /// Interactive byte-stream traffic: keystrokes and resizes for a PTY or pipe. These are
    /// always notifications and always cheap, and losing one is user-visible corruption — a
    /// dropped keystroke, a missed resize — with no error reply to surface (a notification has
    /// no id). A client whose 32 execution slots are all held by slow requests (file.serve
    /// waiting on its byte budget, sm.stop, acp.create) still has its typing delivered: these
    /// bypass the execution-slot wait entirely, bounded as ever by the pending queues and by
    /// their own ordering chain.
    /// </summary>
    public static bool IsByteStreamInput(string method) =>
        method is "session.input" or "process.input" or "session.resize" or "process.resize"
            or "process.ackOutput";

    /// <summary>
    /// Waits that only look: when their connection ends, they end too. Never add a method that takes or changes something
    /// (a message, a surface's answer): it would be lost between the two. <see cref="G.HistoryRequestApply"/> waits for the
    /// user, and a question nobody waits for must go; once it is allowed, the Apply no longer looks at the connection.
    /// <see cref="G.HistoryRequestTest"/> is the same.
    /// </summary>
    public static bool EndsWithItsConnection(string method) => method is "operation.wait" or "process.waitActivity" or G.HistoryRequestApply or G.HistoryRequestTest;

    /// <summary>
    /// Requests a client may abandon with <c>$/cancelRequest</c> (<see cref="ClientRequestCancellations"/>):
    /// side-effect-free reads that are superseded at keystroke rate and share a session's chain with
    /// <c>sm.exec</c>. Cancelling one skips it if still queued and stops its pipeline if running.
    /// Never add a method that mutates state: a cancel can land at any point in its handler. Two are here all the same,
    /// because what they leave is whole at any point: see below.
    /// </summary>
    public static bool IsCancellable(string method) =>
        method is "sm.getCompletions" or "ps.getCompletions" or "sm.commandHelp" or SmRpcHandler.EnhancePreviewMethod
            // The user typed on: the answer is about text that is gone, and the model call can stop.
            or "process.threadHint"
            // A search the user has typed past: stopping it frees the index server for the next.
            or BeagleTerm.Capabilities.CodeIntelCapabilityMethods.Search
            // The panel's Cancel. Its only effects are the exchange itself and a history entry; a
            // cancel that lands mid-send stops waiting for a request the user abandoned (a server
            // may still have acted on it, exactly as with curl and Ctrl+C).
            or BeagleTerm.Capabilities.HttpCapabilityMethods.Send
            // The Git panel's Cancel. Git is asked to stop, and what a download left is removed (GitServiceBase); each ref has
            // moved or has not. The remote may have taken a push already, which the panel says. Never G.Pull: it merges.
            or G.Fetch or G.Push;
}
