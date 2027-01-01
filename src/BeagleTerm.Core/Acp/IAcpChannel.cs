using System.Text.Json;
using BeagleTerm.Sessions;

namespace BeagleTerm.Acp;

/// <summary>
/// An ACP event travelling from an agent back towards the GUI, already in the shape the
/// frontend consumes. Carrying the wire type as data — rather than as one C# event per
/// concept — is what lets a channel forward anything the protocol grows without every layer
/// above it being edited. Adding <c>acp:configOptions</c> touched no channel code.
/// </summary>
/// <param name="Type">Frontend message type, e.g. <c>acp:delta</c>.</param>
/// <param name="Payload">Serializable payload for that message.</param>
/// <param name="SessionId">
/// The session the event concerns, when the payload names one. Carried beside the payload so
/// the router can tell whether THIS channel is the one that serves that session: two channels on
/// one bridge (a session manager re-registered after a reload leaves the old context alive) both
/// hear every notification on it, and forwarding both delivered every token twice.
/// </param>
public readonly record struct AcpChannelEvent(string Type, object Payload, string? SessionId = null);

/// <summary>
/// One agent session as reported by <see cref="IAcpChannel.ListSessionsAsync"/>.
/// </summary>
/// <param name="SessionId">The id to pass to <see cref="IAcpChannel.AttachSessionAsync"/>.</param>
/// <param name="Command">Agent CLI as launched, when the host recorded it.</param>
/// <param name="Cwd">Directory the agent runs in, on its own host.</param>
/// <param name="Attached">True while some client already owns it.</param>
/// <param name="Exited">True once the agent process is gone; the session lingers briefly so a
/// returning client still learns of the exit.</param>
/// <param name="Recovered">True when the host read this session's transcript back from a
/// previous daemon's store: the agent is gone, the conversation is not.</param>
/// <param name="AgentSessionId">The agent's own id for the conversation, when known — what a
/// restart can resume by (<c>session/load</c>).</param>
/// <param name="TurnState">The daemon's turn state (B11) in its wire shape, forwarded as it came;
/// null when the host reported none (a recovered conversation, an older daemon).</param>
/// <param name="TranscriptKept">True when the agent is gone and the host kept the conversation: restore opens it again
/// to read. False makes restore forget the chat.</param>
public readonly record struct AcpSessionSummary(
    string SessionId,
    string? Command,
    string? Cwd,
    bool Attached,
    bool Exited,
    bool Recovered = false,
    string? AgentSessionId = null,
    object? TurnState = null,
    bool TranscriptKept = false);

/// <summary>
/// The answer to <see cref="IAcpChannel.ListSessionsAsync"/>: the sessions, and WHICH host
/// answered.
/// </summary>
/// <param name="Sessions">The agent sessions that host is holding.</param>
/// <param name="DaemonInstanceId">
/// The answering daemon's per-process instance id, when it reported one. Null means unknown — an
/// in-process channel, or a daemon older than the field — and unknown must be read as "cannot
/// prove a restart", never as a mismatch. A recorded session absent from a list is only forgotten
/// when the list came from the same daemon that recorded it; from a different one it is a restart
/// casualty, which is kept and reported.
/// </param>
public readonly record struct AcpSessionListing(
    IReadOnlyList<AcpSessionSummary> Sessions,
    string? DaemonInstanceId);

/// <summary>Everything needed to start an agent, independent of where it will run.</summary>
public sealed record AcpCreateRequest
{
    public required string SessionId { get; init; }
    public string? CorrelationId { get; init; }
    /// <summary>Agent CLI as typed after <c>/acp</c>; null uses the configured default.</summary>
    public string? Command { get; init; }
    /// <summary>
    /// The session this agent belongs to. Its cwd, environment and host all follow from here and
    /// are resolved by whoever runs the agent — see <see cref="SessionScope"/> for why the
    /// request names a session rather than carrying a resolved directory.
    /// <para>
    /// To start an agent somewhere other than the session's own directory, pass a derived scope
    /// (<see cref="SessionScope.DeriveAt"/>) rather than looking for a cwd parameter: an
    /// override is a side session, not a field.
    /// </para>
    /// </summary>
    public required SessionScope Scope { get; init; }
    public string? InitialPrompt { get; init; }
    /// <summary>The model and effort the agent is put on before the first prompt; null for its own.</summary>
    public string? Model { get; init; }
    public string? Effort { get; init; }
    /// <summary>
    /// An agent session id to resume (<c>session/load</c>) rather than start fresh. Honoured only
    /// by agents that advertise <c>loadSession</c>; otherwise a new session starts.
    /// </summary>
    public string? ResumeAgentSessionId { get; init; }
    /// <summary>The conversation was chosen from a list, which can be old: refused when a chat has it open by now.</summary>
    public bool NotIfOpen { get; init; }
    /// <summary>
    /// The recovered chat this one restarts, whose prompt queue it takes over (the daemon moves it to this
    /// session). Null for a fresh chat.
    /// </summary>
    public string? AdoptQueueOf { get; init; }
    /// <summary>
    /// The user's auto-continue setting, as a fact for the daemon: false tells it not to send the continuation a
    /// cut-off chat's resume would otherwise start with. Null leaves it to the daemon's default (on).
    /// </summary>
    public bool? AutoContinue { get; init; }

    /// <summary>
    /// A permission level the opener asked for (<c>chat open --permission</c>), as the wire spells it; null for none.
    /// The host decides the level (the daemon's <c>AcpPermissionAuthority</c>) — this is a request, never the answer.
    /// </summary>
    public string? Permission { get; init; }

    /// <summary>The user's default level from Settings, for a chat with nothing more specific; null for none.</summary>
    public string? DefaultPermission { get; init; }

    /// <summary>
    /// The window asking is the web host — the user on another device — not the desktop window on this computer. Carried
    /// to the host as the request's window declaration; the host treats either as the user.
    /// </summary>
    public bool RemoteWindow { get; init; }

    /// <summary>A caller of <c>chat open</c> had the window open this chat and the user was not asked: not the user's act,
    /// so the host does not start it at Allow all.</summary>
    public bool OpenedByCaller { get; init; }

    /// <summary>
    /// The user's MCP facts for the daemon (<c>{beagleterm?: bool, servers?: [...]}</c>, from Settings): whether to
    /// offer BeagleTerm's own tools, and the servers the user listed — secret NAMES, never values. The daemon on
    /// the agent's host decides what is offered (<c>AcpMcpOffer</c>). Null: its defaults.
    /// </summary>
    public System.Text.Json.JsonElement? Mcp { get; init; }
}

/// <summary>
/// The ACP operations, as primitives a channel implements — one that drives an agent across the
/// session bridge, one that runs it in this process. ACP sits ABOVE this: callers select a
/// channel once and then speak the same protocol regardless of where the agent lives.
/// <para>
/// The split is the BRIDGE, not local-vs-remote. Both a local and an SSH session take the
/// bridge channel; they differ only in which daemon is on the far end. Reading the split as
/// local-vs-remote is what put local agents in the GUI process, where they died on reload — see
/// <see cref="LocalAcpChannel"/>, which is the no-bridge fallback rather than "the local one".
/// </para>
/// <para>
/// This exists because the alternative had already gone wrong. Every method of
/// <c>AcpMessageHandler</c> re-decided local-vs-remote inline, so the two paths could drift —
/// and they had: remote sessions silently lacked capabilities the local path had. That is the
/// pattern <c>.claude/rules/session-bridge-first.md</c> bans ("勿驗 IsRemote / IsLocal 以分支").
/// One decision, at resolution time, is the whole point of the seam.
/// </para>
/// <para>
/// Note what is deliberately NOT here: any notion of process, pipe, socket or bridge. A
/// channel may run the agent in-process, or drive one on a host reached over SSH; callers
/// cannot tell and must not care.
/// </para>
/// </summary>
public interface IAcpChannel
{
    /// <summary>
    /// Starts an agent and performs the ACP handshake.
    /// <para>
    /// Expect this to be SLOW — `session/new` is where a real agent loads its config,
    /// measured at ~6s for opencode (it reads global + project config, credentials and the
    /// model catalogue). Callers must budget for that rather than assuming a fast spawn.
    /// </para>
    /// </summary>
    Task CreateSessionAsync(AcpCreateRequest request, CancellationToken ct = default);

    /// <summary>
    /// Every agent session this channel's host currently holds, attached or detached.
    /// <para>
    /// The list half of the tmux contract. A GUI that has just started — or just reconnected —
    /// has no way to know what survived without asking, and the sessions it left behind are
    /// still running.
    /// </para>
    /// </summary>
    Task<AcpSessionListing> ListSessionsAsync(CancellationToken ct = default);

    /// <summary>
    /// What bare <c>/acp</c> does in the session's project on this channel's host (D10): start
    /// <c>BEAGLE_ACP_COMMAND</c>, or offer the registry's agents with the project's last one preselected. The host
    /// decides (<see cref="AcpAgentChoice"/>); the caller renders.
    /// </summary>
    Task<AcpAgentMenu> ListAgentsAsync(SessionScope scope, CancellationToken ct = default);

    /// <summary>
    /// Reclaims a surviving session and replays what it produced while nobody was attached.
    /// <para>
    /// Emits <c>acp:created</c> carrying <paramref name="correlationId"/> before any replayed
    /// event, so a caller binds the session exactly as it does for a fresh one and needs no
    /// separate restore path.
    /// </para>
    /// </summary>
    /// <param name="takeover">
    /// The client to displace, when the session is held by another window and the user chose to
    /// take it over. Null attaches only a session nobody else holds.
    /// </param>
    Task AttachSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null);

    Task SendMessageAsync(string sessionId, string content, CancellationToken ct = default);

    Task CloseSessionAsync(string sessionId, CancellationToken ct = default);

    Task AbortAsync(string sessionId, CancellationToken ct = default);

    /// <param name="answer">
    /// The answer to an agent's question (<c>elicitation/create</c>), which rides the permission
    /// answer path; null for a permission prompt.
    /// </param>
    Task RespondPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled,
        CancellationToken ct = default, AcpQuestionAnswer? answer = null);

    /// <summary>
    /// Changes one of the agent's negotiated config options (model, mode, effort ...).
    /// <para>
    /// Agent config is not a file this app parses: an agent reports its options in the
    /// <c>session/new</c> result and mutates them over the wire. See
    /// <see cref="AcpConfigOption"/>.
    /// </para>
    /// </summary>
    Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default);

    /// <summary>
    /// One op on the chat's prompt queue (<c>add</c>, <c>interrupt</c>, <c>sendNow</c>, <c>remove</c>, <c>edit</c>,
    /// <c>resume</c>, <c>resend</c>, <c>discard</c>); answers with the queue in its wire shape. The queue is the
    /// session daemon's (design §6.1), so a channel with no daemon behind it has none: it refuses, and the chat
    /// keeps its composer closed while a turn runs, as it always did.
    /// </summary>
    Task<JsonElement?> QueueAsync(string sessionId, string op, string? text, string? itemId, CancellationToken ct = default)
        => throw new AcpUserFacingException(QueueUnavailable);

    /// <summary>Why a channel without a session daemon has no prompt queue. Composed for the user.</summary>
    const string QueueUnavailable = "Queued prompts need the session server; wait for the agent to finish, then send.";

    /// <summary>
    /// Where the session's agent works, read now by its host (the daemon's <c>acp.place</c>: cwd, repository,
    /// branch, git summary) — or null where the host reads no place (the in-process fallback, an older daemon).
    /// </summary>
    Task<System.Text.Json.JsonElement?> PlaceAsync(string sessionId, CancellationToken ct = default)
        => Task.FromResult<System.Text.Json.JsonElement?>(null);

    /// <summary>
    /// The earlier conversations the session's agent keeps, as its host answers (the daemon's <c>acp.conversations</c>). The
    /// in-process fallback knows neither which are open nor how to go on with one after a restart, so it lists none.
    /// </summary>
    Task<JsonElement?> ListConversationsAsync(string sessionId, string? query, string? cursor, CancellationToken ct = default)
        => throw new AcpUserFacingException("Earlier conversations need the session server.");

    /// <summary>
    /// The user's Stop on one of the agent's terminals (ACP client terminals): the spec's
    /// <c>terminal/kill</c>. The in-process fallback runs no terminals, so it has none to stop.
    /// </summary>
    Task KillTerminalAsync(string sessionId, string terminalId, CancellationToken ct = default)
        => throw new AcpUserFacingException("This chat runs no terminals here.");

    /// <summary>Events from the agent, already shaped for the frontend.</summary>
    event Action<AcpChannelEvent>? Event;
}

/// <summary>
/// One negotiated agent setting, as reported in the <c>session/new</c> result.
/// <para>
/// This is how an ACP agent's configuration is actually discovered — the client does not read
/// the agent's config files. opencode reports <c>model</c> (hundreds of options, drawn from
/// the user's own credentials), <c>mode</c> and <c>effort</c> this way, with the resolved
/// value in <see cref="CurrentValue"/>.
/// </para>
/// </summary>
public sealed record AcpConfigOption
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    /// <summary>Control shape: <c>select</c> or <c>boolean</c> (<c>"true"</c>/<c>"false"</c> in <see cref="CurrentValue"/>).</summary>
    public string? Type { get; init; }
    public string? CurrentValue { get; init; }
    public IReadOnlyList<AcpConfigOptionChoice> Options { get; init; } = [];

    /// <summary>
    /// Which ACP mechanism changes this setting. Daemon-side only: the client always sends
    /// <c>acp.setConfigOption</c>, and <see cref="AcpSessionSettings.SetRequest"/> turns that into
    /// the method the agent reported the setting through.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AcpSettingSource Source { get; init; } = AcpSettingSource.ConfigOption;
}

/// <summary>Where an agent reported a setting, and so how it is changed.</summary>
public enum AcpSettingSource
{
    /// <summary><c>configOptions</c>, changed with <c>session/set_config_option</c>.</summary>
    ConfigOption,
    /// <summary>The older <c>modes</c> block, changed with <c>session/set_mode</c>.</summary>
    SessionMode,
    /// <summary>The unstable <c>models</c> block, changed with <c>session/set_model</c>.</summary>
    SessionModel,
}

/// <summary>One selectable value for an <see cref="AcpConfigOption"/>.</summary>
public sealed record AcpConfigOptionChoice
{
    public required string Value { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    /// <summary>The name of the group the agent put this value in, when it grouped its values.</summary>
    public string? Group { get; init; }
}
