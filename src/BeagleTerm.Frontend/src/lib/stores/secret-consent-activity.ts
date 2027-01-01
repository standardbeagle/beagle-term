/**
 * While a secret-consent question (docs/design/secrets/SPEC.md §6.2) is open, the terminals on the
 * host it asks about are waiting on the user: their connect is lending nothing until it is answered.
 * They show `needs-input` for exactly that long, so the dock, the rail and the tab say so even when
 * the dialog is behind another window.
 *
 * The host is matched by the BACKEND's connection key on both sides — the question carries it, and
 * `processConnectionKey` reads the session manager's own — never by parsing a URI.
 */
import type { SecretConsentQuestion } from './secret-consent.svelte';

export interface ConsentProcess {
  id: string;
  daemonProcessId?: string;
  sessionManagerId?: string;
  source?: { kind?: string; uri?: string };
}

export function consentEvidence(q: Pick<SecretConsentQuestion, 'names' | 'kind'>): string {
  if (q.kind === 'hook') return 'Asking whether to set the command that runs after each backup';
  if (q.kind === 'folder') return 'Asking whether to change the folder backups go to';
  if (q.kind === 'restore') return 'Asking whether to restore a backup of your secrets';
  const names = q.names.length <= 3 ? q.names.join(', ') : `${q.names.slice(0, 3).join(', ')} and ${q.names.length - 3} more`;
  if (q.kind === 'store') return `Asking whether to store ${names}`;
  if (q.kind === 'delivery') return `Asking whether to change how new terminals get ${names}`;
  return `Asking whether ${names} may be used on this host`;
}

/** What a terminal shows while a consent question waits: its words, and which question it is. */
export interface ConsentHold {
  evidence: string;
  ask: string;
}

/**
 * Activity id (the daemon's process id when known) → its hold, for every process on an asked host, or for the one terminal on this
 * computer that asks. A host or a terminal with several questions shows the first the user has not cleared: one put away must not
 * hide the next.
 */
export function consentHolds(
  questions: readonly SecretConsentQuestion[],
  processes: Iterable<ConsentProcess>,
  keyOf: (p: ConsentProcess) => string,
  cleared: (ask: string) => boolean
): Map<string, ConsentHold> {
  const byHost = new Map<string, ConsentHold>();
  const byTerminal = new Map<string, ConsentHold>();
  for (const q of questions) {
    const [asked, key] = q.terminal ? [byTerminal, q.terminal.processId] : [byHost, q.connectionKey];
    if (!key) continue;
    const shown = asked.get(key);
    if (!shown || (cleared(shown.ask) && !cleared(q.correlationId))) asked.set(key, { evidence: consentEvidence(q), ask: q.correlationId });
  }
  const holds = new Map<string, ConsentHold>();
  if (byHost.size === 0 && byTerminal.size === 0) return holds;
  for (const p of processes) {
    const id = p.daemonProcessId ?? p.id;
    const hold = byTerminal.get(id) ?? byHost.get(keyOf(p));
    if (hold) holds.set(id, hold);
  }
  return holds;
}

/** Brings the store's holds to `next`: holds what is asked, releases what no longer is. */
export function syncConsentHolds(
  store: { hold(id: string, evidence: string, ask: string): void; release(id: string): void; heldIds(): string[] },
  next: Map<string, ConsentHold>,
  owned: Set<string>
): void {
  for (const id of [...owned]) {
    if (!next.has(id)) {
      store.release(id);
      owned.delete(id);
    }
  }
  for (const [id, { evidence, ask }] of next) {
    store.hold(id, evidence, ask);
    owned.add(id);
  }
}
