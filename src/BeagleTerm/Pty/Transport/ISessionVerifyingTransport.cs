namespace BeagleTerm.Pty.Transport;

/// <summary>
/// A transport that can distinguish "the session could not be VERIFIED" from "the process exited".
/// Only the bridge-backed transports can: a local PTY owns its child directly, so its only two
/// answers are running and exited.
///
/// <para>Kept off <see cref="IPtyTransport"/> deliberately. An exit DELETES the session record
/// downstream, so every transport must be able to say <c>ProcessExited</c>; only the ones that
/// speak to a daemon can be unsure, and a transport that cannot be unsure should not be made to
/// declare an event it never raises.</para>
/// </summary>
public interface ISessionVerifyingTransport
{
    /// <summary>
    /// The session could not be verified — a refused/errored <c>session.attach</c>, or a reconnect
    /// that ran out of attempts. Release, not close: the session record must SURVIVE this.
    /// </summary>
    event EventHandler<TransportDisconnectedEventArgs>? SessionUnverified;

    /// <summary>
    /// Re-runs the <c>session.attach</c> that the bridge loss interrupted, against the manager's
    /// CURRENT bridge — reconnecting first, inside <paramref name="ct"/>'s deadline, when none is
    /// up. This is what a user-driven Retry needs: the automatic path only ever fires off a
    /// <c>BridgeReconnected</c> the manager raises, so once reconnect was exhausted (or the attach
    /// refused) nothing in the process could ever ask again.
    /// </summary>
    /// <returns>
    /// True when the daemon handed the session back. False when it refused, errored, or reported
    /// the process gone — in which case <see cref="SessionUnverified"/> is raised again with the
    /// new reason (a refusal is still not an exit), or <c>ProcessExited</c> if the daemon actually
    /// said the process is dead.
    /// </returns>
    Task<bool> TryReattachAsync(CancellationToken ct = default);
}
