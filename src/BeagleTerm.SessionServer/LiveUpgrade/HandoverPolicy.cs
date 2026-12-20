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
/// <c>HandoverPolicyTests</c> until somebody has said which it is.
/// </summary>
internal static class HandoverPolicy
{
    private static readonly HashSet<string> Passed = new(StringComparer.Ordinal)
    {
        // Mail (posts.db, each mailbox in memory): an acknowledged message was offered again.
        "msg.send", "msg.ack", "msg.relay", "msg.registerInbox",
        // Posts, questions and surfaces (posts.db, in memory; a terminal's surfaces are in the manifest).
        "notice.post", "notice.read", "notice.dismiss", "notice.action", "notice.answer", "notice.withdraw",
        "post.post", "post.read", "post.dismiss", "post.action", "post.answer", "post.withdraw",
        "surface.post", "surface.publish", "surface.update", "surface.close", "surface.action", "surface.ack",
        // Desktops (desktops.db, the whole layout in memory).
        "desktop.create", "desktop.detach", "desktop.reattach", "desktop.shutdown", "desktop.rename", "desktop.setHomeHost",
        "desktop.reorder", "desktop.addProcess", "desktop.removeProcess", "desktop.setForeground", "desktop.updateProcess",
        "desktop.recordAttachment", "desktop.forgetAttachment", "desktop.moveProcess", "desktop.setPlacement", "desktop.setDockColumns",
        // What a terminal is called, does and waits for (in the manifest), and its end.
        "process.rename", "process.tag", "process.reportActivity", "process.reportWaits", "process.settleOutcome", "process.look",
        "process.pressBadge", "process.place", "process.queue", "process.kill",
        "pane.kill", "pane.setTitle", "pane.break", "pane.join", "pane.layout", "pane.renameWindow",
        "session.close", "session.rename", "operation.cancel",
        // An agent chat's queue and place, the review rules (files, read at start).
        "acp.queue", "acp.place", "acp.reviewRule", "acp.removeReviewRule",
        // Leases on this daemon's own table (see RuleFor) and its resources (files, read at start).
        "fleet.release", "fleet.addResource", "fleet.removeResource",
        // The vault, what it was asked to lend, and its backup settings (files and memory).
        "secret.put", "secret.update", "secret.delete", "secret.lease", "secret.revoke", "secret.restore",
        "secret.recovery.create", "secret.recovery.confirm", "secret.recovery.cancel",
        "secret.backup.configure", "secret.backup.hook.set", "secret.backup.hook.clear",
        // The other stores of a host.
        "backlog.add", "backlog.remove", "backlog.reorder", "backlog.update", "backlog.pause", "backlog.resume", "backlog.retry",
        "backlog.clear", "backlog.addSource", "backlog.removeSource",
        "project.pin", "project.forget", "check.report", "status.set", "status.clear", "turn.report", "events.emit",
        Leftovers.LeftoverRpcHandler.ModeMethod,
        HttpCapabilityMethods.CollectionsSave, HttpCapabilityMethods.CollectionsDelete,
        HttpCapabilityMethods.EnvironmentsSave, HttpCapabilityMethods.EnvironmentsDelete,
    };

    private static readonly HashSet<string> PassedUnwaited = new(StringComparer.Ordinal)
    {
        // Gives each process a grace to end.
        Leftovers.LeftoverRpcHandler.ReapMethod,
    };

    private static readonly HashSet<string> AskedAgain = new(StringComparer.Ordinal)
    {
        // A message is offered to a connection; a lease and a hold are its terminal's, waited for on it; a store request
        // waits for the user and is answered on the connection that asked.
        "msg.recv", "fleet.lease", "fleet.reserve", "secret.store",
    };

    private static readonly HashSet<string> HungUp = new(StringComparer.Ordinal)
    {
        // Both long-poll, carry what was heard (ack) or the renewal, and are repeated by every client that loses the connection.
        "surface.waitEvent", "fleet.renew",
    };

    private static readonly HashSet<string> Served = new(StringComparer.Ordinal)
    {
        // The daemon's own, and the plan of a stop or replace, which is this daemon's.
        "health", "auth", "server.shutdown", SessionServer.UpgradeMethod, SessionServer.ClientSupersedeMethod, ServerCapabilities.Method,
        Shutdown.ShutdownRpcHandler.Announce, Shutdown.ShutdownRpcHandler.Cancel, Shutdown.ShutdownRpcHandler.Status, Shutdown.ShutdownRpcHandler.PreviewMethod,
        // Terminals as streams: what is typed, resized or attached acts on the program or on this connection.
        "process.input", "process.resize", "process.ackOutput", "process.attach", "process.detach", "process.foreground", "process.background",
        "process.resume", "process.watch", "process.unwatch", "process.createReadonly", "process.feed", "process.openUrl",
        "session.attach", "session.detach", "session.resize", "session.input",
        // Sessions, conversations and database connections: rebuilt, resumed or ended with this daemon, never handed over.
        "acp.input", "acp.close", "acp.abort", "acp.permissionResponse", "acp.setConfigOption", "acp.setPermission", "acp.attach",
        "acp.detach", "acp.watch", "acp.unwatch", "acp.terminalKill", "ai.input", "ai.close", "ai.attach", "ai.detach",
        // Subscriptions, waits that change nothing, and what is tied to a connection (locks and signals among them).
        "events.subscribe", "events.unsubscribe", "operation.subscribe", "operation.wait", "fleet.subscribe", "fleet.unsubscribe",
        "desktop.subscribe", "desktop.directory", "browser.watch", "browser.unwatch", "browser.telemetry", "filetree.watch", "filetree.unwatch",
        "net.watch", "net.unwatch", "notice.waitAction", "post.wait", "process.waitActivity", "msg.signal", "msg.waitFor", "msg.lock", "msg.unlock",
        "status.configure",
        // Asked of, or answered by, a window connected to this daemon.
        "desktop.focus", "desktop.split", "desktop.forward", "desktop.forwardResult", "window.call", "window.callResult",
        "msg.forwardResult", "fleet.forwardResult", "fleet.leaseRows", "provenance.forwardResult", "smartcd.forwardResult",
        "secret.takeStore", "secret.answerStore",
        WebDeviceRpcHandler.Ask, WebDeviceRpcHandler.Pending, WebDeviceRpcHandler.Answer,
        WebDeviceRpcHandler.HostRegister, WebDeviceRpcHandler.HostList, WebDeviceRpcHandler.HostCall, WebDeviceRpcHandler.HostReply,
        // The machines' own queues and this daemon's picture of them, which a successor starts over: a hold ends with the
        // daemon that placed it, and an over-use incident is found again under a new id.
        "fleet.unreserve", "fleet.cancel", "fleet.retry", "fleet.startNow", "fleet.prio", "fleet.overuseReply",
        // Files and repositories of the host, which are on disk once written.
        "file.write", "http.send", "http.request", "secret.backup.now", "secret.backup.hook.test",
        // Reads.
        "process.list", "process.listActivity", "process.preview", "process.transcript", "process.unplaced", "process.resolvePath",
        "pane.list", "pane.windows", "session.list", "operation.get", "operation.list", "template.list", "shell.list",
        "acp.list", "acp.agents", "acp.reviewRules", "acp.terminalRead", "ai.list", "copilot.transcript",
        "msg.directory", "msg.waiting", "msg.status", "events.query", "check.list", "check.get", "status.list",
        "notice.list", "notice.get", "post.list", "post.get", "post.roundDiff", "surface.list", "surface.archiveList", "surface.archiveGet",
        "desktop.list", "desktop.resolve", "backlog.list", "backlog.sources",
        "project.identify", "project.list", "project.config", "project.summary",
        "fleet.status", "fleet.resources", "fleet.home", "fleet.allocation", "fleet.stats",
        "provenance.of", "provenance.describe", "provenance.bySocket", "smartcd.lookup",
        "secret.list", "secret.status", "secret.resolve", "secret.usage", "secret.credential", "secret.leasesFor",
        "secret.backup.status", "secret.backup.hook.log", "secret.restore.inspect",
        "file.stat", "file.read", "file.serve", "filetree.list", "filetree.stat", "net.listeners",
        Leftovers.LeftoverRpcHandler.ListMethod, BuildStatus.BuildStatusRpcHandler.Method, TelemetryRpcHandler.DrainMethod,
        HttpCapabilityMethods.History, HttpCapabilityMethods.Parse, HttpCapabilityMethods.Format,
        HttpCapabilityMethods.CollectionsList, HttpCapabilityMethods.EnvironmentsList,
    };

    /// <summary>
    /// Families served here throughout: <c>sm.*</c> and <c>ps.*</c> (a PowerShell session is rebuilt by the successor, which
    /// makes such requests wait until the old daemon has gone), and the capabilities that act on the host alone.
    /// </summary>
    private static readonly string[] ServedFamilies = ["sm.", "ps.", "db.", "git.", "code.", "paste.", "procinfo.", "agentcmd.", "serve.", "capabilities."];

    private static readonly string[] FleetTable = ["fleet.lease", "fleet.renew", "fleet.release", "fleet.addResource", "fleet.removeResource"];

    /// <summary>
    /// The rule for <paramref name="request"/>. <paramref name="ownsFleet"/>: this daemon keeps the lease table
    /// (<see cref="Fleet.FleetHome"/>). One that does not only relays those requests through its windows, which are
    /// connected here and not yet to the successor.
    /// </summary>
    public static HandoverRule RuleFor(JsonRpcRequest request, RpcWork? work, bool ownsFleet)
    {
        var rule = RuleFor(request.Method, work);
        return request.Method switch
        {
            // Looking takes nothing.
            "msg.recv" when IsTrue(request, "peek") => HandoverRule.Here,
            // Typing into a terminal waits for it to be idle.
            "msg.send" when request.GetStringParam("mode") == "typed" => HandoverRule.PassOnUnwaited,
            // Forgetting deletes the record the successor has read.
            "process.transcript" when IsTrue(request, "forget") => HandoverRule.PassOn,
            _ when !ownsFleet && FleetTable.Contains(request.Method) => HandoverRule.Here,
            _ => rule,
        };
    }

    internal static HandoverRule RuleFor(string method, RpcWork? work) =>
        work == RpcWork.NewWork ? HandoverRule.StartThere
        : AskedAgain.Contains(method) ? HandoverRule.AskAgain
        : HungUp.Contains(method) ? HandoverRule.HangUp
        : PassedUnwaited.Contains(method) ? HandoverRule.PassOnUnwaited
        : Passed.Contains(method) ? HandoverRule.PassOn
        : IsServed(method) ? HandoverRule.Here
        : HandoverRule.PassOn;

    private static bool IsServed(string method) =>
        Served.Contains(method) || ServedFamilies.Any(f => method.StartsWith(f, StringComparison.Ordinal));

    private static bool IsTrue(JsonRpcRequest request, string name) => request.GetParam(name) is { ValueKind: JsonValueKind.True };

    /// <summary>Whether somebody has said which rule <paramref name="method"/> falls under (new work says so where it is registered).</summary>
    internal static bool IsListed(string method, RpcWork work) => work == RpcWork.NewWork || Named.Contains(method) || IsServed(method)
        || (method.StartsWith("desktop.", StringComparison.Ordinal) && ConsoleOps.All.Contains(method["desktop.".Length..]));

    /// <summary>Every method named in a list, with duplicates: a method is in one.</summary>
    internal static IEnumerable<string> Named => Passed.Concat(PassedUnwaited).Concat(AskedAgain).Concat(HungUp).Concat(Served);
}
