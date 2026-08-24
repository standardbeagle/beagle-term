/**
 * The set of xterm instances currently on screen.
 *
 * Two independent preferences now have to reach a live terminal — colours (theme) and fonts
 * (typography) — and they must reach exactly the same terminals. Keeping a Set in each store
 * would be two registries that drift the moment one call site forgets one of them, with the
 * symptom being a terminal that re-themes but keeps the old font, or vice versa. One registry,
 * one registration, both appliers.
 *
 * Deliberately not a Svelte store: it holds imperative handles to third-party objects, nothing
 * renders from it, and making it reactive would invite components to read it.
 */
import type { Terminal } from '@xterm/xterm';

const terminals = new Set<Terminal>();
const listeners = new Set<(term: Terminal) => void>();

/**
 * Register a terminal and apply the current settings to it immediately.
 *
 * `onRegister` listeners are how a store says "and here is my part of the setup" without this
 * module knowing what colours or fonts are. Returns an unregister function; callers must call it
 * on dispose or a disposed terminal is kept alive by this Set forever.
 */
export function registerLiveTerminal(term: Terminal): () => void {
  terminals.add(term);
  for (const fn of listeners) fn(term);
  return () => {
    terminals.delete(term);
  };
}

/** Apply something to every live terminal — used when a preference changes. */
export function forEachLiveTerminal(fn: (term: Terminal) => void): void {
  for (const term of terminals) fn(term);
}

/**
 * Register a setup function run against every terminal as it appears, so a store does not have
 * to be consulted at construction time by the code that builds terminals.
 */
export function onTerminalRegistered(fn: (term: Terminal) => void): () => void {
  listeners.add(fn);
  return () => {
    listeners.delete(fn);
  };
}

/** Test seam: forget every registration. */
export function resetLiveTerminals(): void {
  terminals.clear();
  listeners.clear();
}
