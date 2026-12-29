/**
 * How the desktop's console (docs/features/cli.md) is said everywhere it is listed or headed: its one name, and which
 * of a surface's states its icon shows as a badge.
 */
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

export const CONSOLE_NAME = 'Console';

/** Nothing to say: the sign alone. */
const AT_REST: ReadonlySet<OrbState> = new Set(['shell', 'idle', 'done', 'pending']);
/** Drawn still: every kind of work is the one ring. */
const AT_WORK: ReadonlySet<OrbState> = new Set(['working', 'running', 'background']);

/** The badge on the console's icon, or null at rest. Connecting is said only when nothing worse is. */
export function consoleBadge(state: OrbState | null | undefined, connecting = false): OrbState | null {
  if (state && !AT_REST.has(state) && !AT_WORK.has(state)) return state;
  if (connecting) return 'pending';
  return state && AT_WORK.has(state) ? 'working' : null;
}
