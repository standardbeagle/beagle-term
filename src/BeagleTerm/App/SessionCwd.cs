using BeagleTerm.PowerShell;

namespace BeagleTerm.App;

/// <summary>
/// Resolves the working directory a command should start in, from the session it was issued in.
/// <para>
/// One resolver for every command, because the alternative already went wrong: <c>/acp</c>
/// resolved its cwd from <c>GetOrCreateDefaultSession()</c> — the DEFAULT PowerShell session,
/// not the one the user typed into. On any desktop other than the first, or after a <c>cd</c>,
/// the agent started somewhere the user had never been. That matters beyond cosmetics: an
/// agent's cwd selects which project config it loads and which files its tools touch.
/// </para>
/// <para>
/// The rule is simple and worth keeping: <b>a command runs where its session is</b>. Resolve
/// from the request's <c>sessionManagerId</c>, never from a global default. Any new command
/// that takes a cwd should call this rather than re-deriving one, so it inherits the same
/// behaviour — including on remote hosts, where the answer must come from the remote shell
/// and a GUI-side path would be meaningless.
/// </para>
/// </summary>
internal static class SessionCwd
{
    /// <summary>
    /// Working directory for <paramref name="sessionManagerId"/>, or null when it cannot be
    /// determined. Null means "let the callee decide" — better than inventing a path, since a
    /// wrong directory is silently wrong while a null is a visible default.
    /// </summary>
    /// <param name="contextManager">Resolves a session id to its (local or remote) context.</param>
    /// <param name="sessionManagerId">Session the command was issued in. May be null.</param>
    /// <param name="fallback">
    /// Optional last resort, used only when the session has no context — e.g. the GUI's own
    /// default session. Never consulted when a session context exists, so a stale default can
    /// not override the real answer.
    /// </param>
    public static string? Resolve(
        SessionContextManager contextManager,
        string? sessionManagerId,
        Func<string?>? fallback = null)
    {
        if (!string.IsNullOrEmpty(sessionManagerId))
        {
            try
            {
                if (contextManager.TryGetContext(sessionManagerId) is { } ctx)
                {
                    var cwd = ctx.GetCurrentDirectory();
                    if (!string.IsNullOrWhiteSpace(cwd))
                        return cwd;
                }
            }
            catch (Exception ex)
            {
                // A dead or reconnecting session must not fail the command outright — fall
                // through and let the callee pick its own default.
                DiagnosticLog.Log($"SessionCwd: could not resolve cwd for {sessionManagerId}: {ex.Message}");
            }
        }

        try { return fallback?.Invoke(); }
        catch { return null; }
    }
}
