using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Layout;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>What becomes of a request that reaches a daemon which is handing over (<see cref="HandoverGate"/>).</summary>
internal enum HandoverRule
{
    /// <summary>
    /// Served by this daemon throughout: it changes nothing a successor takes over. A read, a stream, or something that
    /// belongs to the connection or to what is cut off anyway.
    /// </summary>
    Here,

    /// <summary>
    /// Acts on a terminal, or reads the list of them: served by this daemon while it has them, so that typing never waits for an
    /// upgrade, and sent to the successor once that one has them. This daemon would say the terminal is not there.
    /// </summary>
    HereThenPassOn,

    /// <summary>
    /// The same for one that ties a terminal to the client's own connection, or is about a PowerShell session, which the successor
    /// serves only when this daemon has gone: left unanswered once the successor has the terminals, as <see cref="HangUp"/>.
    /// </summary>
    HereThenHangUp,

    /// <summary>
    /// A key with a number (<see cref="TypedKeys"/>): served by this daemon until the terminals are described, for the record of the
    /// numbers taken goes with them, then held, and typed by whichever daemon serves next.
    /// </summary>
    HereUntilDescribed,

    /// <summary>Changes what is handed over: waited for before the hand-over, held during it, then sent to the successor, whose answer the client gets.</summary>
    PassOn,

    /// <summary>The same, but one under way is not waited for: it can take as long as another machine or the user does.</summary>
    PassOnUnwaited,

    /// <summary>
    /// Held, then refused as <c>upgrading</c>: nothing was done, and the client is to ask again itself. For a request whose
    /// answer ties something to the client's own connection, which the successor does not have.
    /// </summary>
    AskAgain,

    /// <summary>Held, then left unanswered: its clients ask again by themselves when the connection ends, which it is about to.</summary>
    HangUp,

    /// <summary>
    /// Starts new work (<see cref="RpcWork.NewWork"/>): held, then refused as a draining daemon refuses it, which the window
    /// answers by starting it on the new server.
    /// </summary>
    StartThere,
}

/// <summary>
/// Which rule each request falls under: one table, so "what happens to it during a live upgrade" is decided in one place for
/// every store. A method in no list falls under <see cref="HandoverRule.PassOn"/>, the safe side, and fails
/// <c>HandoverGateTests</c> until somebody has said which it is.
/// </summary>
internal static class HandoverPolicy
{
    private static readonly HashSet<string> Passed = new(StringComparer.Ordinal)
    {
        // Mail (posts.db, each mailbox in memory): an acknowledged message was offered again.
        "msg.send", "msg.ack", "msg.relay", "msg.registerInbox",
        // An item from another host. Handed over twice it is answered as the first time.
        "delivery.accept",
        // What the user gives for a host that is away, and how an item ended, which can put a notice in the user's Inbox or take
        // one back (posts.db, in memory). The same item again is the same item.
        "delivery.give", "delivery.takeBack", "delivery.cancelDevice", "delivery.settle",
        // Posts, questions and surfaces (posts.db, in memory; a terminal's surfaces are in the manifest).
        "notice.post", "notice.read", "notice.snooze", "notice.dismiss", "notice.action", "notice.answer", "notice.withdraw", "notice.takeOver",
        "post.post", "post.read", "post.snooze", "post.dismiss", "post.action", "post.answer", "post.withdraw",
        "surface.post", "surface.publish", "surface.update", "surface.close", "surface.action", "surface.ack",
        "surface.usePick", "surface.cancelPick",
        // Desktops (desktops.db, the whole layout in memory).
        "desktop.create", "desktop.detach", "desktop.reattach", "desktop.shutdown", "desktop.rename", "desktop.setHomeHost",
        "desktop.reorder", "desktop.addProcess", "desktop.removeProcess", "desktop.setForeground", "desktop.updateProcess",
        "desktop.recordAttachment", "desktop.forgetAttachment", "desktop.changePaneTabs", "desktop.moveProcess", "desktop.setPlacement", "desktop.setDockColumns",
        "desktop.saveLayout", "desktop.openLayout", "desktop.startWaiting",
        // What a terminal is called, does and waits for (in the manifest), and its end. Killing one takes a grace, then a wait for the
        // kernel: over 5 s only for a program that cannot be killed, or several stubborn ones in one pane.kill. Waited for all the same, as
        // desktop.shutdown is: what comes after the stop (the check marked cancelled, the desktop's rows forgotten) is handed over.
        "process.rename", "process.tag", "process.reportActivity", "process.reportWaits", "process.settleOutcome", "process.setAttention", "process.look",
        "process.pressBadge", "process.place", "process.queue", "process.kill",
        "pane.kill", "pane.setTitle", "pane.break", "pane.join", "pane.layout", "pane.renameWindow",
        "session.close", "operation.cancel", "operation.repaired",
        // An agent chat's queue and place, the review rules (files, read at start).
        "acp.queue", "acp.place", "acp.reviewRule", "acp.removeReviewRule",
        // The vault, what it was asked to lend, and its backup settings (files and memory). A lease is recorded, not asked for:
        // the window asked the user before. A store, a delivery change and a restore ask the user where there is no vault, and a
        // terminal's, with its backup folder and hook, do so everywhere (SecretRpcHandler.HandoverRuleOf says so).
        "secret.put", "secret.update", "secret.delete", "secret.store", "secret.setDelivery", "secret.lease", "secret.revoke", "secret.restore",
        "secret.recovery.create", "secret.recovery.confirm", "secret.recovery.cancel",
        "secret.backup.hook.set", "secret.backup.hook.clear",
        // The other stores of a host.
        "backlog.add", "backlog.remove", "backlog.reorder", "backlog.update", "backlog.pause", "backlog.resume", "backlog.limit", "backlog.retry",
        "backlog.clear", "backlog.choseHost", "backlog.takeHere", "backlog.addSource", "backlog.updateSource", "backlog.removeSource",
        "backlog.setPlan", "backlog.releaseFiles", "backlog.planNow", "backlog.start", "backlog.hold", "backlog.finish", "backlog.stayOpen", "backlog.reopen", "backlog.planSettings", "backlog.mergeBranch", "backlog.settleBranches", "backlog.dropBranch",
        BeagleTerm.Capabilities.ClaudeConversationMethods.Rename,
        "project.pin", "project.forget", "check.report", "turn.report", "events.emit",
        // A terminal's status-bar items (in memory; in the manifest).
        "status.set", "status.clear",
        // UI actions: an installed one is a file, written before the answer; a terminal's lives in memory and is in the manifest.
        "action.register", "action.remove",
        PromptCache.PromptCacheRpcHandler.SetMethod, CommandPolicy.CommandPolicyRpcHandler.SetMethod,
        Leftovers.LeftoverRpcHandler.ModeMethod, Containers.ContainerRpcHandler.SettingMethod, Cleanup.CleanupRpcHandler.SettingMethod, Branches.MergedCleanupRpcHandler.SettingMethod, Shutdown.SavedScreensRpcHandler.SetMethod,
        // A small file each, written before the answer.
        Lifetimes.LifetimeRpcHandler.RecordMethod, Lifetimes.LifetimeRpcHandler.ForgetMethod,
        // The proof of a task, and what is asked for: one file each, written before the answer.
        Proof.ProofRpcHandler.SkipMethod, Proof.ProofRpcHandler.AcceptMethod, Proof.ProofRpcHandler.SetMethod, Proof.ProofRpcHandler.WriteMethod,
        // Add-ons: a change rewrites addons.kdl and starts or ends one; the successor's supervisor is the one that acts.
        "addon.add", "addon.switch", "addon.remove", "addon.enable", "addon.disable", "addon.restart",
        "service.add", "service.remove", "service.start", "service.stop", "service.restart", "service.attach",
        HttpCapabilityMethods.CollectionsSave, HttpCapabilityMethods.CollectionsSaveRequest, HttpCapabilityMethods.CollectionsDelete,
        HttpCapabilityMethods.EnvironmentsSave, HttpCapabilityMethods.EnvironmentsDelete,
    };

    private static readonly HashSet<string> PassedUnwaited = new(StringComparer.Ordinal)
    {
        // Gives each process a grace to end.
        Leftovers.LeftoverRpcHandler.ReapMethod,
        // Gives each container its time to end, or waits until it is ready; what was stopped is on disk for the successor.
        Containers.ContainerRpcHandler.StopIdleMethod, Containers.ContainerRpcHandler.StartMethod,
        // Each step is on disk before it is done, and the successor's next pass finishes it.
        Cleanup.CleanupRpcHandler.RunMethod, Cleanup.CleanupRpcHandler.UndoMethod,
        // On record first; then it may open the agent's terminal again.
        Proof.ProofRpcHandler.SendBackMethod,
        // On record before anything is made, and asked for again it goes on where it stopped.
        Branches.MergedCleanupRpcHandler.UndoMethod,
        // Saves the folder, then makes the first backup there, with the user's own command after it.
        "secret.backup.configure",
    };

    private static readonly HashSet<string> AskedAgain = new(StringComparer.Ordinal)
    {
        // A message is offered to a connection.
        "msg.recv",
    };

    private static readonly HashSet<string> HungUp = new(StringComparer.Ordinal)
    {
        // A long poll that carries what was heard (ack), repeated by every client that loses the connection.
        "surface.waitEvent", "surface.waitPick",
    };

    private static readonly HashSet<string> ServedThenPassed = new(StringComparer.Ordinal)
    {
        // Acts on the program in a terminal.
        "process.input", "process.answerPrompt", "process.takeUnread", ProcessRpcHandler.TypingMethod, "process.resize", "session.input", "session.resize",
        // Reads what this daemon forgets with the terminals: a list without them says that they ended.
        "process.list", "process.listActivity", "process.preview", "process.unplaced", "process.describeWork",
        "process.threadDiff", "process.threadHint", "process.resolvePath", "pane.list", "pane.windows", "session.list", "msg.directory",
        "operation.get", "operation.list",
    };

    private static readonly HashSet<string> ServedThenHungUp = new(StringComparer.Ordinal)
    {
        // A terminal's stream belongs to the connection it was asked for on.
        "process.attach", "process.detach", "process.foreground", "process.background", "process.resume", "process.watch", "process.unwatch",
        "process.createReadonly", "process.feed", "process.openUrl", "process.followUrl", "session.attach", "session.detach",
        // The successor answers for a chat this daemon cut off only once it has exited, so it can't wait for that answer.
        "process.transcript",
    };

    private static readonly HashSet<string> Served = new(StringComparer.Ordinal)
    {
        // The daemon's own, and the plan of a stop or replace, which is this daemon's: a successor has never heard of its id. That
        // holds for the answer to its question (GoOn) too. It can save for ten seconds first, and no hand-over waits for that.
        "health", "auth", "server.shutdown", SessionServer.UpgradeMethod, SessionServer.ClientSupersedeMethod, ServerCapabilities.Method,
        Shutdown.ShutdownRpcHandler.Announce, Shutdown.ShutdownRpcHandler.GoOn, Shutdown.ShutdownRpcHandler.Cancel, Shutdown.ShutdownRpcHandler.Status, Shutdown.ShutdownRpcHandler.PreviewMethod,
        // What this connection has taken of a terminal's output: nothing to take back once the terminal has moved.
        "process.ackOutput",
        // Sessions, conversations and database connections: rebuilt, resumed or ended with this daemon, never handed over.
        "acp.input", "acp.close", "acp.abort", "acp.permissionResponse", "acp.setConfigOption", "acp.setPermission", "acp.attach",
        "acp.detach", "acp.watch", "acp.unwatch", "acp.terminalKill",
        // Subscriptions, waits that change nothing, and what is tied to a connection (locks and signals among them).
        "events.subscribe", "events.unsubscribe", "operation.subscribe", "operation.wait",
        FormatsRpcHandler.ReportMethod, FormatsRpcHandler.GetMethod,
        "desktop.subscribe", "desktop.directory", "browser.watch", "browser.unwatch", "browser.telemetry", "filetree.watch", "filetree.unwatch",
        "net.watch", "net.unwatch", "notice.waitAction", "post.wait", "process.waitActivity", "msg.signal", "msg.waitFor", "msg.lock", "msg.unlock",
        "status.configure",
        // A page on its way in is its connection's, and is sent again on the next one; a page read is a read.
        "page.begin", "page.part", "page.read",
        // The same for a file of a task's proof; whole, it is on disk before the answer.
        Proof.ProofRpcHandler.BeginMethod, Proof.ProofRpcHandler.PartMethod, Proof.ProofRpcHandler.ReadMethod, Proof.ProofRpcHandler.ListMethod, Proof.ProofRpcHandler.SettingsMethod,
        // Read from the outbox's file on every call. Who carries mail and who watches the list is known by connection, and a window
        // says so again on the next one; a claim is its connection's, and none is granted once the mailboxes are frozen.
        "delivery.courier", "delivery.pending", "delivery.claim", "delivery.given",
        // Asked of, or answered by, a window connected to this daemon.
        "desktop.focus", "desktop.split", "desktop.forward", "desktop.forwardResult", "window.call", "window.callResult",
        "msg.forwardResult", "provenance.forwardResult", "smartcd.forwardResult",
        "secret.takeStore", "secret.answerStore",
        WebDeviceRpcHandler.Ask, WebDeviceRpcHandler.Pending, WebDeviceRpcHandler.Answer,
        WebDeviceRpcHandler.HostRegister, WebDeviceRpcHandler.HostList, WebDeviceRpcHandler.HostCall, WebDeviceRpcHandler.HostReply,
        // Files and repositories of the host, which are on disk once written.
        "file.write", "file.place", "file.placeTree", "http.send", "http.request", "secret.backup.now", "secret.backup.hook.test",
        "goal.create", "goal.edit", "goal.delete", "goal.restore", "goal.link", "goal.unlink", "goal.merge", "goal.suggest", "goal.take", "goal.refuse", "piece.correct",
        // Reads.
        "template.list", "shell.list",
        "acp.list", "acp.agents", "acp.conversations", "acp.reviewRules", "acp.terminalRead", "copilot.transcript", "chat.history",
        "msg.waiting", "msg.status", "events.query", "check.list", "check.get", "status.list",
        "action.list", "action.get",
        "notice.list", "notice.get", "notice.owner", "post.list", "post.get", "post.roundDiff", "surface.list", "surface.archiveList", "surface.archiveGet",
        "desktop.list", "desktop.resolve", "desktop.layouts", "backlog.list", "backlog.plan", "backlog.graph", "backlog.fit", "backlog.files", "backlog.unassigned", "backlog.sources", "backlog.branches",
        "project.identify", "project.list", "project.config", "project.summary", "project.work", "project.attention", "project.overview", "machines.outlook", "accounts.outlook",
        "project.goals", "goal.records", "goal.history", "project.talk.options", "project.talk.launch",
        "provenance.of", "provenance.describe", "provenance.bySocket", "smartcd.lookup",
        "secret.list", "secret.status", "secret.resolve", "secret.usage", "secret.credential", "secret.leasesFor",
        "secret.backup.status", "secret.backup.hook.log", "secret.restore.inspect",
        "file.stat", "file.read", "file.serve", "file.complete", "filetree.list", "filetree.stat", "net.listeners",
        "addon.list", "service.list", "addon.hooked", "addon.offers", PromptCache.PromptCacheRpcHandler.ListMethod,
        CommandPolicy.CommandPolicyRpcHandler.JudgeMethod, CommandPolicy.CommandPolicyRpcHandler.GetMethod, Leftovers.LeftoverRpcHandler.ListMethod, Lifetimes.LifetimeRpcHandler.ShowMethod, Containers.ContainerRpcHandler.ListMethod, Cleanup.CleanupRpcHandler.ListMethod, Conversations.ConversationRpcHandler.ListMethod, Branches.MergedCleanupRpcHandler.ListMethod, Shutdown.SavedScreensRpcHandler.GetMethod, BuildStatus.BuildStatusRpcHandler.Method, TelemetryRpcHandler.DrainMethod,
        HubGuard.HubStepGuard.Method,
        HttpCapabilityMethods.History, HttpCapabilityMethods.Parse, HttpCapabilityMethods.Format,
        HttpCapabilityMethods.CollectionsList, HttpCapabilityMethods.EnvironmentsList,
    };

    /// <summary>
    /// Families served here throughout: <c>ps.*</c> (a PowerShell session is rebuilt by the successor), and the capabilities that act
    /// on the host alone.
    /// </summary>
    private static readonly string[] ServedFamilies = ["ps.", "db.", "git.", "code.", "paste.", "procinfo.", "agentcmd.", "serve.", "start.", "firstTask.", "claudeacct.", "claudeconv.", "capabilities."];

    /// <summary>
    /// <see cref="HandoverRule.HereThenHangUp"/>: a session manager's list of its terminals, and its stop, are wrong once those have
    /// moved, and the successor makes such a request wait until this daemon has gone.
    /// </summary>
    private const string SessionManagers = "sm.";

    /// <summary>
    /// The rule for <paramref name="request"/>. <paramref name="declared"/>: what the handler that serves it says
    /// (<see cref="RpcHandlerBase.HandoverRuleOf"/>), for one whose rules depend on more than the method; it comes first.
    /// </summary>
    public static HandoverRule RuleFor(JsonRpcRequest request, RpcWork? work, HandoverRule? declared = null)
    {
        if (declared is { } said) return said;
        var rule = request.Method == "process.input" && request.GetParam("typed") is { ValueKind: JsonValueKind.Object }
            ? HandoverRule.HereUntilDescribed : RuleFor(request.Method, work);
        // Asks the user before anything is done, and waits for the answer (OwnershipGuard, UserConsent).
        if (rule is HandoverRule.PassOn or HandoverRule.PassOnUnwaited or HandoverRule.HereUntilDescribed && ForcesUser(request)) return HandoverRule.AskAgain;
        return request.Method switch
        {
            // Looking takes nothing.
            "msg.recv" when IsTrue(request, "peek") => HandoverRule.Here,
            // Typing into a terminal waits for it to be idle.
            "msg.send" when request.GetStringParam("mode") == "typed" => HandoverRule.PassOnUnwaited,
            // Waits for another host's answer. What is sent is in the file before that.
            "msg.send" when request.GetStringParam("to")?.Contains('/') == true => HandoverRule.PassOnUnwaited,
            // Forgetting deletes the record the successor has read.
            "process.transcript" when IsTrue(request, "forget") => HandoverRule.PassOn,
            _ => rule,
        };
    }

    internal static HandoverRule RuleFor(string method, RpcWork? work) =>
        work == RpcWork.NewWork ? HandoverRule.StartThere
        : AskedAgain.Contains(method) ? HandoverRule.AskAgain
        : HungUp.Contains(method) ? HandoverRule.HangUp
        : PassedUnwaited.Contains(method) ? HandoverRule.PassOnUnwaited
        : Passed.Contains(method) ? HandoverRule.PassOn
        : ServedThenPassed.Contains(method) ? HandoverRule.HereThenPassOn
        : ServedThenHungUp.Contains(method) || method.StartsWith(SessionManagers, StringComparison.Ordinal) ? HandoverRule.HereThenHangUp
        : IsServed(method) ? HandoverRule.Here
        : HandoverRule.PassOn;

    private static bool IsServed(string method) =>
        Served.Contains(method) || ServedFamilies.Any(f => method.StartsWith(f, StringComparison.Ordinal));

    /// <summary>Asks the user before anything is done, and answers the connection that asked.</summary>
    internal static bool ForcesUser(JsonRpcRequest request) => request.GetParam("force") is { } force && (force.ValueKind == JsonValueKind.Array
        ? force.EnumerateArray().Any(IsUser) : IsUser(force));

    private static bool IsUser(JsonElement e) => e.ValueKind == JsonValueKind.String && e.GetString() == OwnershipGuard.ForceUser;

    private static bool IsTrue(JsonRpcRequest request, string name) => request.GetParam(name) is { ValueKind: JsonValueKind.True };

    /// <summary>Whether somebody has said which rule <paramref name="method"/> falls under (new work says so where it is registered).</summary>
    internal static bool IsListed(string method, RpcWork work) => work == RpcWork.NewWork || Named.Contains(method) || IsServed(method) || method.StartsWith(SessionManagers, StringComparison.Ordinal)
        || (method.StartsWith("desktop.", StringComparison.Ordinal) && ConsoleOps.All.Contains(method["desktop.".Length..]));

    /// <summary>Every method named in a list, with duplicates: a method is in one.</summary>
    internal static IEnumerable<string> Named => Passed.Concat(PassedUnwaited).Concat(AskedAgain).Concat(HungUp).Concat(ServedThenPassed).Concat(ServedThenHungUp).Concat(Served);
}
