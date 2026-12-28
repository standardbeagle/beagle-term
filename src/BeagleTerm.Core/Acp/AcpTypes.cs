using BeagleTerm.Utilities;

namespace BeagleTerm.Acp;

/// <summary>
/// A way the agent says it can be authenticated, from the <c>initialize</c> result.
/// Most are instructions for the user rather than something a client can perform — opencode's
/// is "Run `opencode auth login` in the terminal" — so the description is shown verbatim.
/// </summary>
/// <summary>
/// The user's answer to an agent's question (ACP <c>elicitation/create</c>), as the chat sends it:
/// <c>accept</c> with the form's <c>content</c>, or <c>decline</c>. A cancel is the permission
/// answer's <c>cancelled</c> flag, the same as for a permission prompt.
/// </summary>
public sealed record AcpQuestionAnswer(string Action, System.Text.Json.JsonElement? Content)
{
    /// <summary>The answer an <c>acp.permissionResponse</c> carries in <c>answer</c>, or null when it carries none.</summary>
    public static AcpQuestionAnswer? From(System.Text.Json.JsonElement? answer)
    {
        if (answer is not { ValueKind: System.Text.Json.JsonValueKind.Object } a) return null;
        var action = a.TryGetProperty("action", out var act) && act.ValueKind == System.Text.Json.JsonValueKind.String
            ? act.GetString() : null;
        if (string.IsNullOrEmpty(action)) return null;
        var content = a.TryGetProperty("content", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object
            ? c.Clone() : (System.Text.Json.JsonElement?)null;
        return new AcpQuestionAnswer(action!, content);
    }
}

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
public class AcpUserFacingException : Exception, IQuotesCommand
{
    private readonly string? _logMessage;

    /// <param name="logMessage">What a log says instead, when <paramref name="message"/> quotes a command line.</param>
    public AcpUserFacingException(string message, string? logMessage, Exception? inner = null) : base(message, inner) => _logMessage = logMessage;

    public string LogMessage => _logMessage ?? Message;

    public override string ToString() => CommandLog.Trace(this);

    public AcpUserFacingException(string message) : base(message) { }
    public AcpUserFacingException(string message, Exception? inner) : base(message, inner) { }
}

/// <summary>
/// The agent answered one of our requests with a JSON-RPC error. The message keeps the
/// <c>"ACP error: "</c> prefix every existing reader matches on; <see cref="Code"/> is what
/// <see cref="AcpSignIn"/> reads to recognise ACP's auth-required error (-32000).
/// </summary>
public sealed class AcpRpcErrorException : InvalidOperationException, IQuotesCommand
{
    public AcpRpcErrorException(int? code, string? agentMessage)
        : base($"ACP error: {agentMessage}")
    {
        Code = code;
        AgentMessage = agentMessage;
    }

    /// <summary>The JSON-RPC error code, or null when the agent sent none (or not a number).</summary>
    public int? Code { get; }

    /// <summary>The agent's own message, unprefixed. Used to classify, never echoed by itself.</summary>
    public string? AgentMessage { get; }

    /// <summary>The agent's words can repeat what the user typed; its code says what a log needs.</summary>
    public string LogMessage => $"the agent answered with error {Code?.ToString() ?? "(no code)"}";

    public override string ToString() => CommandLog.Trace(this);
}

/// <summary>The agent process has ended or no longer talks to us, so a request to it has no answer. Not a failure of what was asked.</summary>
public sealed class AcpAgentGoneException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// The agent is signed out (D9). User-facing like its base — the message is composed by
/// <see cref="AcpSignIn"/> from the registry and the agent's own method names — and typed, so a
/// caller can surface <see cref="SignIn"/> as a state rather than as an error string.
/// </summary>
public sealed class AcpSignedOutException : AcpUserFacingException
{
    public AcpSignedOutException(AcpSignInRequired signIn, Exception? inner = null)
        : base(signIn.Message, inner) => SignIn = signIn;

    public AcpSignInRequired SignIn { get; }
}

/// <summary>
/// The host answered an attach with a typed "no such session" (<c>JsonRpcProtocol.SessionGone</c>).
/// Distinct from every other attach failure on purpose: a client forgets a desktop's chat linkage
/// ONLY on this, because a transient failure is "could not verify", never "gone". The message is
/// the daemon's, which names only the session id the client itself sent.
/// </summary>
public static class AttachErrorCodes
{
    /// <summary>The <c>code</c> on an <c>acp:error</c> that proves the session is gone.</summary>
    public const string SessionGone = "session-gone";

    /// <summary>
    /// The <c>code</c> when another live client holds the session and the host would not hand it
    /// over. The session is alive: the chat keeps its linkage and may take over by naming the
    /// <c>holderClientId</c> the same error carries.
    /// </summary>
    public const string HeldElsewhere = "held-elsewhere";
}

/// <summary>
/// The host refused an attach because another live client holds the session (the daemon's
/// <c>AttachTakeover</c> contract). Carries the holder so the caller can name it in a takeover.
/// </summary>
public sealed class AgentSessionHeldException : Exception
{
    public AgentSessionHeldException(string holderClientId)
        : base("Another window holds this chat") => HolderClientId = holderClientId;

    public string HolderClientId { get; }

    /// <summary>The holder a host's attach refusal names in <c>error.data</c>, or null when it is not one.</summary>
    public static string? HolderFrom(System.Text.Json.JsonElement? errorData)
        => errorData is { ValueKind: System.Text.Json.JsonValueKind.Object } data
           && data.TryGetProperty("holderClientId", out var holder)
           && holder.ValueKind == System.Text.Json.JsonValueKind.String
           && holder.GetString() is { Length: > 0 } id
            ? id : null;
}

public sealed class AgentSessionGoneException : Exception
{
    public AgentSessionGoneException(string message) : base(message) { }
}
