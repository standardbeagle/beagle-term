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

            return await ResolveAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A dead or reconnecting session resolves to null, not to someone else's directory.
            DiagnosticLog.Log($"SessionCwd: could not resolve cwd for {scope.SessionId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Working directory for a context the caller already holds, or null when the session cannot
    /// answer — which, as above, means fail rather than substitute a directory.
    ///
    /// <para>
    /// This is the one place a cwd is read off a session, and it reads the whole location rather
    /// than a cwd string on purpose. The response carries the session's platform, shell and home
    /// alongside its cwd, so <see cref="SessionLocation.AbsoluteCwd"/> expands any alias and tests
    /// absoluteness in THAT host's dialect. No literal <c>"~"</c> appears here and no
    /// <c>OperatingSystem.IsWindows()</c> either: both would be answering for the GUI's machine
    /// about a directory on someone else's. A caller that took the raw cwd instead could hand
    /// <c>"~"</c> straight to <c>Process.Start</c>, which fails with "The directory name is
    /// invalid".
    /// </para>
    /// <para>
    /// <c>ctx.SessionManagerId</c>, not the id the caller happened to look the context up by. Two
    /// id-spaces name one session and only the session manager's id addresses <c>sm.*</c> state on
    /// the server; reading it off the resolved context is what makes both kinds of caller correct
    /// without either knowing the difference.
    /// </para>
    /// </summary>
    public static async Task<string?> ResolveAsync(
        BridgeSessionContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var location = await context
            .GetSessionLocationAsync(context.SessionManagerId, ct)
            .ConfigureAwait(false);
        return location?.AbsoluteCwd;
    }
}
