/**
 * The Allow / Deny questions of every session server this window is connected to (`UserConsent`), for the dialog that shows
 * them wherever the user is ({@link ConsentDialog}). The daemon owns the question and how long it waits; this holds only which
 * ones the user put off in this window.
 */
import { isConsentQuestion, surfaces, surfaceKey, type Surface } from './surfaces.svelte';

/** A session server that starts anew counts from 1 again: the time it was asked tells its question from an earlier one. */
const keyOf = (s: Surface): string => `${surfaceKey('', s.ownerProcessId, s.id)}@${s.updatedAt ?? s.seq}`;

function createConsentQuestions() {
  let later = $state.raw<ReadonlySet<string>>(new Set());

  /** Oldest first: it is the one whose time runs out first. */
  const waiting = $derived(
    surfaces.all.filter(isConsentQuestion).sort((a, b) => (a.updatedAt ?? '').localeCompare(b.updatedAt ?? '') || a.seq - b.seq)
  );
  const current = $derived(waiting.find((s) => !later.has(keyOf(s))) ?? null);

  return {
    get waiting(): readonly Surface[] { return waiting; },
    /** The one to show now, or null when none waits or all were put off. */
    get current(): Surface | null { return current; },
    keyOf,
    /** "Later": nothing is answered, and the question waits behind the status bar's marker. */
    putOff(s: Surface): void {
      const still = new Set(waiting.map(keyOf));
      later = new Set([...later, keyOf(s)].filter((k) => still.has(k)));
    },
    /** The marker was pressed: every question that waits is shown again, one after the other. */
    reopen(): void { later = new Set(); }
  };
}

export const consentQuestions = createConsentQuestions();
