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
 *
 * What is still held back stays known after that: `secret:waitingChanged` carries the backend's whole
 * list, which Settings > Secrets and the Inbox show, and `secret:askAgain` puts the question back.
 */

import { neverSent } from '$lib/stores/late-delivery';
import type { SecretDelivery } from '$lib/stores/secrets.svelte';
import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';

export type SecretConsentAnswer = 'allow-host' | 'allow-once' | 'deny' | 'not-now' | 'store' | 'change';

/**
 * `lend`: may secrets already in the vault go to this host? `store`: a program on this host
 * (`bctl secret set` / `import`) asked to ADD secrets to the vault — answered `store`, `deny`
 * or `not-now`. `delivery`: a program there (`bctl secret delivery`) asked to change how secrets
 * already in the vault are handed to new terminals — answered `change`, `deny` or `not-now`.
 * `hook`: a terminal on this computer (`bctl secret backup-hook set`) asked to set the command that
 * runs after each backup, with the named secrets — answered as `delivery` is.
 * `folder`: a terminal here asked to set the folder the backups go to, and `restore`: to restore a
 * backup (`bctl secret restore`), with the names it would add or replace — both answered as `delivery` is.
 */
export type SecretConsentKind = 'lend' | 'store' | 'delivery' | 'hook' | 'folder' | 'restore';

const KINDS: readonly unknown[] = ['lend', 'store', 'delivery', 'hook', 'folder', 'restore'] satisfies SecretConsentKind[];

/** What a terminal on this computer asks; a host's question has none. */
export interface SecretTerminalAsk {
  /** The terminal, when it is still there. */
  processId: string | null;
  /** For a store or a restore: each secret as it would be in the vault. */
  stores: { name: string; aliases: string[]; scopes: string[]; delivery: SecretDelivery; description: string }[];
  /** For a hook: the command, and how long it may run. */
  command: string;
  timeoutSeconds: number | null;
  /** For a folder: where backups would go, or null for no more backups; and where they go now. */
  folder: string | null;
  currentFolder: string | null;
  /** For a restore: the backup's recovery key would become this computer's. */
  adoptsRecoveryKey: boolean;
}

export interface SecretConsentQuestion {
  correlationId: string;
  /** The host the secrets would go to, as the backend keys its connections. */
  connectionKey: string;
  /** Secret names (never values). */
  names: string[];
  kind: SecretConsentKind;
  /** For a store or a restore: the names already in the vault, which it would replace. */
  replacing: string[];
  /** For a delivery change: what the secrets would become. */
  delivery: SecretDelivery;
  /** Set when a terminal on this computer asks, and not a host. */
  terminal: SecretTerminalAsk | null;
  /** How long the backend waits, in ms; the dialog counts down from this. */
  timeoutMs: number;
  /** When the backend stops waiting (ms since epoch), stamped on arrival. */
  deadline: number;
}

const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);

function normalizeTerminal(value: unknown): SecretTerminalAsk | null {
  if (!value || typeof value !== 'object') return null;
  const t = value as Record<string, unknown>;
  return {
    processId: typeof t.processId === 'string' ? t.processId : null,
    stores: (Array.isArray(t.stores) ? t.stores : []).flatMap((s: Record<string, unknown> | null) =>
      typeof s?.name === 'string'
        ? [{ name: s.name, aliases: strings(s.aliases), scopes: strings(s.scopes),
            delivery: s.delivery === 'auto-agents' || s.delivery === 'on-request' ? s.delivery : 'auto',
            description: typeof s.description === 'string' ? s.description : '' }]
        : []),
    command: typeof t.command === 'string' ? t.command : '',
    timeoutSeconds: typeof t.timeoutSeconds === 'number' ? t.timeoutSeconds : null,
    folder: typeof t.folder === 'string' ? t.folder : null,
    currentFolder: typeof t.currentFolder === 'string' ? t.currentFolder : null,
    adoptsRecoveryKey: t.adoptsRecoveryKey === true
  };
}

/** Whether there is something to ask: a backup's command, folder or recovery key may come without a secret's name. */
function isComplete(kind: SecretConsentKind, names: string[], terminal: SecretTerminalAsk | null): boolean {
  switch (kind) {
    case 'hook':
      return !!terminal?.command;
    case 'folder':
      return terminal !== null;
    case 'restore':
      return terminal !== null && (names.length > 0 || terminal.adoptsRecoveryKey);
    default:
      return names.length > 0;
  }
}

function normalize(payload: unknown, now: number): SecretConsentQuestion | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  if (typeof p.correlationId !== 'string' || p.correlationId === '') return null;
  const names = strings(p.names);
  const terminal = normalizeTerminal(p.terminal);
  const kind = KINDS.includes(p.kind) ? (p.kind as SecretConsentKind) : 'lend';
  if (!isComplete(kind, names, terminal)) return null;
  const timeoutMs = typeof p.timeoutMs === 'number' && p.timeoutMs > 0 ? p.timeoutMs : 180_000;
  return {
    correlationId: p.correlationId,
    connectionKey: typeof p.connectionKey === 'string' ? p.connectionKey : '',
    names,
    kind,
    replacing: strings(p.replacing),
    delivery: p.delivery === 'auto' || p.delivery === 'auto-agents' ? p.delivery : 'on-request',
    terminal,
    timeoutMs,
    deadline: now + timeoutMs
  };
}

/** A secret a connected host is allowed by "Every remote host" and does not have: the user has not said yes there. */
export interface SecretWaiting {
  connectionKey: string;
  name: string;
  /** They said no; otherwise the question was never answered. */
  denied: boolean;
  /** When the host first had to go without it (ms since epoch). */
  since: number;
  /** The last question about it; a new question has a new one. */
  ask: string;
}

function normalizeWaiting(payload: unknown): SecretWaiting[] | null {
  const list = (payload as { waiting?: unknown } | null)?.waiting;
  if (!Array.isArray(list)) return null;
  return list.flatMap((w: Record<string, unknown> | null) =>
    typeof w?.connectionKey === 'string' && typeof w.name === 'string'
      ? [{ connectionKey: w.connectionKey, name: w.name, denied: w.denied === true, since: Date.parse(String(w.since)) || Date.now(), ask: String(w.ask ?? '') }]
      : []);
}

function createSecretConsentStore() {
  let queue = $state<SecretConsentQuestion[]>([]);
  let waiting = $state<SecretWaiting[]>([]);

  function remove(correlationId: string) {
    queue = queue.filter((q) => q.correlationId !== correlationId);
  }

  const api = {
    /** Every open question, oldest first. */
    get pending(): readonly SecretConsentQuestion[] {
      return queue;
    },

    /** Every secret held back from a connected host until the user answers. */
    get waiting(): readonly SecretWaiting[] {
      return waiting;
    },

    /**
     * Puts the question for a host back on screen, about one secret or all it waits for. Allows nothing.
     * Returns why it could not, or null.
     */
    async askAgain(connectionKey: string, name?: string): Promise<string | null> {
      const outcome = await tryRequest('secret:askAgain', name ? { connectionKey, name } : { connectionKey });
      return outcome.ok ? null : outcome.error.message;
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
        }),
        on<unknown>('secret:waitingChanged', (payload) => {
          waiting = normalizeWaiting(payload) ?? waiting;
          flushSync();
        })
      ];
      send('secret:consentPending', {});
      return () => offs.forEach((off) => off());
    },

    reset(): void {
      queue = [];
      waiting = [];
    }
  };
  return api;
}

export const secretConsentStore = createSecretConsentStore();
