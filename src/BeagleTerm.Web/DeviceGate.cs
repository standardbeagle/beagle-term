using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.App;

namespace BeagleTerm.Web;

/// <summary>
/// What a paired device may send and be sent (docs/design/web-client/W3-contract.md §3.1–3.2). Deny by default:
/// a type is allowed only when one of the device's scopes lists it, and the router's own gate
/// (<see cref="RouterGate"/>) is the union of every scope, so a type no scope names is refused twice over —
/// before the fallback handler (which takes <c>plugin:*</c>) could ever see it.
///
/// <list type="bullet">
/// <item><b>observe</b> (granted on approval): reads of what needs the user — desktop names and processes,
/// host state, prompt previews, surfaces, notices.</item>
/// <item><b>respond</b> (granted on approval): an agent's own question — surface actions and notice answers.
/// A surface the session server itself posted (its ids are under
/// <c>SurfaceRpcHandler.DaemonQuestionNamespace</c>: consent, overuse, auto-continue) is not an agent's
/// question; acting on it is an <b>approve</b> act.</item>
/// <item><b>approve</b> (off unless the user gives it, on the approval card or in Settings): a <c>UserConsent</c> card —
/// and ONLY through <c>/api/consent/*</c>, each answer carrying a fresh WebAuthn assertion with user verification
/// (<see cref="Auth.WebApprovals"/>). No socket type is approve's: a consent card is never answered by a frame, whatever
/// the device's scopes, so its list is empty and <c>surface:action</c> on a session-server question is refused to all.</item>
/// <item><b>terminal</b> ("Full terminal", W5; off unless the user ticks it on the approval card or in Settings):
/// typing into PLAIN SHELLS (<c>screen:inputAny</c>). Typing into an agent's terminal is respond's
/// (<c>screen:input</c>, <c>msg:send</c>): the type says which a device asked for, and the session server holds the
/// target to it — an agent unless the request says Full terminal, never a secret prompt, never beside the desktop
/// draft, a held terminal only with its holder named (<c>InputPolicy.RemoteUserKeys</c>).</item>
/// <item><b>agents</b> ("Start agents"; off unless the user turns it on for the device in Settings): queue a new agent
/// session (claude or agy) in a project through that project's host's backlog (<c>backlog:add</c>), which starts it in a
/// terminal of its own when the host has room. The device names a project KEY, an agent, a prompt and a priority — never
/// a folder, a command or a desktop (<see cref="Refuse"/>); the session server picks the checkout and the argv. It also covers
/// the order that work starts in: moving an item of a host's backlog and undoing that move (<c>plan:move</c>, the page "Next
/// days"), with the fields that page sends and no others. Reading the order is observe's.</item>
/// <item><b>files</b> ("Transfer files"; off unless the user turns it on for the device in Settings): put a file on a
/// terminal's host and save one from it (<c>files:*</c>). An upload lands where the host puts attached files and the host
/// says its path; putting that path at a terminal's prompt is TYPING, judged as every other key the device sends
/// (<c>screen:input</c> for an agent, <c>screen:inputAny</c> with Full terminal). A download is one capped file the
/// daemon reads as the user. Browsing a terminal's host and viewing a file there (<c>files:locate</c>, <c>files:list</c>,
/// <c>files:read</c>) are reads of the same kind; SAVING an opened file (<c>files:write</c>, always against the version it
/// read) needs <see cref="Terminal"/> as well. The replies carry file bytes and paths, so the hub sends them to the
/// asking socket alone.</item>
/// <item><b>chats</b> ("Agent chats"; off unless the user turns it on for the device in Settings, or on the device itself with a
/// verified assertion when it has <see cref="Approve"/>, <c>WebApprovals.ScopeGrant</c>): the <c>/acp</c> chats of
/// the user's hosts — list them, watch one (its conversation so far, then live; never an attach, so the window keeps
/// the chat), and take part as the user: a prompt, Stop, an answer to the agent's permission request or question, a
/// model or mode, its permission level (Allow all and reviews need <see cref="Terminal"/> too). A chat's transcript carries what the agent read and ran, which is more than the inbox shows, so
/// it is a grant of its own. STARTING a chat (<c>chat:start</c>, <c>chat:resume</c>) runs a program as the user, so it
/// needs <see cref="Agents"/> as well (<see cref="Refuse"/>), and names a project key and a registered agent only.</item>
/// <item><b>never</b>: secrets, SSH credentials, the window's <c>file:*</c> / <c>filetree:*</c>, settings, plugins, any other spawning, desktop shutdown and
/// every other layout write, server replace — none of it is on any list.</item>
/// </list>
/// </summary>
internal static partial class DeviceGate
{
    public const string Observe = "observe";
    public const string Respond = "respond";
    public const string Approve = "approve";
    public const string Terminal = "terminal";
    public const string Agents = "agents";
    public const string Files = "files";
    public const string Chats = "chats";

    /// <summary>The session server's own questions (kept in step with <c>SurfaceRpcHandler.DaemonQuestionNamespace</c>).</summary>
    internal const string DaemonQuestionNamespace = "beagle-";

    // --- Remote hosts (W3-contract.md §3.3) ---------------------------------------------------------------------
    // Which of the user's WSL/SSH hosts the web host is attached to (attach-only: RemoteHostWatch). The reads and
    // answers a device sends to a remote host are the observe/respond types in Scopes, addressed with the host's route
    // id as `sessionManagerId`; nothing a remote host is sent is outside those lists.

    /// <summary>Observe: the remote hosts and their state.</summary>
    private static readonly string[] RemoteHostReads = ["hosts:list"];

    /// <summary>Pushed: the remote host list changed (one came online, went offline).</summary>
    private static readonly string[] RemoteHostPushes = ["hosts:changed"];

    // Declared before Scopes and Pushes: static fields initialize in order.
    // ------------------------------------------------------------------------------------------------------------

    // --- Terminal view and input (W5, W3-contract.md §3.6) ---------------------------------------------------------
    // A terminal's screen, read-only (process.watch: never attaches, never resizes), and typing into it. The type
    // says which typing a device asked for; the session server holds each to its device rules (device: true). Any
    // of these may name a remote host's route id (§3.3.1) as sessionManagerId, like every other read.

    /// <summary>Observe: watch a terminal's screen, and stop.</summary>
    private static readonly string[] TerminalViewReads = ["screen:watch", "screen:unwatch"];

    /// <summary>
    /// Respond: keys and the compose box, into an AGENT's terminal (the session server refuses a shell); and the
    /// slash commands its agent offers (<c>screen:commands</c> → the daemon's <c>agentcmd.list</c>: names and one-line
    /// descriptions read on the terminal's host, its reply to the asking socket only). And continuing a program Ctrl+Z
    /// stopped (<c>screen:resume</c> → <c>process.resume</c>), which a phone's own Ctrl+Z can do.
    /// </summary>
    private static readonly string[] AgentInput = ["screen:input", "msg:send", "screen:commands", "screen:resume"];

    /// <summary>
    /// Full terminal (the <see cref="Terminal"/> scope): keys into plain shells too, and answering a console command's
    /// prompt (<c>Read-Host</c>, <c>PromptForChoice</c>, <c>-Confirm</c>) — typing into that shell by another road. A
    /// prompt whose answer is a secret is refused on this road by the session server; it is answered only through
    /// <c>/api/prompt/*</c>, with a fresh WebAuthn assertion (<see cref="Auth.WebApprovals"/>).
    /// </summary>
    private static readonly string[] AnyTerminalInput = ["screen:inputAny", "prompt:answer"];

    /// <summary>Observe: what a console prompt asks (never an answer), for the card its host notice is drawn as.</summary>
    private static readonly string[] PromptReads = ["prompt:get"];

    /// <summary>
    /// Full terminal: "New terminal here" — the user's shell started in a project's checkout (the daemon picks the
    /// folder and the shell from a project key). A new shell is as much power as typing into any shell, so it is the
    /// Full terminal scope's and no other's (W3-contract.md §3.6). <c>shell:list</c> names the Windows shells that host
    /// can open instead, for the same button.
    /// </summary>
    private static readonly string[] NewTerminal = ["process:spawnInProject", "shell:list"];

    /// <summary>Pushed: a watched terminal's screen — to the socket that holds the watch only (DeviceSocketHub).</summary>
    private static readonly string[] TerminalViewPushes = ["screen:event"];

    // ------------------------------------------------------------------------------------------------------------

    // --- Agents (the backlog, docs/design/backlog/DESIGN.md §6) ----------------------------------------------------
    // A project's queue of agent sessions on its host, addressed like every other read with the host's route id.

    /// <summary>
    /// Observe: a host's backlog (what is queued, starting, running), the pushes that keep it current, and the branches of a project whose
    /// work is not on main. No scope lists <c>backlog:mergeBranch</c>, <c>backlog:settleBranches</c> or <c>backlog:dropBranch</c>: what becomes of them is said at the computer.
    /// </summary>
    private static readonly string[] BacklogReads = ["backlog:list", "backlog:branches"];

    /// <summary>
    /// Start agents (the <see cref="Agents"/> scope): queue a new agent session in a project. Starting an agent runs
    /// a program as the user, so it is off until the user grants it per device — and it is its own scope rather than
    /// Full terminal's, so a user can let a phone start agents without letting it type into plain shells. It is never
    /// more than Full terminal already allows (a shell in the project can run <c>claude</c>), and less in what it can
    /// name: the host's backlog decides when it starts, and the session server picks the folder and the argv.
    /// </summary>
    private static readonly string[] AgentStart = ["backlog:add"];

    /// <summary>
    /// Start agents too: move an item of a host's backlog, and undo that. It decides which agent starts next, which queueing one
    /// as urgent does already. The device cannot send <c>backlog:reorder</c> itself, nor remove, edit, pause or retry an item.
    /// </summary>
    private static readonly string[] BacklogMove = ["plan:move"];

    /// <summary>
    /// Start agents too: have an item planned now, start a ready one first or hold it back, have an ended one go on in its conversation. Each is about something that is in the backlog already.
    /// </summary>
    private static readonly string[] BacklogReady = ["backlog:planNow", "backlog:start", "backlog:hold", "backlog:reopen"];

    /// <summary>
    /// Start agents too: send finished work back. What the user writes is work for its agent, whose conversation is opened again for it.
    /// </summary>
    private static readonly string[] ProofSendBack = ["proof:sendBack"];

    /// <summary>All that a device's <see cref="BacklogReady"/> may carry.</summary>
    private static readonly FrozenSet<string> BacklogReadyFields =
        new[] { "sessionManagerId", "sessionId", "id", "revision", "held", "correlationId", "requestId" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Pushed: a host's backlog changed (to every socket, like the other host-wide pushes).</summary>
    private static readonly string[] BacklogPushes = ["backlog:changed", "backlog:removed", "backlog:state"];

    /// <summary>What a device's <c>backlog:add</c> may not carry: it names a project key, never a place or a desktop, and settles no branches.</summary>
    private static readonly string[] AgentStartRefused = ["cwd", "desktop", "estimate", "source", "settlesBranches"];

    /// <summary>
    /// All a device's <c>plan:move</c> may carry: the host, the item, its new place or priority and the order it was looked at
    /// on, or what an earlier move answered to undo it; and the request's own ids.
    /// </summary>
    private static readonly FrozenSet<string> MoveFields =
        new[] { "hostKey", "id", "beforeId", "position", "priority", "order", "rank", "from", "correlationId", "requestId" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The place an undo's <c>from</c> names.</summary>
    private static readonly FrozenSet<string> MoveFromFields = new[] { "priority", "rank" }.ToFrozenSet(StringComparer.Ordinal);

    // ------------------------------------------------------------------------------------------------------------

    // --- Add-ons (docs/features/addons.md, "On the phone") -----------------------------------------------------------

    /// <summary>Observe: what is hooked up to each host, how it is doing and why. Command lines come with credentials replaced.</summary>
    private static readonly string[] AddonReads = ["addon:hooked", "service:list"];

    /// <summary>
    /// Start agents, or Full terminal: turn something already hooked up on or off, or run it again. It starts a program as the
    /// user, as either scope does already, and can name none that is not on the host's own list. Adding, changing and
    /// removing are on no list, and the session server refuses them from a remote window as well.
    /// </summary>
    private static readonly string[] AddonSwitch = ["addon:switch", "service:start", "service:stop", "service:restart"];

    // ------------------------------------------------------------------------------------------------------------

    // --- Files (docs/design/web-client/DESIGN.md, "Files") ---------------------------------------------------------

    /// <summary>
    /// Transfer files (the <see cref="Files"/> scope): attach a file to a terminal's host in chunks, and save a file from
    /// it in slices (<c>files:download</c> shows an image; a file to keep goes through <see cref="WebDownloads"/>, under the
    /// same scope). Addressed like every other request with the host's route id. The window's own <c>file:*</c>,
    /// <c>filetree:*</c> and <c>transfer:*</c> stay on no list.
    /// </summary>
    internal static readonly string[] FileTransfer =
        ["files:uploadBegin", "files:uploadChunk", "files:uploadStatus", "files:uploadEnd", "files:uploadAbort", "files:download"];

    /// <summary>The answers that can carry uploaded files.</summary>
    private static readonly string[] AnswerTypes = ["post:answer", "notice:answer", "surface:action"];

    /// <summary>
    /// The phone's file browser and viewer (the <see cref="Files"/> scope): where a terminal stands, one directory's
    /// entries, the files a half-typed name can mean, and a file's text (capped, its cut said). No more than <c>files:download</c> already reads.
    /// </summary>
    internal static readonly string[] FileBrowse = ["files:locate", "files:list", "files:read", "files:complete"];

    /// <summary>
    /// A phone's save of a file it opened (<c>files:write</c>, always against the version it read). Writing any file the
    /// user can write is as much power as typing into a shell, so it needs <see cref="Terminal"/> as well as
    /// <see cref="Files"/> (<see cref="Refuse"/>).
    /// </summary>
    internal static readonly string[] FileEdit = ["files:write"];

    // --- Agent chats (the chats scope) --------------------------------------------------------------------------------

    /// <summary>
    /// Agent chats (the <see cref="Chats"/> scope): list a host's <c>/acp</c> chats, watch one, and act in it as the user.
    /// <c>chat:start</c> / <c>chat:resume</c> start an agent, so <see cref="Refuse"/> asks for <see cref="Agents"/> too.
    /// </summary>
    internal static readonly string[] ChatTypes =
    [
        "chat:list", "chat:watch", "chat:unwatch",
        "chat:prompt", "chat:cancel", "chat:answer", "chat:setOption",
        // A command the chat's agent runs: its output, and Stop. Both name the chat, so they reach no other terminal.
        "chat:history", "chat:terminalRead", "chat:terminalStop",
        "chat:start", "chat:resume",
        // The chat's permission level. Allow all and reviews need Terminal as well (Refuse): they let the agent run
        // commands without asking, which is what Full terminal grants a device.
        "acp:setPermission",
    ];

    /// <summary>Pushed: a watched chat's conversation — to the socket that holds the watch only (DeviceSocketHub).</summary>
    private static readonly string[] ChatPushes = ["chat:event"];

    /// <summary>The agents a device may start a chat with (kept in step with <c>AgentChatHandler.StartableAgents</c>).</summary>
    private static readonly FrozenSet<string> StartableAgents =
        new[] { "agy", "opencode", "codex", "cursor", "copilot" }.ToFrozenSet(StringComparer.Ordinal);

    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a frame's type is one whose replies go to the asking socket only: a file transfer's, a command list's, and
    /// an agent chat's (a chat's list and the outcome of acting in it are the asking device's business, and another
    /// device may not hold the chats scope). A chat WATCH is routed by its watch instead (DeviceSocketHub).
    /// </summary>
    public static bool IsPrivateReply(string type) =>
        type.StartsWith("files:", StringComparison.Ordinal) || type.StartsWith("process:messages", StringComparison.Ordinal) || type.StartsWith("screen:commands", StringComparison.Ordinal)
        || type.StartsWith("addon:", StringComparison.Ordinal) || type.StartsWith("service:", StringComparison.Ordinal) || type.StartsWith("proof:read", StringComparison.Ordinal)
        || (type.StartsWith("chat:", StringComparison.Ordinal)
            && !type.StartsWith("chat:watch", StringComparison.Ordinal) && !type.StartsWith("chat:event", StringComparison.Ordinal));

    // ------------------------------------------------------------------------------------------------------------

    public static readonly FrozenDictionary<string, FrozenSet<string>> Scopes = new Dictionary<string, FrozenSet<string>>
    {
        [Observe] = new[]
        {
            "rpc:cancel",
            "config:trace:subscribe",
            "desktop:list",
            "process:unplaced",
            // What each background item is and how the dock draws it: a rule applied to facts
            // the caller sends, nothing read from the host but its own project config.
            "process:describe-work",
            "connections:list", "connections:resolve",
            "process:preview",
            "process:look",
            "process:listActivity",
            // What answering a paused agent costs: a time and a count of tokens. Its threshold is set in the window only.
            "process:promptCaches",
            // What waits unread in a terminal's mailbox, to look at; it cannot take one (the daemon's msg.waiting).
            "process:messages",
            "surface:list", "surface:listArchive", "surface:getArchived", "page:read",
            "notice:list", "notice:get", "post:list", "post:get", "project:list",
            // The project view's data (each host's project.summary), for the mobile project screen.
            "project:summary",
            // The planning pages' reads. Making a move (plan:move) is the agents scope's.
            "plan:overview", "plan:attention", "plan:work", "plan:machines", "plan:accounts", "plan:tasks", "plan:backlog", "plan:fit",
            // The user's goals to look at. No scope lists a change of one (goal:create, edit, delete, restore, link, unlink, take, refuse):
            // those are made in the window on the user's computer, and the daemon takes them from no other.
            "goal:list", "goal:history",
            // What finished work shows for itself: its list, and the files that were handed in as proof, by their kind and never by a path.
            "proof:list", "proof:read",
            // What the user gave for a host that is away, and what became of it (answers only: the daemon gives a phone no settings).
            "delivery:given",
        }.Concat(RemoteHostReads).Concat(TerminalViewReads).Concat(BacklogReads).Concat(PromptReads).Concat(AddonReads)
            .ToFrozenSet(StringComparer.Ordinal),
        [Respond] = new[]
        {
            "surface:action", "surface:dismiss",
            "notice:answer", "notice:action", "notice:dismiss", "notice:read",
            "post:answer", "post:action", "post:dismiss", "post:read", "post:snooze",
            // One choice of the question an agent's own screen shows (process.answerPrompt): less than screen:input, which can
            // type it. The session server checks that the same question still stands there.
            "project:answerPrompt",
            // The user's word on finished work. Sending it back is the agents scope's.
            "proof:accept",
            // The same answers, for a host that is away: kept by the user's computer until it is connected, or taken back. The daemon
            // refuses every other kind from a device (DeliveryKinds.ForDevices), and removing the device takes back what waits.
            "delivery:give", "delivery:takeBack",
            // Reading an agent's ended turn (the inbox's "Finished its turn" row): the same clear the desktop window
            // makes, so a row cleared on the phone is gone there too and after a reload. It changes no terminal.
            "process:settle-outcome",
            // A localhost link a terminal printed: the phone cannot reach it, the window at the computer opens it (RefuseOpenUrl).
            "process:open-url",
            // Clearing a terminal's ask, or ignoring the terminal, as the desktop window does. It answers and changes no terminal.
            "process:set-attention",
        }.Concat(AgentInput).ToFrozenSet(StringComparer.Ordinal),
        [Approve] = FrozenSet<string>.Empty,
        [Terminal] = AnyTerminalInput.Concat(NewTerminal).Concat(AddonSwitch).ToFrozenSet(StringComparer.Ordinal),
        [Agents] = AgentStart.Concat(BacklogMove).Concat(BacklogReady).Concat(ProofSendBack).Concat(AddonSwitch).ToFrozenSet(StringComparer.Ordinal),
        [Files] = FileTransfer.Concat(FileBrowse).Concat(FileEdit).ToFrozenSet(StringComparer.Ordinal),
        [Chats] = ChatTypes.ToFrozenSet(StringComparer.Ordinal),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The web host router's gate: every type any scope lists, and nothing else.</summary>
    public static MessageGate RouterGate { get; } = MessageGate.Allow(Scopes.Values.SelectMany(s => s));

    /// <summary>Whether one of <paramref name="scopes"/> lists this type. <see cref="Refuse"/> judges the message itself.</summary>
    public static bool Lists(IReadOnlyCollection<string> scopes, string type) =>
        scopes.Any(s => Scopes.TryGetValue(s, out var types) && types.Contains(type));

    /// <summary>Why a device with <paramref name="scopes"/> may not send this message, or null when it may.</summary>
    public static string? Refuse(IReadOnlyCollection<string> scopes, string type, JsonElement payload)
    {
        if (!Lists(scopes, type)) return "scope";
        // An action on a session-server question (consent, overuse, auto-continue) is not an answer to an agent. A
        // consent card is approve's, and approve answers only with a verified assertion over /api/consent — never a
        // frame, so this refuses whatever the scopes. Dismissing one declines it, which stays allowed.
        if (type == "surface:action")
        {
            var id = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("id", out var i)
                && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            if (id is null || id.StartsWith(DaemonQuestionNamespace, StringComparison.Ordinal)) return "approve";
        }
        // Files on an answer or on new work are files sent to a host, whoever may answer or start agents.
        if ((type == "backlog:add" || AnswerTypes.Contains(type)) && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("files", out var files)
            && files.ValueKind != JsonValueKind.Null && !scopes.Contains(Files)) return "scope";
        if (type == "backlog:add") return RefuseAgentStart(payload);
        if (type == "process:open-url") return RefuseOpenUrl(payload);
        if (type == "plan:move") return RefuseMove(payload);
        if (BacklogReady.Contains(type))
            return payload.ValueKind == JsonValueKind.Object && payload.EnumerateObject().All(f => BacklogReadyFields.Contains(f.Name)) ? null : "agents";
        if (type == "acp:setPermission" && IsUserOnly(payload) && !scopes.Contains(Terminal)) return "scope";
        if (FileEdit.Contains(type) && !scopes.Contains(Terminal)) return "scope";
        // The scope is for /acp chats. A /claude chat runs in a terminal's place, and no list a device is given names one.
        if (type == "chat:history" && !(payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("chat", out var chat)
            && chat.ValueKind == JsonValueKind.String && chat.GetString() == "acp")) return "scope";
        if (type is "chat:start" or "chat:resume") return RefuseChatStart(scopes, type, payload);
        return null;
    }

    /// <summary>
    /// A device's <c>process:open-url</c> names the terminal the link is from and a page on that terminal's own computer: any other
    /// page the device opens itself.
    /// </summary>
    private static string? RefuseOpenUrl(JsonElement payload)
    {
        static string? Str(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return Str(payload, "processId") is { Length: > 0 } && Str(payload, "url") is { Length: <= 2048 } url
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") && uri.UserInfo.Length == 0
            && uri.Host.ToLowerInvariant() is var host
            && (host is "localhost" or "127.0.0.1" or "[::1]" or "0.0.0.0" || host.EndsWith(".localhost", StringComparison.Ordinal)) ? null : "address";
    }

    /// <summary>Whether an <c>acp:setPermission</c> asks for Allow all or reviews: levels at which commands run with nobody looking.</summary>
    private static bool IsUserOnly(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("level", out var l)
        && l.ValueKind == JsonValueKind.String
        && BeagleTerm.Acp.AcpPermissionPolicy.Parse(l.GetString()) is { } level && BeagleTerm.Acp.AcpPermissionPolicy.UserOnly(level);

    /// <summary>
    /// A device's <c>backlog:add</c> names a project by its KEY (as <c>project:list</c> gave it: <c>origin:…</c>,
    /// <c>repo:…</c>, <c>folder:…</c>) — never a path, which the session server would record as a new project, nor a
    /// name another project could share — and carries no folder, desktop, estimate or source of its own.
    /// </summary>
    private static string? RefuseAgentStart(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return "agents";
        foreach (var name in AgentStartRefused)
            if (payload.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null) return "agents";
        var project = payload.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        return project is not null && ProjectKey().IsMatch(project) ? null : "agents";
    }

    /// <summary>
    /// A device's <c>plan:move</c> carries nothing but <see cref="MoveFields"/>. Whether they make a move, and whether it may be
    /// made on the line as it is, the host judges as it does for the window.
    /// </summary>
    private static string? RefuseMove(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return "agents";
        foreach (var field in payload.EnumerateObject())
        {
            if (!MoveFields.Contains(field.Name)) return "agents";
            if (field.Name == "from" && (field.Value.ValueKind != JsonValueKind.Object
                || field.Value.EnumerateObject().Any(f => !MoveFromFields.Contains(f.Name)))) return "agents";
        }
        return null;
    }

    /// <summary>
    /// A device's <c>chat:start</c> needs Start agents as well as Agent chats, names a project KEY and one of the
    /// registered agents, and carries no folder, command, desktop, MCP server or permission level; <c>chat:resume</c> needs Start agents and names
    /// only the chat it resumes.
    /// </summary>
    private static string? RefuseChatStart(IReadOnlyCollection<string> scopes, string type, JsonElement payload)
    {
        if (!scopes.Contains(Agents)) return "agents";
        if (payload.ValueKind != JsonValueKind.Object) return "chats";
        foreach (var name in new[] { "cwd", "command", "desktop", "resumeAgentSessionId", "mcp", "permission", "defaultPermission" })
            if (payload.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null) return "chats";
        if (type == "chat:resume") return null;
        var project = payload.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var agent = payload.TryGetProperty("agent", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        return project is not null && ProjectKey().IsMatch(project) && agent is not null && StartableAgents.Contains(agent)
            ? null : "chats";
    }

    /// <summary>A project key's shape: a lowercase kind of two or more letters, a colon, then something.</summary>
    [GeneratedRegex("^[a-z][a-z0-9-]+:.+$", RegexOptions.Singleline)]
    private static partial Regex ProjectKey();

    /// <summary>
    /// The pushes every device connection is sent (contract §3.5): what needs the user, as it changes. The local
    /// daemon sends them to the web host because it is a (remote) window there, subscribed at start.
    /// </summary>
    public static readonly FrozenSet<string> Pushes = new[]
    {
        "process:activity", "process:exited", "process:promptCache",
        "sm:daemon-stopped",
        "surface:changed", "surface:removed", "surface:archived", "surface:archiveRemoved",
        "post:changed", "post:removed",
        "delivery:givenChanged",
        "proof:changed",
        "notice:changed", "notice:removed",
        "project:changed", "project:removed",
        "desktop:changed",
        "config:trace",
    }.Concat(RemoteHostPushes).Concat(TerminalViewPushes).Concat(BacklogPushes).Concat(ChatPushes).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Replies whose type is not <c>&lt;request&gt;:result</c> (legacy names an allowed request answers with).</summary>
    private static readonly FrozenSet<string> LegacyReplies = new[] { "desktop:listed" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether a device may be sent a frame of this type. An allowlist: the replies to what a device may ask
    /// (<c>:result</c> / <c>:error</c> / <c>:progress</c>, the generic <c>error</c> and <c>rpc:progress</c>) and
    /// <see cref="Pushes"/>. Everything else — terminal output, credential prompts, secrets, dialogs, other
    /// windows' replies to requests no device may make — is dropped before it reaches a socket.
    /// </summary>
    public static bool MaySend(string type)
    {
        if (type is "error" or "rpc:progress" || Pushes.Contains(type) || LegacyReplies.Contains(type)) return true;
        foreach (var suffix in ReplySuffixes)
            if (type.EndsWith(suffix, StringComparison.Ordinal) && RouterGate.Allows(type[..^suffix.Length])) return true;
        return false;
    }

    private static readonly string[] ReplySuffixes = [":result", ":error", ":progress"];

    /// <summary>The <c>type</c> of a serialized frame, or null when it has none.</summary>
    public static string? TypeOf(string json)
    {
        var head = json.Length > 200 ? json[..200] : json;
        var m = LeadingType().Match(head);
        if (m.Success) return m.Groups[1].Value;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t)
                && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("""^\{\s*"type"\s*:\s*"([^"\\]{1,128})"\s*,""")]
    private static partial Regex LeadingType();

    /// <summary>The scopes a device row names, keeping only known ones; approve, terminal, agents, files and chats only when asked for.</summary>
    public static IReadOnlyList<string> Known(IEnumerable<string> scopes) =>
        scopes.Where(Scopes.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
}
