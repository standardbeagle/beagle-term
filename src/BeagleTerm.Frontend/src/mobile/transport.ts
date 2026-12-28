/**
 * How the phone reaches BeagleTerm: one small interface, two implementations.
 *
 * Both speak the same wire — `messages.ts` (the WebSocket bus, which already derives `wss://` from the
 * page) and `rpc.ts` (the one request/response layer). What differs is how the page earns the socket:
 *
 *  - `dev` (`dev-transport.ts`): the dev server's `/ws`, which takes any loopback page. What E2E drives,
 *    so the mobile shell is testable before pairing exists.
 *  - `paired` (`paired-transport.ts`): the web host (`beagle-web`, W2/W3). The socket needs the device's
 *    session cookie, so the page proves its session first and only then opens the socket.
 *
 * The wire is imported lazily (`wire.ts`) by `start()`: `messages.ts` opens its socket the moment it is
 * imported, and on the web host a socket opened before the session cookie exists is refused and retried
 * every two seconds for nothing.
 *
 * Nothing here decides what a message means. The inbox store (`mobile-inbox.svelte.ts`) asks; the web
 * host's MessageGate decides what a device may ask (W3), and the daemon decides everything else.
 */
import type { RpcOptions, RpcOutcome } from '$lib/stores/rpc';
import { loadWithRetry } from '$lib/utils/load-retry';
import type { SaveFile } from './device-download';
import type { ShowFile } from './file-show';

export type LinkStatus = 'connecting' | 'connected' | 'disconnected';

/** What `start()` found: the page may use the wire, or why it may not. */
export type SessionState =
  | { kind: 'ready' }
  /** This browser is not a paired device (or its session lapsed and could not be renewed). */
  | { kind: 'unpaired'; message: string }
  /** The host could not be asked. Worth a retry. */
  | { kind: 'error'; message: string };

export interface MobileTransport {
  readonly name: 'dev' | 'paired';
  /** Proves the session (paired) and opens the wire. Call once, before anything else. */
  start(): Promise<SessionState>;
  /** A correlated request (`rpc.ts` semantics: silence deadline, settles on disconnect). */
  request<T = unknown>(method: string, payload?: Record<string, unknown>, options?: RpcOptions): Promise<RpcOutcome<T>>;
  /** Subscribe to a pushed message type. Returns the unsubscribe function. */
  on<T = unknown>(type: string, handler: (payload: T) => void): () => void;
  /** Told when the socket drops or comes back; `reconnected` is true for a recovery, not the first connect. */
  onLink(handler: (status: LinkStatus, reconnected: boolean) => void): () => void;
  linkStatus(): LinkStatus;
  /**
   * Told when the session ends for good while the page is open (the device was revoked or expired): the shell
   * goes back to its pairing screen. Absent on a transport whose session cannot end (dev).
   */
  onSessionLost?(handler: (state: SessionState) => void): () => void;
  /**
   * What this device may do (`observe`, `respond`, `terminal` = Full terminal), as the host says now. Read when a
   * terminal opens, so a scope turned on or off in Settings shows without a reload. The host enforces it either way.
   */
  scopes(): Promise<string[]>;
  /** Saves a file from a terminal's computer on this device, whatever its size (`device-download.ts`). */
  saveFile: SaveFile;
  /** Shows a file that is not text (`file-show.ts`). Absent where no web host serves the page (dev): such a file is not shown. */
  showFile?: ShowFile;
}

/** The wire both transports share, once `start()` has loaded it. */
export interface Wire {
  tryRequest: typeof import('$lib/stores/rpc').tryRequest;
  on: typeof import('$lib/stores/messages').on;
  onConnectionChange: typeof import('$lib/stores/messages').onConnectionChange;
  getConnectionStatus: typeof import('$lib/stores/messages').getConnectionStatus;
  messageBridge: typeof import('$lib/stores/messages').messageBridge;
}

/** A transport over a loaded {@link Wire}; `start` is the implementation's own. */
export function wireTransport(
  name: MobileTransport['name'],
  start: (load: () => Promise<Wire>) => Promise<SessionState>
): Omit<MobileTransport, 'onSessionLost' | 'scopes' | 'saveFile' | 'showFile'> {
  let wire: Wire | null = null;
  const notStarted = (): never => {
    throw new Error('mobile transport used before start()');
  };
  return {
    name,
    start: () =>
      start(async () => {
        wire ??= await loadWithRetry(() => import('./wire'));
        return wire;
      }),
    request: (method, payload = {}, options = {}) => (wire ?? notStarted()).tryRequest(method, payload, options),
    on: (type, handler) => (wire ?? notStarted()).on(type, handler),
    onLink: (handler) => (wire ?? notStarted()).onConnectionChange((c) => handler(c.status, c.reconnected)),
    linkStatus: () => wire?.getConnectionStatus() ?? 'connecting'
  };
}

/**
 * Which transport this page uses. The Vite dev server (and so every E2E run) is the dev backend's `/ws`;
 * a built bundle is served by the web host and pairs. Decided at build time: a production bundle carries no
 * path to the unauthenticated socket at all.
 */
export async function chooseTransport(): Promise<MobileTransport> {
  if (import.meta.env.DEV) return (await loadWithRetry(() => import('./dev-transport'))).devTransport();
  return (await loadWithRetry(() => import('./paired-transport'))).pairedTransport();
}
