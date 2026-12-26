/**
 * The one request/response layer over the frontend↔GUI message bus.
 *
 * The bus itself (`messages.ts`) is deliberately a fire-and-forget pub/sub: `send` a type, `on` a
 * type. That is the right primitive for output streams, but most features are not streams — they
 * are requests that expect exactly one answer. Every one of them used to re-implement the
 * matching itself, and they disagreed in ways that were bugs rather than style:
 *
 *   - `db:*` matched on a `pending` record with **no deadline at all** — a dropped reply hangs the
 *     widget in `loading` forever.
 *   - `sm:connect` resolved a Promise that **can never reject on silence**; a lost `sm:connected`
 *     leaves the caller awaiting a session that will never arrive.
 *   - `profile:detect-wsl` resolved on *any* `profile:wsl:result`, so two concurrent calls swap
 *     answers; `profile:delete` rolled back on *any* `profile:error` for five seconds.
 *   - `filetree:*` had a deadline, but a fixed one on total duration.
 *   - `pty:resolveCommand` had the only correct deadline in the codebase — on *silence*, restarted
 *     by a progress tick — and it was reachable from exactly one call site.
 *   - Nothing failed fast when the transport dropped: a reconnect left every in-flight request
 *     waiting for a reply from a backend that had already forgotten the request.
 *
 * This module is `pty:resolveCommand`'s semantics, generalised, with the backend heartbeat made
 * generic to match (`GuiRequestProgress` ticks `rpc:progress` for every correlated message type,
 * so a slow handler is never mistaken for a dead one).
 *
 * ## Correlation
 *
 * Every request mints a `correlationId` before sending, per the `correlation-ids` rule. Replies
 * are matched on that id and nothing else — an id-less reply is *never* matched, because a
 * missing id compares equal to a missing id and would deliver one widget's answer to all of them.
 * `requestId` is accepted as an inbound alias while the older call sites migrate; both are sent.
 */

import { send, on, onConnectionChange, discardQueued } from '$lib/stores/messages';
import { LINK_DOWN_CODE, neverSent } from '$lib/stores/late-delivery';

/** Silence budget before a request is declared dead. Restarted by every progress tick. */
export const DEFAULT_RPC_TIMEOUT_MS = 10_000;

/**
 * The shortest deadline {@link scaledSilenceMs} will produce. Above the GUI heartbeat's widest gap
 * (`GuiRequestProgress`: first tick at 1s, then every 2s), so a request that is being answered
 * slowly still outlives a shortened deadline — only a truly silent one fails early.
 */
export const MIN_SCALED_SILENCE_MS = 2_500;

/**
 * Test-only: the silence budget to arm for `ms`, shortened when an E2E spec has asked for it.
 *
 * The specs that prove a silent request ends in an error (stalled-requests.spec.ts) otherwise sit
 * out each production budget in full — 10s to 30s apiece, minutes per run — to watch a timer
 * fire. A spec sets `window.__beagleTestSilenceScale` (0 < scale < 1) for the window it is
 * testing and deletes it after; every deadline armed meanwhile, through {@link tryRequest} or
 * {@link silenceDeadline}, is that fraction of its budget, never below
 * {@link MIN_SCALED_SILENCE_MS}.
 *
 * Unreachable in a production build: `import.meta.env.DEV` is a compile-time `false` there, so
 * this is `return ms` and the override is dead code. In a dev build it does nothing until a test
 * sets the property explicitly, and it can only shorten a budget — never lengthen or remove one.
 * The production defaults themselves are unchanged, and pinned in rpc.test.ts.
 */
export function scaledSilenceMs(ms: number): number {
  if (!import.meta.env.DEV) return ms;
  const scale = (globalThis as { __beagleTestSilenceScale?: unknown }).__beagleTestSilenceScale;
  if (typeof scale !== 'number' || !(scale > 0) || !(scale < 1)) return ms;
  return Math.max(Math.round(ms * scale), Math.min(ms, MIN_SCALED_SILENCE_MS));
}

/** Emitted by the GUI for every correlated request that is still being handled. */
const GENERIC_PROGRESS_TYPE = 'rpc:progress';

/** The dispatcher's structured failure message. Only routed when it carries our correlation id. */
const GENERIC_ERROR_TYPE = 'error';

export type RpcFailureCode =
  /** No reply and no progress tick within the silence budget. */
  | 'timeout'
  /** The transport link dropped while the request was in flight. */
  | 'disconnected'
  /** The backend answered with an error. */
  | 'backend'
  /** The caller aborted via `AbortSignal`. */
  | 'aborted';

export class RpcError extends Error {
  readonly code: RpcFailureCode;
  readonly method: string;
  readonly correlationId: string;
  /**
   * The backend's error reply itself, for a `backend` failure that arrived on an error type —
   * where a structured refusal carries what the message cannot (`code`, `holderClientId`).
   */
  readonly payload?: unknown;

  constructor(code: RpcFailureCode, method: string, correlationId: string, message: string, payload?: unknown) {
    super(message);
    this.name = 'RpcError';
    this.code = code;
    this.method = method;
    this.correlationId = correlationId;
    this.payload = payload;
  }
}

export interface RpcOptions {
  /**
   * Deadline on **silence**, not on duration — every progress tick restarts it. A fixed
   * total-duration deadline cannot tell a slow backend from a dead one and reports one as the
   * other, which is how a ~10s cold `sm.connect` surfaced as commands that did nothing.
   */
  timeoutMs?: number;
  /** Message types that resolve the request. Defaults to `${method}:result`. */
  resultTypes?: readonly string[];
  /** Message types that reject the request. Defaults to `${method}:error`. */
  errorTypes?: readonly string[];
  /** Extra message types that restart the deadline. `rpc:progress` is always included. */
  progressTypes?: readonly string[];
  /** Rejects the request with code `aborted` when signalled. */
  signal?: AbortSignal;
  /**
   * Treat a reply carrying a non-empty `error` field (or an explicit `ok: false` /
   * `success: false`) as a failure even when it arrived on a result type. Most handlers report
   * failures that way rather than on a separate type. A `message` alone is never a failure on a
   * result type. Defaults to true.
   */
  errorField?: boolean;
}

/** The failure of a request that never left this page: `LINK_DOWN_CODE` in its payload tells it from one that may have arrived. */
const notSent = (code: RpcFailureCode, method: string, correlationId: string): RpcError =>
  new RpcError(code, method, correlationId, `${method}: not sent, the link to the backend is down`, { code: LINK_DOWN_CODE });

/** A settled request, for callers that would rather branch than catch. */
export type RpcOutcome<T> =
  | { ok: true; value: T }
  | { ok: false; error: RpcError };

interface Pending {
  readonly method: string;
  readonly correlationId: string;
  readonly settle: (outcome: RpcOutcome<unknown>) => void;
}

/**
 * In-flight requests, for the disconnect sweep and for diagnostics. Routing itself does not go
 * through this map — each request owns its own bus subscriptions, so a settled request stops
 * listening immediately and no shared cache can outlive it. An earlier refcounted
 * one-subscription-per-type cache saved a handful of handler slots on cold message types and
 * bought a lifetime coupling to the bus in exchange; not worth it.
 */
const pending = new Map<string, Pending>();

/**
 * Reads the correlation id off an inbound payload. Returns null for blank/absent — a blank id
 * must never match a blank id.
 */
export function correlationOf(payload: unknown): string | null {
  if (!payload || typeof payload !== 'object') return null;
  const record = payload as Record<string, unknown>;
  for (const field of ['correlationId', 'requestId'] as const) {
    const value = record[field];
    if (typeof value === 'string' && value.trim() !== '') return value;
  }
  return null;
}

/**
 * True when `payload` belongs to the request identified by `correlationId`. Exported for the
 * create-then-stream call sites (PTY, agent chats) that own their own event loop but must apply
 * the same strict matching.
 */
export function matchesCorrelation(payload: unknown, correlationId: string): boolean {
  return correlationOf(payload) === correlationId;
}

/**
 * The failure text on a reply, if it carries one.
 *
 * `error` is a bare string on most handlers and a structured object on the capability proxies
 * (`{ kind, message, rpcCode }`). Reading only the string spelling silently treated a structured
 * failure as a success, which is worse than either — the caller gets a result payload whose
 * `result` is null.
 */
function errorTextOf(payload: unknown): string | null {
  if (!payload || typeof payload !== 'object') return null;
  const record = payload as Record<string, unknown>;
  for (const candidate of [record.error, record.message]) {
    if (typeof candidate === 'string' && candidate.trim() !== '') return candidate;
    if (candidate && typeof candidate === 'object') {
      const nested = (candidate as Record<string, unknown>).message;
      if (typeof nested === 'string' && nested.trim() !== '') return nested;
      // A structured error with no message still means failure — do not report success.
      return 'request failed';
    }
  }
  return null;
}

/**
 * The failure a reply on a RESULT type carries, or null when it is a success.
 *
 * A result-typed reply fails only when it says so: a non-empty `error`, or an explicit
 * `ok: false` / `success: false`. A bare `message` is DATA there — `git:mergeState` returns the
 * merge message in `message`, and reading that as the failure text meant the conflict view never
 * loaded during a real merge. (`message` is still the failure text on an error TYPE — the
 * dispatcher's generic `error` carries nothing else — and of a reply already flagged as failed.)
 */
function resultFailureOf(payload: unknown, fallback: string): string | null {
  if (!payload || typeof payload !== 'object') return null;
  const record = payload as Record<string, unknown>;
  const flaggedFailed = record.ok === false || record.success === false;
  const error = record.error;
  const hasError = (typeof error === 'string' && error.trim() !== '')
    || (error !== null && typeof error === 'object');
  if (!hasError && !flaggedFailed) return null;
  return errorTextOf(payload) ?? fallback;
}


// A dropped link means every in-flight request is waiting on a backend that no longer holds it.
// Failing them here is what turns a reconnect into a retryable error instead of a permanent hang.
onConnectionChange((change) => {
  if (change.status !== 'disconnected') return;
  for (const entry of [...pending.values()]) {
    entry.settle({
      ok: false,
      error: new RpcError(
        'disconnected',
        entry.method,
        entry.correlationId,
        `${entry.method}: the connection to the backend dropped before a reply arrived`
      )
    });
  }
});

/**
 * Issue a correlated request and resolve with its reply payload.
 *
 * The `correlationId` is minted here and merged into `payload` — callers must not supply one.
 * Rejects with {@link RpcError} on backend error, silence, transport loss, or abort.
 */
export async function request<TResult = unknown>(
  method: string,
  payload: Record<string, unknown> = {},
  options: RpcOptions = {}
): Promise<TResult> {
  const outcome = await tryRequest<TResult>(method, payload, options);
  if (!outcome.ok) throw outcome.error;
  return outcome.value;
}

/** As {@link request}, but returns a discriminated outcome instead of throwing. */
export function tryRequest<TResult = unknown>(
  method: string,
  payload: Record<string, unknown> = {},
  options: RpcOptions = {}
): Promise<RpcOutcome<TResult>> {
  const correlationId = crypto.randomUUID();
  const timeoutMs = scaledSilenceMs(options.timeoutMs ?? DEFAULT_RPC_TIMEOUT_MS);
  const resultTypes = new Set(options.resultTypes ?? [`${method}:result`]);
  const errorTypes = new Set(options.errorTypes ?? [`${method}:error`]);
  const progressTypes = new Set([
    GENERIC_PROGRESS_TYPE,
    `${method}:progress`,
    ...(options.progressTypes ?? [])
  ]);
  // The dispatcher's generic `error` reply is routed only when it echoes our id, so it can never
  // fail an unrelated request. Cheap to listen for, and it is the only reply some failures get.
  errorTypes.add(GENERIC_ERROR_TYPE);

  const errorField = options.errorField ?? true;

  return new Promise<RpcOutcome<TResult>>((resolve) => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let settled = false;
    const unsubscribes: Array<() => void> = [];

    let sent = false;
    const onAbort = () => {
      const abandoned = sent && !settled;
      settle({
        ok: false,
        error: new RpcError('aborted', method, correlationId, `${method}: aborted by caller`)
      });
      // Settling here is local. Tell the backend too, so a handler that can stop early does: a
      // superseded completion used to run to the end on the daemon, holding the session's
      // runspace and chain ahead of the command typed next. Fire-and-forget; an id the backend
      // no longer holds is ignored.
      if (abandoned) send('rpc:cancel', { correlationId });
    };

    function settle(outcome: RpcOutcome<unknown>): void {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      pending.delete(correlationId);
      for (const unsubscribe of unsubscribes.splice(0)) unsubscribe();
      options.signal?.removeEventListener('abort', onAbort);
      // A request that failed without a reply may still be sitting in the bus's reconnect-gap
      // queue, waiting to be replayed to a backend whose answer nobody will read. Pull it out:
      // the caller has been told it failed, and a request must not run after that.
      // If it was still there it never left this page, and the failure says so.
      if (!outcome.ok && discardQueued(correlationId) && outcome.error.code !== 'aborted')
        outcome = { ok: false, error: notSent(outcome.error.code, method, correlationId) };
      resolve(outcome as RpcOutcome<TResult>);
    }

    const onSilence = () =>
      settle({
        ok: false,
        error: new RpcError(
          'timeout',
          method,
          correlationId,
          `${method}: no reply and no progress for ${timeoutMs}ms — the backend or session ` +
            `bridge may be disconnected`
        )
      });

    const restartDeadline = () => {
      if (settled) return;
      clearTimeout(timer);
      timer = setTimeout(onSilence, timeoutMs);
    };

    /** Subscribes to `type`, delivering only payloads that carry THIS request's id. */
    const listen = (type: string, handle: (payload: unknown) => void) => {
      unsubscribes.push(
        on<unknown>(type, (payload) => {
          // Unroutable by construction — a reply without an id is never guessed at.
          if (correlationOf(payload) !== correlationId) return;
          handle(payload);
        })
      );
    };

    // Progress first: a type used for both progress and results would otherwise settle the
    // request on its first heartbeat.
    for (const type of progressTypes) listen(type, restartDeadline);

    for (const type of errorTypes) {
      if (progressTypes.has(type)) continue;
      listen(type, (payload) =>
        settle({
          ok: false,
          error: new RpcError(
            'backend',
            method,
            correlationId,
            errorTextOf(payload) ?? `${method} failed`,
            payload
          )
        })
      );
    }

    for (const type of resultTypes) {
      if (progressTypes.has(type) || errorTypes.has(type)) continue;
      listen(type, (payload) => {
        const error = errorField ? resultFailureOf(payload, `${method} failed`) : null;
        if (error !== null) {
          // The reply rides along: a failure the result type reports (`view:info {exists: false}`)
          // still carries facts the caller reads (which host, which path).
          settle({ ok: false, error: new RpcError('backend', method, correlationId, error, payload) });
          return;
        }
        settle({ ok: true, value: payload });
      });
    }

    pending.set(correlationId, { method, correlationId, settle });
    timer = setTimeout(onSilence, timeoutMs);

    if (options.signal) {
      if (options.signal.aborted) {
        onAbort();
        return;
      }
      options.signal.addEventListener('abort', onAbort, { once: true });
    }

    // Sent under both spellings so handlers that still read `requestId` keep working unchanged.
    const outcome = send(method, { ...payload, correlationId, requestId: correlationId });
    sent = true;
    // The link is down and the request was not kept for its return (late-delivery.ts): say so now
    // rather than at the deadline.
    if (neverSent(outcome)) {
      settle({
        ok: false,
        error: notSent('disconnected', method, correlationId)
      });
    }
  });
}

/** In-flight request count. Test/diagnostic use — a non-zero idle value is a leak. */
export function inFlightCount(): number {
  return pending.size;
}

/**
 * A deadline that budgets **silence** for one correlated request, for call sites that keep their
 * own pending bookkeeping and so cannot use {@link request}.
 *
 * Two such call sites exist and both have a good reason: the file tree keys pending requests by
 * (session, path) so it can cancel a listing whose directory was collapsed mid-flight, and PTY
 * creation binds a long-lived event stream rather than a single reply. Neither should have to
 * hand-roll the heartbeat handling to get the same timeout semantics as everything else.
 *
 * Returns a disposer; call it exactly once when the request settles, by any route.
 */
export function silenceDeadline(
  correlationId: string,
  timeoutMs: number,
  onSilence: () => void,
  extraProgressTypes: readonly string[] = []
): () => void {
  timeoutMs = scaledSilenceMs(timeoutMs);
  let timer: ReturnType<typeof setTimeout> | undefined = setTimeout(onSilence, timeoutMs);

  const restart = () => {
    if (timer === undefined) return;
    clearTimeout(timer);
    timer = setTimeout(onSilence, timeoutMs);
  };

  const unsubscribes = [GENERIC_PROGRESS_TYPE, ...extraProgressTypes].map((type) =>
    on<unknown>(type, (payload) => {
      if (correlationOf(payload) !== correlationId) return;
      restart();
    })
  );

  return () => {
    clearTimeout(timer);
    timer = undefined;
    for (const unsubscribe of unsubscribes) unsubscribe();
  };
}
