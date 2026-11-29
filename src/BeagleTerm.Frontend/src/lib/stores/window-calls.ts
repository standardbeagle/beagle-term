/**
 * `window:call` — what a CLI or agent on ANY host (local, WSL, SSH) asks this window to do to its
 * overlays and panels, relayed by the GUI backend from that host's daemon (`window.call`). Each
 * call names a `domain` and a `cmd`, carries a `correlationId`, and is answered with exactly one
 * `window:callResult`.
 *
 * This module is the registry and the answer: domain → cmd → handler, and the mapping of every
 * outcome to a reply. The handlers are window-command-handlers.ts; the wiring to the real stores is
 * window-call-wiring.ts. (`window:command` is a different, older message — the control socket's
 * fire-and-forget rename/split/report, window-commands.ts — and is left as it is.)
 *
 * Pure over a small transport, so routing, error mapping and the correlation echo are unit-tested.
 */
import { connectionKeyFromUri } from '$lib/utils/connection';

/** The fixed reasons a verb may fail with. The daemon maps each to fixed text (RpcErrorScrub). */
export const WINDOW_REASONS = [
  'no-window', 'timeout', 'window-gone', 'busy', 'not-found', 'ambiguous', 'refused', 'unsupported',
  'invalid', 'dirty', 'failed'
] as const;
export type WindowReason = (typeof WINDOW_REASONS)[number];

/** The longest `detail` the daemon forwards; anything longer is cut here first. */
export const MAX_DETAIL_CHARS = 200;

/**
 * Thrown by a handler for an outcome the caller should act on. `detail` is made from fixed strings
 * (and values the caller itself sent) — never from an exception's message.
 */
export class WindowCommandError extends Error {
  readonly reason: WindowReason;
  readonly detail?: string;
  constructor(reason: WindowReason, detail?: string) {
    super(detail ?? reason);
    this.name = 'WindowCommandError';
    this.reason = reason;
    this.detail = detail;
  }
}

/** A call as the GUI backend relays it. */
export interface WindowCall {
  correlationId?: string | null;
  domain?: string | null;
  cmd?: string | null;
  args?: Record<string, unknown> | null;
  /** The daemon process the caller's token proved, or null (the user's own shell, a script). */
  callerProcessId?: string | null;
  /** The connection key of the host the call came from; null or "local" for the local daemon. */
  host?: string | null;
}

export interface WindowCallContext {
  callerProcessId: string | null;
  /** Normalised: never null — `local` for the local daemon. */
  host: string;
}

export type WindowHandler = (args: Record<string, unknown>, ctx: WindowCallContext) => unknown;
export type WindowDomain = Record<string, WindowHandler>;

export type WindowResult =
  | { correlationId: string; ok: true; result: unknown }
  | { correlationId: string; ok: false; reason: WindowReason; detail?: string };

function clip(text: string, max: number): string {
  return text.length > max ? text.slice(0, max) : text;
}

/**
 * The host key a call came from; `local` is a key like any other (connection.svelte.ts). The GUI
 * backend stamps a call with the host's URI (`workspace://user@host`, the form desktop owners use),
 * while terminals are keyed by connection key (`user@host:22`), so a URI is read through the same
 * mapping the terminals' keys come from. Comparing the two raw made every editor/viewer/panel/chat
 * call from an SSH host fail as `not-found`.
 */
export function normaliseHost(host: string | null | undefined): string {
  if (!host) return 'local';
  return host.includes('://') ? (connectionKeyFromUri(host) ?? host) : host;
}

function own<T>(record: Readonly<Record<string, T>>, key: string): T | undefined {
  return Object.prototype.hasOwnProperty.call(record, key) ? record[key] : undefined;
}

/**
 * Routes one call to its handler and shapes the reply. Never throws: an unknown verb is
 * `unsupported`, a WindowCommandError is its own reason, anything else is `failed` with a fixed
 * detail — the exception is logged, never forwarded (security requirement 3).
 */
export async function runWindowCall(
  domains: Readonly<Record<string, WindowDomain>>,
  call: WindowCall & { correlationId: string }
): Promise<WindowResult> {
  const correlationId = call.correlationId;
  const domain = typeof call.domain === 'string' ? call.domain : '';
  const cmd = typeof call.cmd === 'string' ? call.cmd : '';
  const verbs = own(domains, domain);
  const handler = verbs ? own(verbs, cmd) : undefined;
  if (!handler) {
    return {
      correlationId, ok: false, reason: 'unsupported',
      detail: `${clip(domain, 40)} ${clip(cmd, 40)} is not something this window can do`
    };
  }
  const args = call.args && typeof call.args === 'object' && !Array.isArray(call.args) ? call.args : {};
  const ctx: WindowCallContext = { callerProcessId: call.callerProcessId || null, host: normaliseHost(call.host) };
  try {
    const result = await handler(args, ctx);
    return { correlationId, ok: true, result: result ?? {} };
  } catch (e) {
    if (e instanceof WindowCommandError) {
      const reason: WindowReason = (WINDOW_REASONS as readonly string[]).includes(e.reason) ? e.reason : 'failed';
      return e.detail !== undefined
        ? { correlationId, ok: false, reason, detail: clip(e.detail, MAX_DETAIL_CHARS) }
        : { correlationId, ok: false, reason };
    }
    console.warn(`[window:call] ${domain} ${cmd} failed`, e);
    return { correlationId, ok: false, reason: 'failed', detail: 'the window could not complete the command' };
  }
}

export interface WindowCallTransport {
  on(type: 'window:call', handler: (payload: WindowCall) => void): () => void;
  send(type: 'window:callResult', payload: WindowResult): void;
  /** Run after each handler settles, before the reply (flush-sync: handlers run off the WebSocket). */
  afterEach?: () => void;
}

/**
 * Starts answering calls; returns the unsubscribe. A call with no correlation id is dropped — a
 * reply is never sent, or matched, on a null or empty id.
 */
export function subscribeWindowCalls(
  domains: Readonly<Record<string, WindowDomain>>,
  transport: WindowCallTransport
): () => void {
  return transport.on('window:call', (payload) => {
    const correlationId = payload?.correlationId;
    if (!correlationId || typeof correlationId !== 'string') return;
    void runWindowCall(domains, { ...payload, correlationId }).then((reply) => {
      transport.afterEach?.();
      transport.send('window:callResult', reply);
    });
  });
}
