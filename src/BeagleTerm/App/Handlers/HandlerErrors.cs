namespace BeagleTerm.App.Handlers;

/// <summary>
/// Allowlisted, user-facing error strings shared by more than one handler. Anything a handler
/// puts on the wire in place of an exception message lives here or is a literal at the call site
/// — never <c>ex.Message</c> (AGENTS.md security requirement 3).
/// </summary>
internal static class HandlerErrors
{
    /// <summary>
    /// The request named no session and the local one is not registered yet.
    /// <c>SessionContextManager.GetLocalContext</c> throws a plain
    /// <see cref="InvalidOperationException"/> for this, and the frontend asks for the environment
    /// at startup — before <c>createSession</c> has completed — so it is a routine race, not a
    /// fault. It is answered on the request's own <c>{method}:error</c> rather than surfacing as
    /// a generic <c>handler_error</c>.
    /// </summary>
    public const string NoLocalSessionYet = "No local session available yet";
}
