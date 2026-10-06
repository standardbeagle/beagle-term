namespace BeagleTerm.Acp;

/// <summary>
/// A way the agent says it can be authenticated, from the <c>initialize</c> result.
/// Most are instructions for the user rather than something a client can perform — opencode's
/// is "Run `opencode auth login` in the terminal" — so the description is shown verbatim.
/// </summary>
public sealed class AcpAuthMethod
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
}

/// <summary>
/// An ACP failure whose message was COMPOSED FOR THE USER and may cross every scrubber verbatim.
/// <para>
/// Both error scrubbers work by exception type, not by message: the daemon's
/// <c>RpcErrorScrub</c> replaces anything unrecognised with "Internal error", and the GUI's
/// <c>ErrorSanitizer</c> replaces it with a generic type-name sentence. That is right for an
/// <c>IOException</c> that names a socket path, and wrong for the one thing an agent failure
/// has to say: "run <c>opencode auth login</c>", "command 'x' was not found", "a turn is already
/// in progress". Those were composed here with the user in mind, then scrubbed twice on the way
/// out, and the user saw "Failed to start ACP agent: The request failed on the backend
/// (InvalidOperationException)" for every distinct cause.
/// </para>
/// <para>
/// The contract for throwing one: the message must contain only text the client itself supplied
/// (the command it typed, the directory its session reported) or text the agent addressed to its
/// user. Never a host path the client did not name, never an inner exception's message.
/// </para>
/// </summary>
public sealed class AcpUserFacingException : Exception
{
    public AcpUserFacingException(string message) : base(message) { }
    public AcpUserFacingException(string message, Exception? inner) : base(message, inner) { }
}

/// <summary>
/// The host answered an attach with a typed "no such session" (<c>JsonRpcProtocol.SessionGone</c>).
/// Distinct from every other attach failure on purpose: a client forgets a desktop's chat linkage
/// ONLY on this, because a transient failure is "could not verify", never "gone". The message is
/// the daemon's, which names only the session id the client itself sent.
/// </summary>
public static class AttachErrorCodes
{
    /// <summary>The <c>code</c> on an <c>acp:error</c>/<c>copilot:error</c> that proves the session is gone.</summary>
    public const string SessionGone = "session-gone";
}

public sealed class AgentSessionGoneException : Exception
{
    public AgentSessionGoneException(string message) : base(message) { }
}
