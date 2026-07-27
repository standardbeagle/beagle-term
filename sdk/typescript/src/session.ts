/**
 * Session information returned by the `session.info` method.
 */
export interface SessionInfo {
  /** The unique identifier for this PTY session. */
  sessionId: string;
  /** The filesystem path of the Unix domain socket. */
  socketPath: string;
  /** The number of currently connected clients. */
  connectedClients: number;
}
