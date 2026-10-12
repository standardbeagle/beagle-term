/**
 * The lifecycle of ONE pending create or attach of an agent chat, shared by the chats that need it.
 *
 * Three rules live here because each was broken by copying it into a component:
 *
 * - A pending attempt settles on SILENCE (`silenceDeadline`) and on the transport link dropping.
 *   A lost reply, or a socket that went away under it, used to leave the panel on "Starting…"
 *   forever with Close — which kills a running agent — as the only control.
 * - Starting a new attempt DISPOSES the previous one. Dropping the disposer without calling it
 *   leaks the deadline's timer and its progress subscription, and the old timer can fire into the
 *   new attempt (.claude/rules/cleanup-on-destroy).
 * - Only a typed "session gone" from the host may be read as gone. Every other failure is "could
 *   not verify", and verification failures never delete state.
 */
import { onConnectionChange } from '$lib/stores/messages';
import { silenceDeadline } from '$lib/stores/rpc';

/** The `code` on a `*:error` the host sends when it has PROVEN it holds no such session. */
export const SESSION_GONE_CODE = 'session-gone';

/** True only when the error carries the host's typed proof that the session no longer exists. */
export function provesSessionGone(payload: { code?: unknown } | null | undefined): boolean {
  return payload?.code === SESSION_GONE_CODE;
}

/** The `code` on a `*:error` when another live window holds the session and the host kept it there. */
export const HELD_ELSEWHERE_CODE = 'held-elsewhere';

/**
 * The client holding a session the host refused to hand over, or null when the error is not that
 * refusal. A takeover has to NAME the holder it displaces — the host ignores an unnamed one, which
 * is what stops two windows restoring the same desktop from trading a chat back and forth.
 */
export function heldElsewhereHolder(
  payload: { code?: unknown; holderClientId?: unknown } | null | undefined
): string | null {
  return payload?.code === HELD_ELSEWHERE_CODE
    && typeof payload.holderClientId === 'string' && payload.holderClientId.length > 0
    ? payload.holderClientId
    : null;
}

/** What a chat says, and offers, when its session is held by another window. */
export function takeoverOffer(takeOver: () => void): { message: string; actionLabel: string; onRetry: () => void } {
  return {
    message: 'Another window holds this chat. Taking it over disconnects it there.',
    actionLabel: 'Take over',
    onRetry: takeOver
  };
}

/** The line a chat shows when another window took it over. */
export const DISPLACED_MESSAGE =
  'Another window took over this chat. It is still running there; reload this window to take it back.';

export interface PendingAttemptOptions {
  /** The attempt's own correlation id — a fresh one per attempt. */
  correlationId: string;
  /** Silence budget; the daemon's `$/progress` heartbeat restarts it. */
  timeoutMs: number;
  /** Called at most once: the host went silent, or the transport link dropped. */
  onSilence: () => void;
}

/**
 * Starts the deadline for one attempt and returns its disposer. Call the disposer exactly when the
 * attempt settles by any route (answered, failed, superseded, component destroyed).
 */
export function startPendingAttempt(options: PendingAttemptOptions): () => void {
  let fired = false;
  const fire = () => {
    if (fired) return;
    fired = true;
    options.onSilence();
  };

  const disposeDeadline = silenceDeadline(options.correlationId, options.timeoutMs, fire);
  const unsubscribeLink = onConnectionChange((change) => {
    if (change.status === 'disconnected') fire();
  });

  let disposed = false;
  return () => {
    if (disposed) return;
    disposed = true;
    disposeDeadline();
    unsubscribeLink();
  };
}

/** Holds the current attempt; beginning a new one disposes the old. */
export function createAttemptHolder() {
  let dispose: (() => void) | null = null;

  const settle = () => {
    const d = dispose;
    dispose = null;
    d?.();
  };

  return {
    settle,
    begin(options: PendingAttemptOptions) {
      settle();
      dispose = startPendingAttempt(options);
    }
  };
}
