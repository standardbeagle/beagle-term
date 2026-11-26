/**
 * Which secrets each terminal's process was started with (docs/design/secrets/SPEC.md §8.2) — names
 * only, as the daemon recorded them at spawn. The daemon says so on `process:spawned` and
 * `process:attached` (`secretNames`), so a reattached or restored tile gets its key badge back
 * without anything being persisted here.
 *
 * Keyed by process id and held at module level, not in the component: a desktop switch destroys
 * the tile and the badge must survive it (no-dom-state).
 */
import { on } from '$lib/stores/messages';

let byProcess = $state<Record<string, readonly string[]>>({});
let subscribed = false;

function names(payload: unknown): { processId: string; names: string[] } | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as { processId?: unknown; secretNames?: unknown };
  if (typeof p.processId !== 'string' || p.processId === '') return null;
  const list = Array.isArray(p.secretNames) ? p.secretNames.filter((n): n is string => typeof n === 'string') : [];
  return { processId: p.processId, names: list };
}

function record(payload: unknown): void {
  const r = names(payload);
  if (!r) return;
  if (r.names.length === 0) {
    if (!(r.processId in byProcess)) return;
    const { [r.processId]: _, ...rest } = byProcess;
    byProcess = rest;
    return;
  }
  byProcess = { ...byProcess, [r.processId]: r.names };
}

export const secretBadges = {
  /** The secret names a process started with; empty when none (or unknown). */
  namesFor(processId: string | null | undefined): readonly string[] {
    return (processId && byProcess[processId]) || [];
  },

  /** Records a spawn/attach payload. Exposed for tests. */
  record,

  /** Starts listening, once for the page's lifetime; every terminal calls it. */
  ensureSubscribed(): void {
    if (subscribed) return;
    subscribed = true;
    // A plain $state write outside any effect: readers re-render on their next flush. Spawn and
    // attach are each followed by output that flushes anyway, so no flushSync is forced here.
    on<unknown>('process:spawned', record);
    on<unknown>('process:attached', record);
  },

  reset(): void {
    byProcess = {};
  }
};
