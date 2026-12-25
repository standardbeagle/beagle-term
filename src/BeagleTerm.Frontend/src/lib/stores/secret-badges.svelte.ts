/**
 * Which secrets each terminal's process was started with (docs/design/secrets/SPEC.md §8.2) — names
 * only, as the daemon recorded them at spawn. The daemon says so on `process:spawned` and
 * `process:attached` (`secretNames`, and `secretsWithheld` for an agent), so a reattached or restored tile gets its key badge back
 * without anything being persisted here.
 *
 * Keyed by process id and held at module level, not in the component: a desktop switch destroys
 * the tile and the badge must survive it (no-dom-state).
 */
import { on } from '$lib/stores/messages';

interface Badge { names: readonly string[]; withheld: readonly string[] }

let byProcess = $state<Record<string, Badge>>({});
let subscribed = false;

const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((n): n is string => typeof n === 'string') : []);

function record(payload: unknown): void {
  if (!payload || typeof payload !== 'object') return;
  const p = payload as { processId?: unknown; secretNames?: unknown; secretsWithheld?: unknown };
  if (typeof p.processId !== 'string' || p.processId === '') return;
  const badge = { names: strings(p.secretNames), withheld: strings(p.secretsWithheld) };
  if (badge.names.length === 0 && badge.withheld.length === 0) {
    if (!(p.processId in byProcess)) return;
    const { [p.processId]: _, ...rest } = byProcess;
    byProcess = rest;
    return;
  }
  byProcess = { ...byProcess, [p.processId]: badge };
}

export const secretBadges = {
  /** The secret names a process started with; empty when none (or unknown). */
  namesFor(processId: string | null | undefined): readonly string[] {
    return (processId && byProcess[processId]?.names) || [];
  },

  /** The secrets it was started without because it was started as an agent; empty for any other program. */
  withheldFor(processId: string | null | undefined): readonly string[] {
    return (processId && byProcess[processId]?.withheld) || [];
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
