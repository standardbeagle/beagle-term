namespace BeagleTerm.SessionServer;

/// <summary>
/// The one guard for a per-connection registration made by a request that outlived its
/// connection's cleanup.
///
/// <para>
/// Requests are dispatched concurrently and the disconnect drain is bounded, so a
/// <c>net.watch</c>, <c>desktop.subscribe</c> or <c>surface.list {subscribe}</c> can register for
/// a client AFTER <see cref="SessionServer.CleanupDisconnectedClientAsync"/> has walked that
/// client's holdings. Nothing removes it then: a poller runs <c>ss</c> forever, a feed keeps a
/// writer to a disposed socket and counts against the subscriber cap. Cleanup marks the client
/// (<see cref="ServerClient.MarkDisconnectCleanupStarted"/>, a full fence) BEFORE its steps run;
/// a handler registers first and asks second. Either cleanup's step sees the registration, or the
/// handler sees the mark and undoes it — never neither. <c>SmRpcHandler.ReleaseIfClientIsGone</c>
/// is the same rule for session managers, where "undo" is a release rather than a removal.
/// </para>
/// </summary>
internal static class LateRegistration
{
    /// <summary>
    /// Call right after registering for <paramref name="client"/>. Runs <paramref name="undo"/> and
    /// returns true when the client's cleanup has already started, so the caller stops there.
    /// </summary>
    internal static bool UndoIfClientGone(ServerClient client, Action undo)
    {
        if (!client.DisconnectCleanupStarted) return false;
        undo();
        return true;
    }
}
