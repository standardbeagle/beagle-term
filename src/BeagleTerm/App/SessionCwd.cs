using BeagleTerm.PowerShell;
using BeagleTerm.Sessions;

namespace BeagleTerm.App;

/// <summary>
/// Resolves a <see cref="SessionScope"/> to the working directory the work should start in.
///
/// <para>
/// <b>The one place this decision is made.</b> The rule is simple and worth keeping: <i>a command
/// runs where its session is</i>. Resolve from the scope's session, never from a global default.
/// </para>
///
/// <para>
/// The alternative had already gone wrong twice over. First <c>/acp</c> resolved its cwd from
/// <c>GetOrCreateDefaultSession()</c> — the DEFAULT PowerShell session, not the one the user
/// typed into — so on any desktop but the first, or after a <c>cd</c>, the agent started
/// somewhere the user had never been. Then the "fix" left a fallback to that same default
/// session in place for when the lookup missed, and the lookup missed for every local session,
/// so the bug survived its own fix. There is now no such fallback: an unresolvable scope returns
/// null, and the caller reports it. A wrong directory is silently wrong; a null is visible.
/// </para>
/// </summary>
internal static class SessionCwd
{
    /// <summary>
    /// Working directory for <paramref name="scope"/>, or null when the session cannot be
    /// resolved — which means the caller should fail rather than substitute a directory.
    /// <para>
    /// A derived scope (a side session) resolves to its own <see cref="SessionDerivation.Cwd"/>
    /// without consulting the parent, because that is what deriving one is for. It is still
    /// anchored to a real session so the <em>host</em> is inherited.
    /// </para>
    /// </summary>
    public static async Task<string?> ResolveAsync(
        SessionContextManager contextManager, SessionScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contextManager);
        ArgumentNullException.ThrowIfNull(scope);

        if (scope.Derivation?.Cwd is { Length: > 0 } derived)
            return derived;

        if (string.IsNullOrEmpty(scope.SessionId)) return null;

        try
        {
            if (contextManager.TryGetContext(scope.SessionId) is not BridgeSessionContext ctx)
                return null;

            // Ask the SERVER, every time. The session's runspace is the state — `cd` runs in it
            // like any other command and the server re-reads its location afterwards — so there
            // is nothing to cache here and no client copy to trust.
            //
            // The response carries the session's platform, shell and home alongside its cwd, so
            // AbsoluteCwd resolves any alias and tests absoluteness in THAT host's dialect. No
            // literal "~" appears here and no `OperatingSystem.IsWindows()` either: both would be
            // answering for the GUI's machine about a directory on someone else's.
            // ctx.SessionManagerId, not scope.SessionId. The scope may name this session by either
            // id — a caller holding a PS session id is just as entitled to ask — and only the
            // session manager's id addresses sm.* state on the server. Reading it off the resolved
            // context is what makes both callers correct without either knowing the difference.
            var location = await ctx.GetSessionLocationAsync(ctx.SessionManagerId, ct).ConfigureAwait(false);
            return location?.AbsoluteCwd;
        }
        catch (Exception ex)
        {
            // A dead or reconnecting session resolves to null, not to someone else's directory.
            DiagnosticLog.Log($"SessionCwd: could not resolve cwd for {scope.SessionId}: {ex.Message}");
            return null;
        }
    }

}
