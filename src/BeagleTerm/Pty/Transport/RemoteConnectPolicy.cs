namespace BeagleTerm.Pty.Transport;

/// <summary>
/// What a connect to a remote host (WSL, SSH) is allowed to do to that host. The ONE owner of the
/// decision is the transport layer: <see cref="RemoteConnectionManagerBase{TConn,TConfig}.ConnectPolicy"/>
/// hands it to every connection it builds, and <see cref="RemoteConnectionBase"/> applies it in the
/// bootstrap, the verify and the restart decision. Nothing above the transport branches on it.
/// </summary>
public enum RemoteConnectPolicy
{
    /// <summary>
    /// The desktop window's connect: deploy the session server when the host lacks this build, start
    /// a stopped daemon, ask the user before replacing a serving one, take the deploy lock, prompt
    /// for credentials.
    /// </summary>
    Full,

    /// <summary>
    /// Attach to a daemon that is ALREADY RUNNING for this instance, and do nothing else to the host:
    /// never deploy, never start or restart a daemon, never take the deploy lock, never ask a
    /// replace-server question, never prompt for a credential, never remove a stale socket. A host
    /// with no daemon serving fails the connect with <see cref="ConnectionFailureReason.DaemonNotRunning"/>;
    /// one whose key needs a passphrase or password fails with <see cref="ConnectionFailureReason.AuthFailed"/>.
    /// The web host's (<c>beagle-web</c>) view of the user's remote hosts for paired devices: a phone
    /// may look at a host the computer already runs, never make the computer set one up.
    /// </summary>
    AttachOnly,
}
