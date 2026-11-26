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

export function consentEvidence(q: Pick<SecretConsentQuestion, 'names'>): string {
  const names = q.names.length <= 3 ? q.names.join(', ') : `${q.names.slice(0, 3).join(', ')} and ${q.names.length - 3} more`;
  return `Asking whether ${names} may be used on this host`;
}

/** Activity id (the daemon's process id when known) → evidence, for every process on an asked host. */
export function consentHolds(
  questions: readonly SecretConsentQuestion[],
  processes: Iterable<ConsentProcess>,
  keyOf: (p: ConsentProcess) => string
): Map<string, string> {
  const byHost = new Map<string, string>();
  for (const q of questions) if (q.connectionKey && !byHost.has(q.connectionKey)) byHost.set(q.connectionKey, consentEvidence(q));
  const holds = new Map<string, string>();
  if (byHost.size === 0) return holds;
  for (const p of processes) {
    const evidence = byHost.get(keyOf(p));
    if (evidence) holds.set(p.daemonProcessId ?? p.id, evidence);
  }
  return holds;
}

/** Brings the store's holds to `next`: holds what is asked, releases what no longer is. */
export function syncConsentHolds(
  store: { hold(id: string, evidence: string): void; release(id: string): void; heldIds(): string[] },
  next: Map<string, string>,
  owned: Set<string>
): void {
  for (const id of [...owned]) {
    if (!next.has(id)) {
      store.release(id);
      owned.delete(id);
    }
  }
  for (const [id, evidence] of next) {
    store.hold(id, evidence);
    owned.add(id);
  }
}
