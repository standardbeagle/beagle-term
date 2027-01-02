using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every place the code asks "is this the user's window?" is listed here, with whether it needs the
/// user's LOCAL window (<c>ServerClient.IsLocalWindow</c>) or any window, a remote one included
/// (<c>IsWindow</c>), and why.
///
/// <para>
/// A remote window is the user on another device, relayed by the web host (<c>BeagleTerm --serve</c>):
/// it hears activity, surfaces and notices, and may answer for the user where a phone may. Some acts
/// must happen in front of the computer: approving a secret store, releasing another's lease as the
/// user, being handed a <c>window.call</c> or a forwarded desktop edit, holding a browser panel, acting
/// as one of the user's terminals, proving a spawn's parent — and, when pairing lands, approving a new
/// device. Those use <c>IsLocalWindow</c>.
/// </para>
/// <para>
/// This fails on a window check it has not been told about (decide which it is, and add it), on a
/// listed site that no longer matches (delete or re-key it), and on a site listed as local that does not
/// ask <c>IsLocalWindow</c>. Scanned: <c>src/**/*.cs</c>, comments and strings stripped, keyed by file
/// and normalized line, never a line number.
/// </para>
/// </summary>
public class WindowAuthorityInvariantTests
{
    private static readonly Regex WindowCheck = new(@"\bIs(Local)?Window\b", RegexOptions.Compiled);

    private enum Needs { Local, Any, Definition }

    private const string Ss = "src/BeagleTerm.SessionServer/";

    /// <summary><c>&lt;relpath&gt;::&lt;normalized line&gt;</c> → what it needs, and why.</summary>
    private static readonly Dictionary<string, (Needs Needs, string Why)> Sites = new(StringComparer.Ordinal)
    {
        [Ss + "Backlog/BacklogItem.cs::&& !caller.IsWindow && (caller.ProcessId ?? ByProgram) == (AddedBy ?? (SourceId is null ? null : ByProgram));"] =
            (Needs.Any, "a window is the user, who needs no leave to replace a plan's question; the phone may too"),
        [Ss + "Backlog/BacklogRpcHandler.cs::client.IsWindow ? BacklogItem.ByWindow : CallerIdentity.Of(client, request).ProcessId ?? BacklogItem.ByProgram, settles, UnassignedHost: unassignedHost,"] =
            (Needs.Any, "records that the user added the item, from the phone too"),
        [Ss + "Backlog/BacklogRpcHandler.Branches.cs::var by = client.IsWindow ? \"the user\" : caller is null ? \"a program\" : NameOfTerminal(caller) ?? \"an agent\";"] =
            (Needs.Any, "backlog.dropBranch: only the name that goes on record with the drop; it allows nothing, and DeviceGate refuses a phone"),
        [Ss + "Backlog/BacklogRpcHandler.Close.cs::var (outcome, item, why) = await Service.ReopenAsync(id, ct, client.IsWindow).ConfigureAwait(false);"] =
            (Needs.Any, "backlog.reopen: only the user's own Reopen passes the pause and the limit of agents, from the desktop or a phone that may start agents"),
        [Ss + "Backlog/BacklogRpcHandler.Ready.cs::else if (!client.IsWindow && Service.Store.Get(id) is { Plan.Questions.Count: > 0 } asks && (!asks.PlanAnswered || Service.WritesNextPlan(asks))"] =
            (Needs.Any, "backlog.setPlan: an agent must not take a question to the user away, nor an answer from this host's planner; the user's phone may"),
        [Ss + "Backlog/BacklogRpcHandler.Ready.cs::var (outcome, item, why) = await Service.ReleaseFilesAsync(id, [.. paths.OfType<string>()], CallerIdentity.Of(client, request).ProcessId, client.IsWindow, ct).ConfigureAwait(false);"] =
            (Needs.Any, "backlog.releaseFiles: an agent lets go of its own item's files only; the user of any item's, from the phone too"),
        [Ss + "Backlog/BacklogRpcHandler.Ready.cs::else await AnswerAsync(client, request, () => With(Service.AskForPlan(id, client.IsWindow)), ct);"] =
            (Needs.Any, "backlog.planNow: an agent must not plan the user's open question or hold away; the user's phone may"),
        [Ss + "Backlog/BacklogRpcHandler.Ready.cs::else await AnswerAsync(client, request, () => With(Service.StartNext(id, revision, client.IsWindow)), ct);"] =
            (Needs.Any, "backlog.start: only the user's own Start now passes the limit of agents, from the desktop or a phone that may start agents"),
        [Ss + "Backlog/BacklogRpcHandler.Ready.cs::var (outcome, item) = move is null ? Service.SetHeld(id, held.GetBoolean(), client.IsWindow)"] =
            (Needs.Any, "backlog.hold: what the user held back, only the user lets go on, from the desktop or a phone that may start agents"),
        [Ss + "Backlog/BacklogRpcHandler.cs::if (!client.IsWindow)"] =
            (Needs.Any, "backlog.choseHost: what the Add form opens with next time is the user's choice, not an agent's"),
        [Ss + "Backlog/BacklogRpcHandler.cs::if (client.IsWindow && !moved)"] =
            (Needs.Any, "backlog.add: only what the user queued is kept as the form's last choice"),
        [Ss + "Backlog/BacklogRpcHandler.cs::if (!client.IsWindow || Pairs(given, \"question\", \"answer\", BacklogService.MaxAnswers, BacklogService.MaxAnswerText) is not { } pairs)"] =
            (Needs.Any, "backlog.add: only the window passes on what the user answered on the host an item comes from"),
        [Ss + "Backlog/BacklogRpcHandler.cs::source ?? new BacklogSource(\"client\", null, null), held, client.IsWindow && !agentsHold, answers,"] =
            (Needs.Any, "backlog.add: whose hold it is, so that an agent can't let go on what the user held back"),
        [Ss + "Backlog/BacklogRpcHandler.cs::var (outcome, item) = Service.Update(id, priority, title, prompt, client.IsWindow, changesStart ? StartsOn : null);"] =
            (Needs.Any, "backlog.update: an agent must not drop the user's open question with another task"),
        [Ss + "Backlog/BacklogRpcHandler.cs::var outcome = sources.Add(kind!, entry.Key, entry.Name, settings, start(new SourceStart()), client.IsWindow);"] =
            (Needs.Any, "backlog.addSource: an agent's second source of a tracker whose agy asks for permission asks too; the user's phone may choose"),
        [Ss + "Backlog/BacklogRpcHandler.cs::var outcome = sources.Update(id, change, client.IsWindow);"] =
            (Needs.Any, "backlog.updateSource: only the user ends that a source's agy asks for permission, from the desktop or a phone, as an /acp chat's Allow all is"),
        [Ss + "Backlog/BacklogRpcHandler.cs::var outcome = sources.Remove(id, client.IsWindow);"] =
            (Needs.Any, "backlog.removeSource: a source whose agy asks for permission would ask no more when it is added again"),
        [Ss + "Capabilities/GitRpcHandler.cs::if (!CallerIdentity.Of(client, request).IsWindow)"] =
            (Needs.Any, "git.history edit/goto/apply/goback/forget/settle: the user's draft and branch are the user's to change, from any of their windows; an agent is refused"),
        [Ss + "Proof/ProofRpcHandler.cs::if (CallerIdentity.IsTerminal(client, request) || (window && !client.IsWindow)) throw new ProofService.Refusal(\"terminal-refused\", $\"Only the user {does}\");"] =
            (Needs.Any, "proof.accept, proof.sendBack and proof.write: the user's word on what an agent brought, from the desktop or a phone that may answer, and texts from their accounts"),
        [Ss + "CallerIdentity.cs::if (client.IsWindow) _ = client.WriteLineAsync(line, CancellationToken.None);"] =
            (Needs.Any, "TellWindows: a notice without contents that there is something new to look at, for any of the user's windows"),
        // ---- local window only ------------------------------------------------------------------
        [Ss + "CommandPolicy/CommandPolicyRpcHandler.cs::if (!client.TryDeclareWindow(request) || !client.IsLocalWindow)"] =
            (Needs.Local, "commandPolicy.set: what Claude may run unasked is widened at the computer, never by an agent or from a phone"),
        [Ss + "Secrets/SecretRpcHandler.Backup.cs::var windows = _clients?.Values.Where(c => c.IsLocalWindow).ToArray() ?? [];"] =
            (Needs.Local, "who is told that the vault changed (without a name): the windows on this computer lend its secrets to the other hosts"),
        [Ss + "Secrets/SecretRpcHandler.Store.cs::var windows = _clients?.Values.Where(c => c.Id != client.Id && c.IsLocalWindow).ToArray() ?? [];"] =
            (Needs.Local, "who is asked to approve a secret store: a secret is approved at the computer"),
        [Ss + "Secrets/SecretRpcHandler.cs::if (client.IsLocalWindow) await handler(client, request, ct);"] =
            (Needs.Local, "secret.takeStore / secret.answerStore: only a local window takes the values or answers"),
        [Ss + "Fleet/FleetRpcHandler.cs::if (!client.IsLocalWindow) return (null, \"no-identity\");"] =
            (Needs.Local, "onBehalfOf: the desktop window relays for a remote host's process; a phone speaks for no process"),
        [Ss + "Fleet/FleetRpcHandler.cs::var byUser = client.IsLocalWindow && request.GetStringParam(\"force\") == \"user\" && request.GetParam(\"onBehalfOf\") is null;"] =
            (Needs.Local, "releasing another's lease as the user"),
        [Ss + "Fleet/FleetRpcHandler.Allocation.cs::if (client.IsLocalWindow && request.GetParam(\"onBehalfOf\") is null) return (null, true, null);"] =
            (Needs.Local, "reserving or cancelling allocations as the user"),
        [Ss + "Fleet/FleetRpcHandler.cs::if (!client.IsLocalWindow) { await FailAsync(client, request, \"no-identity\", ct); return; }"] =
            (Needs.Local, "fleet.hostRead: the desktop window reads this host's tman for its own daemon; a phone does not"),
        [Ss + "Fleet/FleetRpcHandler.WindowKey.cs::if (!client.IsLocalWindow || CallerIdentity.Of(client, request).ProcessId is not null)"] =
            (Needs.Local, "fleet.windowKey: the key a host checks the user's clicks with is the desktop window's; a phone signs nothing"),
        [Ss + "Fleet/FleetRpcHandler.Mirror.cs::if (!client.IsLocalWindow) { await FailAsync(client, request, \"no-identity\", ct); return; }"] =
            (Needs.Local, "fleet.leaseRows: the desktop window carries the lease table's rows to the panel's daemon; a phone does not"),
        [Ss + "BrowserWatchRpcHandler.cs::if (!client.IsLocalWindow || !_windows.IsLocalWindow(client.Id))"] =
            (Needs.Local, "browser panel telemetry comes from the desktop window that holds the panel"),
        [Ss + "DesktopRpcHandler.Live.cs::() => client.IsLocalWindow,"] =
            (Needs.Local, "the desktop feed routes window requests (window.call, desktop.forward, focus, split) to local windows only"),
        [Ss + "DesktopRpcHandler.Live.cs::if (!_feed.IsLocalWindow(client.Id))"] =
            (Needs.Local, "desktop.directory: a window reporting other hosts' desktops is the desktop window"),
        [Ss + "CallerIdentity.cs::if (caller.IsLocalWindow && !string.IsNullOrEmpty(claimed) && resolve(claimed) is { } chosen) return (chosen, null);"] =
            (Needs.Local, "acting AS a terminal (as/from): a remote window acts as the user, never as one of the user's terminals"),
        [Ss + "ProcessRpcHandler.Lineage.cs::var proven = parentPid is not null && (spawner.ProcessId == parentPid || spawner.IsLocalWindow);"] =
            (Needs.Local, "binding a child's lifetime to a parent: no spawning from a phone"),
        [Ss + "TerminalInputWriter.cs::if (client.IsLocalWindow && !device) return UserKeys;"] =
            (Needs.Local, "process.input: the local window's keys are the draft; a remote window's (or a relayed device's) take the device keys"),
        [Ss + "ProcessRpcHandler.cs::if (client.IsLocalWindow && !device)"] =
            (Needs.Local, "process.input at a stopped program: only the wording of the refusal. The local window shows the stop itself; a phone is told why"),

        [Ss + "Surfaces/SurfaceRpcHandler.cs::if (!client.IsLocalWindow)"] =
            (Needs.Local, "a consent card answered by a remote window: only a UserConsent question, and only with the web host's " +
                          "verified device (approvedBy, a WebAuthn assertion) — recorded with it; the local window answers as itself"),

        [Ss + "Surfaces/SurfaceRpcHandler.Picks.cs::Store.WindowConnected = () => _subscribers.Values.Any(c => c.IsLocalWindow);"] =
            (Needs.Local, "whether a table can wait for ticked rows: a phone shows no table beside a prompt"),
        [Ss + "Surfaces/SurfaceRpcHandler.Picks.cs::if (!client.IsLocalWindow) { await WindowOnlyAsync(client, request, ct); return; }"] =
            (Needs.Local, "surface.usePick: the rows feed the command that waits at the user's own prompt, so they are chosen at the computer"),
        [Ss + "Surfaces/SurfaceRpcHandler.cs::if (_subscribers.TryRemove(clientId, out var left) && left.IsLocalWindow) Store.PicksMoved();"] =
            (Needs.Local, "a table's wait is told that the window left; a phone never showed it"),
        [Ss + "Surfaces/SurfaceRpcHandler.cs::if (client.IsLocalWindow) Store.WindowSettled();"] =
            (Needs.Local, "a table's wait is told that a window came; a phone does not show it"),

        [Ss + "Capabilities/UiActions/UiActionRpcHandler.cs::var userApproved = client.IsLocalWindow;"] =
            (Needs.Local, "action.remove of an installed or bundled action as the user: the local window is the user; a terminal asks them (UserConsent), a phone may not"),
        [Ss + "SessionServer.Wiring.cs::LocalWindows = () => _clients.Values.Where(c => c.IsLocalWindow),"] =
            (Needs.Local, "action.resulted for a terminal's run with no window showing that terminal: the desktop window opens its terminal"),
        [Ss + "Capabilities/ClaudeAccounts/ClaudeAccountsRpcHandler.cs::if (client.IsLocalWindow) return true;"] =
            (Needs.Local, "claudeacct.login/loginCancel/resume/announce: a sign-in replaces a folder's account and its page opens in a browser at the computer"),

        [Ss + "FirstTask/FirstTaskRpcHandler.cs::if (!client.IsLocalWindow || !ProcessRpcHandler.StartedByThePerson(client, request)) return null;"] =
            (Needs.Local, "firstTask.happened: the first task is what the person did at this computer, where the question it opens is asked"),
        [Ss + "FirstTask/FirstTaskRpcHandler.cs::if (client.TryDeclareWindow(request) && client.IsLocalWindow) return true;"] =
            (Needs.Local, "firstTask.get/note: the usage-statistics question is this computer's; a phone neither asks it nor says it may be asked"),

        [Ss + "StatusItems/StatusRpcHandler.cs::if (!client.IsLocalWindow)"] =
            (Needs.Local, "status.configure: choosing commands a host runs on its own, on a timer, is the desktop window's (docs/features/status-items.md)"),

        [Ss + "MessageRpcHandler.Bridge.cs::if (!client.IsLocalWindow)"] =
            (Needs.Local, "msg.relay: enqueueing a message as another host's process, which only the desktop window can vouch for (as fleet onBehalfOf)"),
        [Ss + "MessageRpcHandler.Bridge.cs::if (!client.IsLocalWindow && from.ProcessId is { } owner && from.Host is null && caller.ProcessId != owner)"] =
            (Needs.Local, "msg.status: the relaying desktop window may ask after any message it relayed; a terminal only after its own"),
        [Ss + "MessageRpcHandler.Bridge.cs::var mine = ids.Where(id => Mailboxes.Recall(id) is { } s && (client.IsLocalWindow || s.From.ProcessId is null || s.From.ProcessId == caller.ProcessId))"] =
            (Needs.Local, "msg.status for another host's ids: the same sender rule, before it is relayed"),
        [Ss + "MessageRpcHandler.Delivery.cs::if (client.IsLocalWindow) return true;"] =
            (Needs.Local, "delivery.*: which host a message comes from and who sent it are the courier's word, so only the desktop window carries, or the phone service with its proof (the IsWindow site below)"),
        [Ss + "MessageRpcHandler.Delivery.cs::if (client.IsWindow && Deliveries is { } store)"] =
            (Needs.Any, "delivery.*: a remote window that proves it holds this computer's courier key, and carries only to and from hosts no desktop window carries to; " +
                        "any other is refused"),
        [Ss + "MessageRpcHandler.Delivery.cs::new { reason = \"not-window\", hostId = client.IsWindow ? Deliveries?.HostId() : null }), ct);"] =
            (Needs.Any, "delivery.*: only the refusal's words, the id a proof is made for, which is no secret"),
        [Ss + "MessageRpcHandler.Delivery.cs::if (client.IsLocalWindow && request.GetStringParam(\"phone\") is { } expected && Messaging.CourierProof.IsWellFormed(expected)) store.ExpectPhoneService(expected);"] =
            (Needs.Local, "delivery.courier: which phone service a host trusts is the desktop window's to say, never a phone service's own"),
        [Ss + "MessageRpcHandler.Delivery.cs::var phone = !client.IsLocalWindow;"] =
            (Needs.Local, "delivery.courier: whether this courier steps back while a window is open"),
        [Ss + "MessageRpcHandler.Delivery.cs::if (!client.IsLocalWindow && item.Actor.ProcessId is { } owner && caller.ProcessId != owner) return new { messageId = id, state = \"not-yours\" };"] =
            (Needs.Local, "msg.status for a message to another host: the same sender rule"),
        [Ss + "MessageRpcHandler.Given.cs::private static bool IsPhone(ServerClient client) => !client.IsLocalWindow;"] =
            (Needs.Local, "delivery.give / takeBack / given: the phone service (already proven) gives and sees answers only, for a device it names; settings are the desktop window's"),
        [Ss + "AcpRpcHandler.cs::if (client.IsLocalWindow) return false;"] =
            (Needs.Local, "acp.reviewRule / reviewRules / removeReviewRule: an 'always allow' outlives the chat it was made in, so it is given at the computer"),
        [Ss + "AcpRpcHandler.cs::if (!client.IsLocalWindow && _acp.ConfigOptionsOf(sessionId) is { } options"] =
            (Needs.Local, "acp.setConfigOption: an agent's own bypass or auto mode is Allow all with no record; a phone chooses Allow all instead, " +
                          "which its web host gate holds to the Full terminal scope"),
        [Ss + "AcpRpcHandler.cs::var callerIsUser = client.IsLocalWindow && request.GetParam(\"openedByCaller\") is not { ValueKind: JsonValueKind.True };"] =
            (Needs.Local, "acp.create: a chat starts at Allow all (typed, requested or remembered) only when the user opens it at the computer: " +
                          "a phone needs no Full terminal scope to start a chat, and needs it for Allow all"),
        [Ss + "ProcessRpcHandler.cs::|| !TryGetOwnerClient(processId, out var holder) || holder.Id == client.Id || !holder.IsLocalWindow)"] =
            (Needs.Local, "process.followUrl: a link followed on a phone is opened at the computer, by the desktop window that holds its terminal"),
        [Ss + "Capabilities/ProjectWork/ProjectGoalRpcHandler.cs::if (!CallerIdentity.Of(client, request).IsLocalWindow)"] =
            (Needs.Local, "goal.*: the user's goals and what they put under them are changed in the window on their computer, which carries them " +
                          "to every host (goal.merge); a phone's gate lets none of it through, and an agent suggests"),
        // ---- any window, remote included --------------------------------------------------------
        [Ss + "DesktopRpcHandler.cs::&& !client.IsWindow"] =
            (Needs.Any, "desktop.shutdown: what another client cannot finish is handed to a window; a window's own request " +
                        "never is, or it would be asked to ask itself. It grants nothing"),
        [Ss + "DesktopRpcHandler.Layouts.cs::if (!client.IsWindow) throw new LayoutRefused(\"Only the user can start a waiting terminal, in the window\", new { reason = \"window-only\" });"] =
            (Needs.Any, "desktop.startWaiting: the user's Start on a command from a layout they trusted; a phone may press it as it may type into a terminal"),
        [Ss + "AcpRpcHandler.cs::&& AcpPermissionPolicy.IsSkippingMode(options, optionId, value, _acp.AgentOf(sessionId), bypassOnly: client.IsWindow))"] =
            (Needs.Any, "acp.setConfigOption: an agent's own accept-edits mode does what that level does, so it is any window's to choose"),
        [Ss + "AcpRpcHandler.cs::client.IsWindow ? AcpPermissionAuthority.ModeFromAPhoneMessage : AcpPermissionAuthority.UserOnlyMessage, new { reason = \"user-only\" }, ct);"] =
            (Needs.Any, "acp.setConfigOption: only the refusal's words, a phone being told where to choose Allow all instead"),
        [Ss + "AcpRpcHandler.cs::var isWindow = client.IsWindow;"] =
            (Needs.Any, "acp.setPermission: an /acp chat's Allow all is the user's to set, from the desktop or a paired phone " +
                        "(whose web host gate requires the Full terminal scope for it first); any other client is refused"),
        [Ss + "WindowCallRpcHandler.cs::var (prepared, refused) = await ChatOpenPermission.PrepareAsync(args, client.IsWindow, callerProcessId,"] =
            (Needs.Any, "chat open at Allow all: a window's own request is the user's; any other caller's asks the user first (UserConsent)"),
        [Ss + "AcpRpcHandler.Watch.cs::if (client.IsWindow && _surface.IsWatching(client.Id, sessionId)) return Task.FromResult(false);"] =
            (Needs.Any, "a window watching an /acp chat prompts, stops, answers and sets it as the user, whichever window holds it: " +
                        "the same standing as the phone typing into an agent's terminal; the web host gates it on the device's chats scope"),
        [Ss + "Surfaces/SurfaceRpcHandler.cs::Consent = new UserConsent(Store) { HasWindow = () => Store.HasWindow || _subscribers.Values.Any(c => c.IsWindow) };"] =
            (Needs.Any, "whether there is a window to show a consent question: a phone shows it too; who may answer is surface.action's"),
        [Ss + "Surfaces/SurfaceRpcHandler.cs::if (!client.IsWindow) { await WindowOnlyAsync(client, request, ct); return; }"] =
            (Needs.Any, "surface.action and close by:\"user\": answering an agent's question is what a phone is for; " +
                        "a consent card's extra proof (WebAuthn) is the web host's, before it relays, and the daemon " +
                        "requires the verified device a remote window names (the IsLocalWindow site below)"),
        [Ss + "Addons/SupervisedRpcHandler.cs::if (caller.IsLocalWindow || (remote && caller.IsWindow)) return null;"] =
            (Needs.Any, "a remote window turns on and off, and restarts, only what is already hooked up, and the web host gates it on the " +
                        "device's scopes; adding, replacing and removing say remote: false, so only the local window does them unasked"),
        [Ss + "Addons/AddonRpcHandler.cs::private static bool EditsHere(ServerClient client, JsonRpcRequest request) => CallerIdentity.Of(client, request) is { IsLocalWindow: true, ProcessId: null };"] =
            (Needs.Local, "an add-on's command as written may hold a credential: only the window that edits it is sent it, every other " +
                          "reader gets it with credentials replaced, and no list of secret names"),
        [Ss + "Addons/AddonRpcHandler.cs::if (caller.ProcessId is null && !caller.IsWindow)"] =
            (Needs.Any, "restarting what is on, or switching it: a client that is neither a window nor a terminal does nothing; what each may do is decided after"),
        [Ss + "Addons/SupervisedRpcHandler.cs::return caller.IsWindow"] =
            (Needs.Any, "which refusal a caller that may not change this is given; it grants nothing"),
        [Ss + "Addons/SupervisedRpcHandler.cs::if (caller.ProcessId is null && !caller.IsWindow)"] =
            (Needs.Any, "restarting an add-on or service that is on, which runs what the user already chose; a client that is neither a window nor a terminal does nothing"),
        [Ss + "Addons/ServiceRpcHandler.cs::if (caller.ProcessId is null && !caller.IsLocalWindow)"] =
            (Needs.Local, "saying that any terminal at all is a service's: a terminal may name only itself or one it started, and nobody does this from a phone"),
        [Ss + "Posts/HostNotices.cs::&& caller is not { IsLocalWindow: true, ProcessId: null }"] =
            (Needs.Local, "Yes on the card that writes into an agent's own settings file, as the same switch in Settings > Add-ons: only at the computer, never a terminal's token"),
        [Ss + "Posts/PostRpcHandler.cs::var all = request.GetParam(\"all\") is { ValueKind: JsonValueKind.True } || client.IsWindow;"] =
            (Needs.Any, "the user reads every project's notices"),
        [Ss + "Posts/PostRpcHandler.cs::if (client.IsWindow) return true;"] =
            (Needs.Any, "notice read / dismiss / action are the user's; the web host's gate decides which a device may send"),
        [Ss + "Capabilities/UiActions/UiActionRpcHandler.cs::else if (client.IsWindow) by = \"window\";"] =
            (Needs.Any, "action.run: choosing an action from a menu or the palette is the user's on any device, like status.run; " +
                        "what it runs is an action a terminal or the user already put there, and its result opens only in the window that ran it"),
        [Ss + "SessionServer.Wiring.cs::WindowHolding = pid => _processHandler.TryGetOwnerClient(pid, out var c) && c.IsWindow ? c : null,"] =
            (Needs.Any, "action.resulted for a run a terminal started: told to the window showing that terminal; it grants nothing"),
        [Ss + "StatusItems/StatusRpcHandler.cs::if (!client.IsWindow)"] =
            (Needs.Any, "status.run: clicking a status-bar item re-runs a command the desktop window already configured; it adds nothing"),
        [Ss + "ProcessRpcHandler.cs::&& !record.MayBeTakenBy(client.IsWindow || client.IsReturningWindow || client.IsDaemonSelf, request.GetStringParam(\"command\") ?? \"\", ArgsOf(request)))"] =
            (Needs.Any, "process.spawn {continueOf}: going on from a cut-off terminal is its user's click, from a phone too; anybody else only with the same command"),
        [Ss + "ProcessRpcHandler.UnreadTyping.cs::client.IsWindow && request.GetParam(\"answers\") is { ValueKind: JsonValueKind.Object } a"] =
            (Needs.Any, "process.input: which of the program's questions a terminal's own reply answers; it only holds back a second reply, never a key"),
        [Ss + "ProcessRpcHandler.UnreadTyping.cs::client.IsWindow && request.GetStringParam(\"typist\") is { Length: > 0 and <= MaxTypistLength } typist ? typist : null;"] =
            (Needs.Any, "process.input / process.takeUnread: gives a terminal block back what that same block typed and nothing read; a phone types too"),
        [Ss + "ProcessRpcHandler.Unplaced.cs::if (TryGetOwnerClient(id, out var owner) && (owner.IsWindow || owner.IsReturningWindow))"] =
            (Needs.Any, "process.unplaced: only how long a window, the phone's too, has to record its new terminal before it is listed; it allows nothing"),
        [Ss + "ProcessRpcHandler.Badges.cs::if (!client.IsWindow)"] =
            (Needs.Any, "pressing a terminal's badge is the user's, like a surface action"),
        [Ss + "Fleet/SpawnAdmission.cs::caller.IsWindow"] =
            (Needs.Any, "an agent terminal the user starts from a window starts at once: the phone's window is the user too, and it only skips the wait, its slot is still booked"),
        [Ss + "ProcessRpcHandler.Prompts.cs::if (!client.IsWindow)"] =
            (Needs.Any, "process.answerPrompt: the user's press on an answer button, in the window or on a paired phone; agents and bctl are refused"),
        [Ss + "ProcessRpcHandler.Why.cs::if (!client.IsWindow)"] =
            (Needs.Any, "process.reportWaits: facts for the why-line (a run queued for a terminal); display text under a TTL, it acts on nothing"),
        [Ss + "ProcessRpcHandler.WaitAttention.cs::if (!client.IsWindow)"] =
            (Needs.Any, "process.setAttention: the user clearing or ignoring a terminal's ask, on any device; it answers and changes no terminal"),
        [Ss + "ProcessRpcHandler.Look.cs::if (!client.IsWindow)"] =
            (Needs.Any, "process.look: the user looking at a terminal, on any device, is the user reading it; it only reads, never acts"),
        [Ss + "Projects/ProjectRpcHandler.cs::if (!client.IsWindow)"] =
            (Needs.Any, "project pin / forget: the user's list, nothing runs"),
        [Ss + "Capabilities/ProjectView/ProjectSummaryRpcHandler.cs::var reply = await BuildAsync(key, client.IsWindow, ct).ConfigureAwait(false);"] =
            (Needs.Any, "project.summary: the user reading their own agents' prompts, on any device; it only reads, never acts"),
        [Ss + "ProcessRpcHandler.cs::internal IEnumerable<ServerClient> WindowClients() => _clients.Values.Where(c => c.IsWindow);"] =
            (Needs.Any, "who hears process.activity: every window, so a phone sees what needs the user"),
        [Ss + "ProcessHolding.cs::viewer.IsWindow && HeldFor(liveHolderId, viewer) == Other ? liveHolderId : null;"] =
            (Needs.Any, "who holds a terminal, by id: told to windows only (a takeover names it); a terminal's agent hears only you/other/none"),
        [Ss + "OwnershipGuard.cs::!string.IsNullOrEmpty(holder) && holder != caller.Id && !caller.IsWindow"] =
            (Needs.Any, "user-held means 'the caller is not the user'; a remote window still takes a held terminal " +
                        "only by naming the holder (RemoteUserKeys.HolderMustBeNamed)"),
        [Ss + "OwnershipGuard.cs::&& caller.Callers?.IsWindow(holder) == true;"] =
            (Needs.Any, "the holder is the user's window; remote windows never hold a terminal"),
        [Ss + "OwnershipGuard.cs::if (holder == ReturningWindow && caller.IsLocalWindow) return true;"] =
            (Needs.Local, "a terminal kept for the desktop window during a live upgrade is that window's; a phone names the holder, as before the upgrade"),
        [Ss + "TerminalInputWriter.cs::if (holder == OwnershipGuard.ReturningWindow && c.Client.IsLocalWindow) return null;"] =
            (Needs.Local, "the same for keys"),
        [Ss + "PtyOutputPump.cs::get { lock (_lock) return _client is { } holder ? holder.IsLiveHolder && (holder.IsWindow || holder.IsReturningWindow) : KeptForWindowLocked; }"] =
            (Needs.Any, "whether the user's window holds it, for the next daemon; remote windows never hold a terminal"),
        [Ss + "SessionServer.LiveUpgrade.cs::|| holder is not null && _clients.TryGetValue(holder, out var client) && client.IsLiveHolder && (client.IsWindow || client.IsReturningWindow);"] =
            (Needs.Any, "whether the user's window holds a session, for the next daemon; a hold only ever refuses more"),
        [Ss + "SmRpcHandler.cs::&& !client.IsWindow && !client.IsReturningWindow"] =
            (Needs.Any, "sm.connect: any window holds the session all CLI starts share, as it holds every other; a CLI start does not"),
        [Ss + "ProcessRpcHandler.Panes.cs::&& client.Callers is { } callers && callers.IsWindow(one) && callers.IsWindow(other);"] =
            (Needs.Any, "pane.*: a session's terminals held by a window, some attached again after a live upgrade and some still kept for it"),
        [Ss + "LiveUpgrade/HandoverForwarder.cs::if (client.IsWindow)"] =
            (Needs.Any, "a request passed on to the next daemon says what its own connection said; a remote window is passed on as one"),
        [Ss + "ClientSupersession.cs::if (!caller.IsWindow) return superseded;"] =
            (Needs.Any, "client.supersede: only a window may end its own earlier connection"),
        [Ss + "ClientSupersession.cs::if (!earlier.IsWindow || earlier.WindowOrigin != caller.WindowOrigin || earlier.IsFaulted) continue;"] =
            (Needs.Any, "client.supersede: a window ends only its OWN earlier connection, a window of the same origin; " +
                        "naming a holder in a takeover already displaces it, so this grants nothing new"),
        [Ss + "Shutdown/ShutdownRpcHandler.cs::requestedBy = caller.IsWindow ? \"window\" : \"operator\";"] =
            (Needs.Any, "a label only; any non-terminal client may already announce a shutdown"),

        // ---- a phone's terminal view and input (W5) -----------------------------------------------
        [Ss + "ProcessRpcHandler.Names.cs::if (!caller.IsWindow && caller.ProcessId != processId && !IsRelated(caller.ProcessId, processId))"] =
            (Needs.Any, "process.rename: the user's window — phone included — names any terminal; a name is display text the " +
                        "user chose, it grants nothing. A terminal may name itself or a related one, never another"),
        [Ss + "TerminalInputWriter.cs::if (!client.IsWindow) return AgentKeys;"] =
            (Needs.Any, "process.input: a terminal or tool types as an agent; any window types as the user (device rules for a remote one)"),
        [Ss + "MessageRpcHandler.cs::var device = senderPeer is null && client.IsWindow"] =
            (Needs.Any, "msg.send from the user's window with no terminal behind it: a phone's compose box, typed as the user's own words, under the device rules"),
        [Ss + "MessageRpcHandler.cs::&& (!client.IsLocalWindow || request.GetParam(\"device\") is { ValueKind: JsonValueKind.True });"] =
            (Needs.Any, "a remote window is always a device; the local window only when it says it relays one (a flag that only narrows)"),
        [Ss + "MessageRpcHandler.cs::if (!client.IsWindow && (caller.ProcessId is null || caller.ProcessId != peer?.Id))"] =
            (Needs.Any, "msg.waiting: the user looking at what waits unread in a terminal's mailbox; it only reads and cannot " +
                        "consume, and a phone can already watch that terminal's screen"),
        [Ss + "ProcessRpcHandler.cs::if (!client.IsWindow && await OwnershipGuard.RefuseIfForeignAsync(client, request, running, cancellationToken))"] =
            (Needs.Any, "chat.history: the older pages of a running /claude chat, which any window of the user's may open; it changes nothing. " +
                        "A paired device cannot ask for them (DeviceGate)"),
        [Ss + "ProcessRpcHandler.cs::if (!client.IsWindow && await OwnershipGuard.RefuseIfForeignAsync("] =
            (Needs.Any, "process.resume: continuing a program Ctrl+Z stopped types nothing and takes nothing from the holder, " +
                        "and a phone that stopped one the desktop shows must be able to bring it back"),
        [Ss + "ProcessRpcHandler.Watch.cs::if (mine >= (client.IsWindow ? MaxWatchesPerWindow : MaxWatchesPerClient)) refused = \"Too many watches on this connection\";"] =
            (Needs.Any, "process.watch: a window relays every paired device's terminal views over one connection, so its cap is larger; a watch only reads"),
        // ---- new web devices (W3) -----------------------------------------------------------------
        [Ss + "WebDeviceRpcHandler.cs::if (!client.IsWindow)"] =
            (Needs.Any, "webdevice.ask: the web host asks as a (remote) window; answering is what needs the local one"),
        [Ss + "WebDeviceRpcHandler.cs::if (!client.IsLocalWindow)"] =
            (Needs.Local, "webdevice.pending / answer, webhost.list / call: a new device is approved, and a pairing code " +
                          "asked for, at the computer (or from the window attached to it), never by another device"),
        [Ss + "WebDeviceRpcHandler.cs::if (!client.IsWindow || client.IsLocalWindow)"] =
            (Needs.Any, "webhost.register: the opposite rule — only a REMOTE window (the web host) registers; never a " +
                        "terminal (a token makes it one), never the user's local window"),
        [Ss + "WebDeviceRpcHandler.cs::foreach (var w in _clients.Values.Where(c => c.IsLocalWindow).ToArray())"] =
            (Needs.Local, "who is shown the new-device card: only the window that can answer it"),

        [Ss + "Provenance/ProvenanceRpcHandler.cs::var relayed = request.GetParam(\"relayed\") is { ValueKind: JsonValueKind.True } && client.IsLocalWindow;"] =
            (Needs.Local, "a provenance.of the window relayed is answered here without relaying again: only the user's local window performs relays, so only it may say so"),
        [Ss + "ClientKinds.cs::!client.IsWindow ? null : client.IsLocalWindow ? Desktop : Web;"] =
            (Needs.Any, "a label only: which client an answer or dismissal was given on (\"answered on the desktop\"), " +
                        "recorded on the post or consent it settled; it grants nothing and decides nothing"),
        [Ss + "SmRpcHandler.Prompts.cs::if (!owner && !client.IsWindow)"] =
            (Needs.Any, "sm.promptAnswer: any window answers a console prompt (the phone through the web host, whose gate holds it " +
                        "to the typing scope); a prompt whose answer is a secret also needs a verified device, checked below"),
        [Ss + "SmRpcHandler.Prompts.cs::if (!client.IsLocalWindow && !owner && !cancel && ConsolePromptBroker.Sensitive(open.Request)"] =
            (Needs.Local, "a secret typed into a console prompt from a remote window needs the web host's WebAuthn word (approvedBy)"),
        [Ss + "SmRpcHandler.Prompts.cs::&& (client.IsWindow || (_registry.TryGet(open.SessionId, out var sm) && sm.IsOwnedBy(client.Id))))"] =
            (Needs.Any, "sm.promptGet: what a prompt asks (never an answer, never a masked default), for any window to draw"),
        // ---- usage statistics (docs/privacy/telemetry.md) --------------------------------------------
        [Ss + "TelemetryRpcHandler.cs::if (client.IsWindow && client.WindowOrigin == WindowOrigin.Remote && client.MarkTelemetryCounted())"] =
            (Needs.Any, "a count only: a remote window (the phone client) attached; it reads and grants nothing"),
        [Ss + "TelemetryRpcHandler.cs::if (!client.TryDeclareWindow(request) || !client.IsLocalWindow)"] =
            (Needs.Local, "telemetry.drain: only the desktop window's backend, the one process that sends, reads and empties the " +
                          "daemon's counts; a terminal's agent or a phone cannot"),
        // ---- definitions ------------------------------------------------------------------------
        [Ss + "ServerClient.cs::public bool IsWindow => Volatile.Read(ref _window) == 1 && Volatile.Read(ref _processCaller) == 0;"] = (Needs.Definition, ""),
        [Ss + "ServerClient.cs::public bool IsLocalWindow => IsWindow && Volatile.Read(ref _remoteWindow) == 0;"] = (Needs.Definition, ""),
        [Ss + "CallerIdentity.cs::internal readonly record struct Caller(string? ProcessId, bool IsWindow, WindowOrigin Origin = WindowOrigin.Local)"] = (Needs.Definition, ""),
        [Ss + "CallerIdentity.cs::public bool IsLocalWindow => IsWindow && Origin == WindowOrigin.Local;"] = (Needs.Definition, ""),
        [Ss + "CallerIdentity.cs::return new Caller(processId, client.IsWindow, client.WindowOrigin);"] = (Needs.Definition, ""),
        [Ss + "CallerIdentity.cs::public bool IsWindow(string? clientId) =>"] = (Needs.Definition, ""),
        [Ss + "CallerIdentity.cs::clientId == OwnershipGuard.ReturningWindow || Find(clientId) is { } c && (c.IsWindow || c.IsReturningWindow);"] = (Needs.Definition, ""),
        [Ss + "DesktopChangeFeed.cs::public bool IsLocalWindow(string clientId) => _subscribers.TryGetValue(clientId, out var s) && s.TakesWindowRequests;"] = (Needs.Definition, ""),
        [Ss + "WindowCallRpcHandler.cs::internal bool IsLocalWindow(string clientId) => _feed.IsLocalWindow(clientId);"] = (Needs.Definition, ""),
    };

    [Fact]
    public void EveryWindowCheck_IsListed_WithWhetherItNeedsTheLocalWindow()
    {
        var root = RepoRoot();
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)) continue;
            var stripped = SourceStrippers.CSharp(File.ReadAllText(file));
            var codeLines = stripped.Code.Split('\n');
            var skeletonLines = stripped.Skeleton.Split('\n');
            for (var i = 0; i < skeletonLines.Length; i++)
            {
                if (!WindowCheck.IsMatch(skeletonLines[i])) continue;
                var normalized = Regex.Replace(codeLines[i].Trim(), @"\s+", " ");
                found.TryAdd($"{rel}::{normalized}", $"{rel}:{i + 1}: {normalized}");
            }
        }

        var fresh = found.Where(f => !Sites.ContainsKey(f.Key)).Select(f => $"{f.Value}\n      key: {f.Key}").ToList();
        var stale = Sites.Keys.Where(k => !found.ContainsKey(k)).ToList();
        var notLocal = Sites.Where(s => s.Value.Needs == Needs.Local && !s.Key.Contains("IsLocalWindow", StringComparison.Ordinal))
            .Select(s => s.Key).ToList();
        Assert.True(fresh.Count == 0,
            "A window check this test does not know. Decide: must it happen in front of the computer (IsLocalWindow — " +
            "secrets, another's lease, window.call, acting as a terminal, device approval) or may the user's phone do it " +
            "(IsWindow)? Then list it in Sites with why:\n  " + string.Join("\n  ", fresh));
        Assert.True(stale.Count == 0, "Sites entries that no longer match (delete or re-key them):\n  " + string.Join("\n  ", stale));
        Assert.True(notLocal.Count == 0, "Sites listed as local that do not ask IsLocalWindow:\n  " + string.Join("\n  ", notLocal));
    }

    [Fact]
    public void TheScan_SeesAWindowCheck_ButNotIsWindowsOrOneInACommentOrString()
    {
        Assert.Matches(WindowCheck, SourceStrippers.CSharp("if (client.IsWindow) x();").Skeleton);
        Assert.Matches(WindowCheck, SourceStrippers.CSharp("if (client.IsLocalWindow) x();").Skeleton);
        Assert.DoesNotMatch(WindowCheck, SourceStrippers.CSharp("if (OperatingSystem.IsWindows()) x();").Skeleton);
        Assert.DoesNotMatch(WindowCheck, SourceStrippers.CSharp("// client.IsWindow").Skeleton);
        Assert.DoesNotMatch(WindowCheck, SourceStrippers.CSharp("var s = \"IsWindow\";").Skeleton);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
