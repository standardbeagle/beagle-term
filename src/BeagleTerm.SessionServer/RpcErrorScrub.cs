using BeagleTerm.PowerShell;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Central scrub boundary for RPC faults. Raw exception detail — absolute paths, IO internals,
/// stack text — is written to <see cref="ServerLog"/> only; the caller receives a stable, opaque
/// public message. Mirrors the allowlisted-error pattern in <c>GitRpcHandler</c> / <c>DbRpcHandler</c>
/// so no handler (or the top-level dispatcher catch) forwards host-derived diagnostics over the wire.
/// See docs/solutions/beagle-term/allowlist-rpc-error-disclosure-2026-07-20.md.
/// </summary>
internal static class RpcErrorScrub
{
    /// <summary>Opaque public message for any unhandled internal handler/dispatch fault.</summary>
    public const string PublicInternalError = "Internal error";

    /// <summary>Records the raw fault server-side, keyed by <paramref name="context"/>.</summary>
    public static void LogFault(string context, Exception ex) =>
        ServerLog.Log($"{context}: {CommandLog.Fault(ex)}");

    /// <summary>
    /// Logs the raw fault server-side and writes an InternalError to the client: opaque, except for a fault
    /// whose type carries one fixed sentence for the user (<see cref="PublicMessage"/>).
    /// </summary>
    public static Task WriteInternalErrorAsync(ServerClient client, object? id,
        string context, Exception ex, CancellationToken cancellationToken)
    {
        LogFault(context, ex);
        return PublicReason(ex) is { } reason
            ? client.WriteErrorAsync(id, JsonRpcProtocol.InternalError, PublicMessage(ex), new { reason }, cancellationToken)
            : client.WriteErrorAsync(id, JsonRpcProtocol.InternalError, PublicMessage(ex), cancellationToken);
    }

    /// <summary>What the client may read. Allowlisted by type, never by text: the type fixes its message.</summary>
    internal static string PublicMessage(Exception ex) =>
        ex is BuiltInProvidersMissingException or PtyHost.PtyHostSpawnUnsureException or BeagleTerm.Lifetimes.LifetimeNotRecordedException ? ex.Message : PublicInternalError;

    /// <summary>The <c>data.reason</c> that goes with it, for a caller that must act on which fault it was.</summary>
    internal static string? PublicReason(Exception ex) =>
        ex is PtyHost.PtyHostSpawnUnsureException ? PtyHost.PtyHostSpawnUnsureException.Reason : null;
}
