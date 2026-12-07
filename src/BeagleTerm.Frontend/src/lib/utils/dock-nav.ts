/**
 * Which dock card the keyboard is on, as pure functions over the dock's card order (the ids
 * DockSidebar draws, in order). The dock's key context (keybindings.svelte.ts `dock`) and the
 * Shift+Alt+Up entry both ask here, so the rules have one copy and a unit test.
 */
import type { DockAction } from '$lib/stores/keybindings.svelte';

/**
 * The card Shift+Alt+Up selects: the most recently docked one while it is still on the dock,
 * else the last card (the dock's order is dock order until the user drags it). Null when the
 * dock holds nothing.
 */
export function entrySelection(ids: readonly string[], lastDocked: string | null | undefined): string | null {
  if (ids.length === 0) return null;
  if (lastDocked && ids.includes(lastDocked)) return lastDocked;
  return ids[ids.length - 1];
}

/**
 * Where a navigation key moves the selection. Stops at the ends rather than wrapping, like the
 * rail's rows. A selection no longer on the dock starts again from the entry card's neighbour
 * rule: next → first, prev → last.
 */
export function moveSelection(ids: readonly string[], current: string | null, action: DockAction): string | null {
  if (ids.length === 0) return null;
  const at = current ? ids.indexOf(current) : -1;
  switch (action) {
    case 'dock:first': return ids[0];
    case 'dock:last': return ids[ids.length - 1];
    case 'dock:next': return at < 0 ? ids[0] : ids[Math.min(at + 1, ids.length - 1)];
    case 'dock:prev': return at < 0 ? ids[ids.length - 1] : ids[Math.max(at - 1, 0)];
    default: return at < 0 ? null : ids[at];
  }
}

/**
 * The card the keyboard lands on once `removed` leaves the dock (shut down from the keyboard):
 * the one after it, else the one before, else nothing.
 */
export function selectionAfterRemoval(ids: readonly string[], removed: string): string | null {
  const at = ids.indexOf(removed);
  if (at < 0) return ids[ids.length - 1] ?? null;
  return ids[at + 1] ?? ids[at - 1] ?? null;
}
