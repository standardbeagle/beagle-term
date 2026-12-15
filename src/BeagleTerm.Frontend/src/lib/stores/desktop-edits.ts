/**
 * What this window just did to a desktop, told to whatever else in the page keeps a copy of it.
 *
 * A host's listing (`host-desktops`) is such a copy, and `desktop.svelte.ts` cannot call it: that store
 * imports this one. The daemon's `desktop:changed` brings the same news a round trip later, and a
 * daemon too old to announce never does.
 *
 * **A desktop that was shut down stays gone.** A listing asked for before the shutdown can answer after
 * it, and applying it put the desktop back on the rail. Ids are minted once, so `isGone` is remembered
 * for the life of the page and only an announced create takes it back.
 */

export type DesktopEdit =
  | { kind: 'gone'; id: string }
  | { kind: 'closed'; id: string; at: string }
  | { kind: 'renamed'; id: string; name: string };

const GONE_MAX = 1024;
const gone = new Set<string>();
const listeners = new Set<(edit: DesktopEdit) => void>();

export function noteDesktopEdit(edit: DesktopEdit): void {
  if (edit.kind === 'gone') {
    gone.add(edit.id);
    if (gone.size > GONE_MAX) gone.delete(gone.values().next().value!);
  }
  for (const fn of listeners) fn(edit);
}

export function onDesktopEdit(fn: (edit: DesktopEdit) => void): () => void {
  listeners.add(fn);
  return () => { listeners.delete(fn); };
}

export const isGone = (id: string): boolean => gone.has(id);

/** Its owner announced it as made. */
export function desktopIsBack(id: string): void {
  gone.delete(id);
}

/** Test seam. */
export function resetGoneDesktops(): void {
  gone.clear();
}
