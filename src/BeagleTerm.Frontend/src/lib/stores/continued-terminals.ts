/**
 * Lost terminals this window has asked to be started again (`process:spawn {continueOf}`).
 *
 * The lost one's record goes with its tombstone, as when the user dismisses it, and can reach the session server before the
 * start does. The server deletes what it kept of a terminal the user closed, and the reopened one needs just that, so the
 * window says which of the two it was.
 */

const continued = new Set<string>();
const MAX = 512;

export function rememberContinued(processId: string): void {
  continued.add(processId);
  for (const oldest of continued) {
    if (continued.size <= MAX) break;
    continued.delete(oldest);
  }
}

/** The payload of `desktop:forgetAttachment` for a terminal. */
export function forgetPayload(processId: string): { id: string; reason?: 'continued' } {
  return continued.has(processId) ? { id: processId, reason: 'continued' } : { id: processId };
}

/** Test seam. */
export function resetContinued(): void {
  continued.clear();
}
