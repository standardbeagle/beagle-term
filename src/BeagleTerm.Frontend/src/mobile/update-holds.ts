/**
 * Work in flight that an automatic update must not cut short (`app-update.ts`): a file going to the computer, a
 * Face ID / fingerprint ceremony. Text the user typed is found on the page itself (`pageIsIdle`); these are the
 * things that leave no text behind. A module singleton, because the phone is one page with one updater.
 */

let held = 0;
const released = new Set<() => void>();

/** Holds automatic updates off until the returned function is called (once; later calls do nothing). */
export function holdUpdates(): () => void {
  held++;
  let done = false;
  return () => {
    if (done) return;
    done = true;
    held--;
    if (held === 0) for (const l of [...released]) l();
  };
}

/** How many holds are open now. */
export function updateHolds(): number {
  return held;
}

/** Told whenever the last hold is released. */
export function onUpdateHoldsReleased(listener: () => void): () => void {
  released.add(listener);
  return () => released.delete(listener);
}
