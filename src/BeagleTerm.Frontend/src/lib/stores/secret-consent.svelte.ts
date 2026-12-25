/**
 * "Use these secrets on this host?" (docs/design/secrets/SPEC.md §6.2).
 *
 * The GUI backend's `SecretBroker` asks before it lends a secret that reaches a host only through
 * the `hosts:*` wildcard; a secret whose scopes name the host (or `local`) is never asked about.
 * `secret:consentRequested` puts a question up, `secret:consent` answers it on its correlationId,
 * and `secret:consentClosed` takes it down when it ends anywhere else (another window answered, or
 * the backend stopped waiting).
 *
 * An unanswered question is "not now" on the backend: nothing is lent and it is asked again on the
 * next connect. It is never recorded as Deny — silence is not the user's decision. So dismissing
 * the dialog sends `not-now`, and a question whose countdown runs out simply goes.
 */

import { neverSent } from '$lib/stores/late-delivery';
import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';

export type SecretConsentAnswer = 'allow-host' | 'allow-once' | 'deny' | 'not-now' | 'store' | 'change';

/**
 * `lend`: may secrets already in the vault go to this host? `store`: a program on this host
 * (`bctl secret set` / `import`) asked to ADD secrets to the vault — answered `store`, `deny`
 * or `not-now`. `delivery`: a program there (`bctl secret delivery`) asked to change how secrets
 * already in the vault are handed to new terminals — answered `change`, `deny` or `not-now`.
 */
export type SecretConsentKind = 'lend' | 'store' | 'delivery';

export interface SecretConsentQuestion {
  correlationId: string;
  /** The host the secrets would go to, as the backend keys its connections. */
  connectionKey: string;
  /** Secret names (never values). */
  names: string[];
  kind: SecretConsentKind;
  /** For a store: the names already in the vault, which storing would replace. */
  replacing: string[];
  /** For a delivery change: what the secrets would become. */
  delivery: 'auto' | 'on-request';
  /** How long the backend waits, in ms; the dialog counts down from this. */
  timeoutMs: number;
  /** When the backend stops waiting (ms since epoch), stamped on arrival. */
  deadline: number;
}

function normalize(payload: unknown, now: number): SecretConsentQuestion | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  if (typeof p.correlationId !== 'string' || p.correlationId === '') return null;
  const names = Array.isArray(p.names) ? p.names.filter((n): n is string => typeof n === 'string') : [];
  if (names.length === 0) return null;
  const timeoutMs = typeof p.timeoutMs === 'number' && p.timeoutMs > 0 ? p.timeoutMs : 180_000;
  return {
    correlationId: p.correlationId,
    connectionKey: typeof p.connectionKey === 'string' ? p.connectionKey : '',
    names,
    kind: p.kind === 'store' || p.kind === 'delivery' ? p.kind : 'lend',
    replacing: Array.isArray(p.replacing) ? p.replacing.filter((n): n is string => typeof n === 'string') : [],
    delivery: p.delivery === 'auto' ? 'auto' : 'on-request',
    timeoutMs,
    deadline: now + timeoutMs
  };
}

function createSecretConsentStore() {
  let queue = $state<SecretConsentQuestion[]>([]);

  function remove(correlationId: string) {
    queue = queue.filter((q) => q.correlationId !== correlationId);
  }

  const api = {
    /** Every open question, oldest first. */
    get pending(): readonly SecretConsentQuestion[] {
      return queue;
    },

    /** The question on screen. */
    get current(): SecretConsentQuestion | null {
      return queue[0] ?? null;
    },

    /** Records a `secret:consentRequested`; the same id asked again (a replay) is updated in place. */
    request(payload: unknown, now = Date.now()): void {
      const q = normalize(payload, now);
      if (!q) return;
      queue = queue.some((x) => x.correlationId === q.correlationId)
        ? queue.map((x) => (x.correlationId === q.correlationId ? q : x))
        : [...queue, q];
    },

    /** The backend is no longer waiting for this one. */
    close(payload: unknown): void {
      const id = (payload as { correlationId?: unknown } | null)?.correlationId;
      if (typeof id === 'string') remove(id);
    },

    /** The user's answer. Unknown ids are ignored. */
    answer(correlationId: string, answer: SecretConsentAnswer): void {
      if (!queue.some((q) => q.correlationId === correlationId)) return;
      // Not sent (the page's link is down): the question stays, to be answered when it is back.
      if (neverSent(send('secret:consent', { correlationId, answer }))) return;
      remove(correlationId);
    },

    /** Its own countdown ran out: the backend has already stopped waiting, so nothing is sent. */
    expire(correlationId: string): void {
      remove(correlationId);
    },

    /**
     * Subscribes the bus handlers and asks for any question raised before this page mounted.
     * Returns the unsubscribe. Mutate-then-flush: these arrive outside any Svelte event.
     */
    subscribe(): () => void {
      const offs = [
        on<unknown>('secret:consentRequested', (payload) => {
          api.request(payload);
          flushSync();
        }),
        on<unknown>('secret:consentClosed', (payload) => {
          api.close(payload);
          flushSync();
        })
      ];
      send('secret:consentPending', {});
      return () => offs.forEach((off) => off());
    },

    reset(): void {
      queue = [];
    }
  };
  return api;
}

export const secretConsentStore = createSecretConsentStore();
