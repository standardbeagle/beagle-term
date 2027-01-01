using System.Text.RegularExpressions;

namespace BeagleTerm.Acp;

/// <summary>Why <see cref="AcpSignIn"/> decided an agent is signed out. The wire values are the constants.</summary>
public static class AcpSignInReasons
{
    /// <summary>The agent answered with ACP's auth-required error (-32000) or said so in its error.</summary>
    public const string AuthRequired = "auth-required";

    /// <summary>An <c>authenticate</c> request the client sent was refused.</summary>
    public const string AuthenticateFailed = "authenticate-failed";

    /// <summary>
    /// The agent listed <c>authMethods</c> at initialize and then refused <c>session/new</c> without
    /// saying why: a missing login is the likely cause, and the card says no more than that.
    /// </summary>
    public const string SessionRefused = "session-refused";

    /// <summary>
    /// The session started without a single model, and this agent always has some when it is signed in
    /// (<see cref="AcpAgentDefinition.NoModelsWhenSignedOut"/>). Every prompt would fail.
    /// </summary>
    public const string NoModels = "no-models";
}

/// <summary>
/// An agent that is signed out, and what the user runs to sign it in (D9). Sent to the chat as
/// <c>acp.signedOut</c> and journaled with the session, so a reattach shows it again.
/// </summary>
/// <param name="Reason">One of <see cref="AcpSignInReasons"/>.</param>
/// <param name="AgentId">The registry id (<c>copilot</c>), or null for an agent the registry does not know.</param>
/// <param name="AgentName">How to name the agent: the registry's display name, else the command's program name.</param>
/// <param name="LoginCommand">The registry's verified login command, or null (the card then shows <see cref="Methods"/>).</param>
/// <param name="Methods">The agent's own <c>authMethods</c> from initialize.</param>
public sealed record AcpSignInRequired(
    string Reason,
    string? AgentId,
    string AgentName,
    string? LoginCommand,
    IReadOnlyList<AcpAuthMethod> Methods)
{
    /// <summary>The agent's own id of the conversation that Retry goes on with; null when nothing was said in one yet.</summary>
    public string? Conversation { get; init; }

    /// <summary>
    /// The one sentence a text-only surface shows. Composed only from the registry and the agent's
    /// own method names and descriptions (text the agent addressed to its user), never from an
    /// exception message, so it may cross both scrubbers (<see cref="AcpUserFacingException"/>).
    /// </summary>
    public string Message
    {
        get
        {
            var lead = Reason switch
            {
                AcpSignInReasons.SessionRefused => $"{AgentName} could not start a session and did not say why. It may need you to sign in.",
                AcpSignInReasons.NoModels => $"{AgentName} has no model to work with. Its sign-in has probably expired.",
                _ => $"{AgentName} is signed out.",
            };
            if (LoginCommand is { Length: > 0 } cmd)
                return $"{lead} Run `{cmd}` in a terminal, then Retry.";
            var described = Methods
                .Select(m => string.IsNullOrWhiteSpace(m.Description) ? m.Name : m.Description!)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            if (described.Count == 0) return $"{lead} Sign it in from a terminal, then Retry.";
            var listed = string.Join("; ", described.Select(t => t.Trim().TrimEnd('.', ';')));
            return $"{lead} {listed}. Then Retry.";
        }
    }

    /// <summary>The <c>acp.signedOut</c> payload for <paramref name="sessionId"/>.</summary>
    public object ToWire(string sessionId) => new
    {
        sessionId,
        reason = Reason,
        agentId = AgentId,
        agentName = AgentName,
        loginCommand = LoginCommand,
        methods = Methods.Select(m => new { id = m.Id, name = m.Name, description = m.Description }).ToArray(),
        message = Message,
        conversation = Conversation,
    };
}

/// <summary>
/// The daemon's one answer to "is this agent signed out" (D9): recognises ACP's auth-required error,
/// a refused <c>authenticate</c>, and an agent that listed <c>authMethods</c> and then refused
/// <c>session/new</c>, and names what to run from <see cref="AcpAgentRegistry"/>. The UI renders the
/// result; it never re-decides it.
/// </summary>
public static class AcpSignIn
{
    /// <summary>
    /// ACP's <c>auth_required</c> error code (the protocol's <c>RequestError::auth_required</c>,
    /// "Authentication required"). Agents built on the reference SDKs send it from <c>session/new</c>
    /// and <c>session/prompt</c> when they have no credentials.
    /// </summary>
    public const int AuthRequiredCode = -32000;

    // Phrases agents use when they answer with a generic code instead. Only ever matched, never echoed.
    private static readonly Regex AuthPhrase = new(
        @"\bauth(entication)?[\s_-]*required\b|\bnot\s+(logged|signed)\s*in\b|\bunauthori[sz]ed\b|" +
        @"\bunauthenticated\b|\binvalid\s+authentication\s+credentials\b|" +
        @"\b(log|sign)\s*-?\s*in\s+(is\s+)?required\b|\bplease\s+(log|sign)\s*-?\s*in\b|\bnot\s+authenticated\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>True when <paramref name="ex"/> is the agent saying it needs sign-in.</summary>
    public static bool IsAuthRequired(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AcpSignedOutException) return true;
            if (e is AcpRpcErrorException rpc)
            {
                if (rpc.Code == AuthRequiredCode) return true;
                if (rpc.AgentMessage is { } text && MatchesPhrase(text)) return true;
            }
        }
        return false;
    }

    private static bool MatchesPhrase(string text)
    {
        try { return AuthPhrase.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>
    /// Classifies a failed <c>session/new</c>: auth-required when the agent said so; session-refused
    /// when it listed <paramref name="methods"/> and refused without a reason (an agent error, not a dead pipe or
    /// a cancel); otherwise null — the failure is something else and is reported as it was. Agents list their
    /// methods to signed-in users too, so a reason of the agent's own ("Workspace Trust Required", a key the provider
    /// refuses) is what the user reads: the card hid it behind a login that changes nothing.
    /// </summary>
    public static string? ClassifySessionNewFailure(Exception ex, IReadOnlyList<AcpAuthMethod> methods)
    {
        if (ex is OperationCanceledException) return null;
        if (IsAuthRequired(ex)) return AcpSignInReasons.AuthRequired;
        return methods.Count > 0 && ex is AcpRpcErrorException { AgentMessage: var said } && !SaysWhy(said)
            ? AcpSignInReasons.SessionRefused : null;
    }

    /// <summary>
    /// Whether a session that did start shows that the sign-in is no good: agy 1.6.6 starts one with a sign-in Google refuses, leaves
    /// its models out, and then blames every prompt on a missing model.
    /// </summary>
    public static string? ClassifySession(AcpAgentDefinition? agent, IReadOnlyList<AcpConfigOption> options)
        => agent is { NoModelsWhenSignedOut: true }
            && !options.Any(o => (o.Category ?? o.Id) == "model" && o.Options.Count > 0)
            ? AcpSignInReasons.NoModels : null;

    /// <summary>False for no message, and for the sentence JSON-RPC itself gives the code.</summary>
    private static bool SaysWhy(string? message)
        => message?.Trim().TrimEnd('.') is { Length: > 0 } text
            && !text.Equals("Internal error", StringComparison.OrdinalIgnoreCase)
            && !text.Equals("unknown error", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What to tell the user about <paramref name="command"/>: the registry's agent (by id or by its
    /// executable) supplies the name and login command; an unknown agent is named by its program.
    /// </summary>
    public static AcpSignInRequired For(string reason, string? command, IReadOnlyList<AcpAuthMethod> methods)
        => For(reason, AcpAgentRegistry.Find(command), command, methods);

    /// <summary><see cref="For(string, string?, IReadOnlyList{AcpAuthMethod})"/> for a launch already resolved.</summary>
    public static AcpSignInRequired For(string reason, AcpAgentDefinition? agent, string? command,
        IReadOnlyList<AcpAuthMethod> methods)
    {
        return new AcpSignInRequired(
            reason,
            agent?.Id,
            agent?.DisplayName ?? ProgramName(command),
            agent?.LoginCommand,
            methods);
    }

    private static string ProgramName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "The agent";
        var trimmed = command.Trim();
        var name = Path.GetFileNameWithoutExtension(trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..]);
        return string.IsNullOrWhiteSpace(name) ? "The agent" : name;
    }
}
