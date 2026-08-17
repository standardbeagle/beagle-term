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
public readonly record struct AcpChannelEvent(string Type, object Payload);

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
}

/// <summary>
/// The ACP operations, as primitives a channel implements — one for a local agent, one for an
/// agent on a remote host. ACP sits ABOVE this: callers select a channel once and then speak
/// the same protocol regardless of where the agent lives.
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

    Task SendMessageAsync(string sessionId, string content, CancellationToken ct = default);

    Task CloseSessionAsync(string sessionId, CancellationToken ct = default);

    Task AbortAsync(string sessionId, CancellationToken ct = default);

    Task RespondPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled,
        CancellationToken ct = default);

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
    public string? Category { get; init; }
    /// <summary>Control shape, e.g. <c>select</c>.</summary>
    public string? Type { get; init; }
    public string? CurrentValue { get; init; }
    public IReadOnlyList<AcpConfigOptionChoice> Options { get; init; } = [];
}

/// <summary>One selectable value for an <see cref="AcpConfigOption"/>.</summary>
public sealed record AcpConfigOptionChoice
{
    public required string Value { get; init; }
    public string? Name { get; init; }
}
