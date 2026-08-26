namespace BeagleTerm.Utilities;

/// <summary>
/// Asked before a connect replaces a session server that is currently SERVING.
///
/// <para>
/// A redeploy restarts the daemon, and everything the daemon holds lives only in its memory:
/// live PTY sessions, running agent chats, the processes behind them. Restarting it ends all of
/// that. The connect path cannot tell whether the user would rather keep what is running than
/// have the newer build, so it has to ask instead of deciding.
/// </para>
/// <para>
/// Note the asymmetry with a daemon that is merely DOWN: that one can be replaced freely, and is
/// not routed through here at all. The question exists for
/// <see cref="DeploymentDecision.ReplacesRunningServer"/> alone.
/// </para>
/// </summary>
public interface IServerReplacementConfirmer
{
    /// <summary>
    /// Whether to restart the running server on <paramref name="connectionKey"/> onto a new build.
    /// Returning false leaves the running daemon alone; the caller then attaches to it as-is,
    /// which means talking to the OLDER build rather than failing the connect.
    /// </summary>
    Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct);
}

/// <summary>What the user needs in order to answer the question.</summary>
/// <param name="LocalVersion">Version hash of the build that would be deployed.</param>
/// <param name="RemoteVersion">Version hash the running daemon was started from, if known.</param>
public readonly record struct ServerReplacementContext(string? LocalVersion, string? RemoteVersion);

/// <summary>
/// Used when nobody is available to ask — tests, headless runs, the E2E harness.
///
/// <para>
/// Allows the replacement, which is what those callers want and what the code did before the
/// question existed. It is deliberately NOT the behaviour when a GUI is present: a default of
/// "yes" in front of a real user is the silent restart this exists to prevent.
/// </para>
/// </summary>
public sealed class AllowServerReplacement : IServerReplacementConfirmer
{
    public static readonly AllowServerReplacement Instance = new();

    public Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => Task.FromResult(true);
}
