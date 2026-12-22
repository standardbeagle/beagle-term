/**
 * Which background work the dock draws right now. Running work, once it has stayed a moment; work that ended badly, until
 * the user has seen it (ended-leave.ts, the rule the docked terminals follow). Work that ended well goes at once. Nothing
 * here ends or forgets work: what is no longer drawn stays in its own store, listed in the dock's menu.
 */
import { untrack } from 'svelte';
import type { WorkEntry } from './work-items.svelte';
import { createEndedLeave } from './ended-leave';

/**
 * How long background work must have stayed before it is drawn. A terminal on its way between full screen and the CLI flow
 * is background work for a moment, and a dock that followed every such moment moved under the user's hand.
 */
export const WORK_SETTLE_MS = 2000;

export interface WorkSight {
  /** Drawn in a column now, not hidden or put away. */
  drawn: ReadonlySet<string>;
  /** The item whose output is open. */
  open: string | null;
  /** The user has this dock in front of them. */
  watched: boolean;
}

const SCOPE = 'background';

function createDockWork() {
  let settled = $state.raw<ReadonlySet<string>>(new Set());
  let seen = $state.raw<ReadonlySet<string>>(new Set());
  // Plain: nothing draws them.
  const waiting = new Map<string, ReturnType<typeof setTimeout>>();
  let failed: { id: string; type: 'pty'; state: 'exited'; exitCode?: number }[] = [];
  let sight: WorkSight = { drawn: new Set(), open: null, watched: false };

  const leave = createEndedLeave({
    desktops: () => [{ id: SCOPE, processes: failed.filter((f) => sight.drawn.has(f.id)) }],
    onScreen: (_, id) => sight.open === id,
    watched: () => sight.watched,
    dismiss: (_, id) => markSeen(id)
  });

  function markSeen(id: string): void {
    if (!seen.has(id)) seen = new Set([...seen, id]);
  }

  const isDrawn = (e: WorkEntry) => settled.has(e.item.id) && (e.item.running || (e.item.failed && !seen.has(e.item.id)));

  return {
    /** Run whenever the work changes: starts the clock of what is new, forgets what is gone. */
    note(entries: readonly WorkEntry[]): void {
      untrack(() => {
        const ids = new Set(entries.map((e) => e.item.id));
        for (const id of ids) {
          if (settled.has(id) || waiting.has(id)) continue;
          waiting.set(id, setTimeout(() => { waiting.delete(id); settled = new Set([...settled, id]); }, WORK_SETTLE_MS));
        }
        for (const [id, t] of [...waiting]) if (!ids.has(id)) { clearTimeout(t); waiting.delete(id); }
        if ([...settled].some((id) => !ids.has(id))) settled = new Set([...settled].filter((id) => ids.has(id)));
        if ([...seen].some((id) => !ids.has(id))) seen = new Set([...seen].filter((id) => ids.has(id)));
        failed = entries.filter((e) => e.item.failed && isDrawn(e)).map((e) => ({ id: e.item.id, type: 'pty', state: 'exited' }));
        leave.sync();
      });
    },
    /** Run whenever what is on screen, or who is looking, changes. */
    look(next: WorkSight): void {
      sight = next;
      leave.sync();
    },
    /** What the dock draws, from `entries`. */
    drawn: (entries: readonly WorkEntry[]): WorkEntry[] => entries.filter(isDrawn),
    /** What ended and is drawn no more, the latest first: the dock's menu lists it. */
    finished: (entries: readonly WorkEntry[]): WorkEntry[] => entries
      .filter((e) => !e.item.running && !isDrawn(e))
      .sort((a, b) => (b.item.endedAt ?? 0) - (a.item.endedAt ?? 0)),
    /** The user read its output: seen, however briefly. */
    markSeen,
    /** Test reset. */
    reset(): void {
      for (const t of waiting.values()) clearTimeout(t);
      waiting.clear();
      leave.stop();
      failed = [];
      sight = { drawn: new Set(), open: null, watched: false };
      settled = new Set();
      seen = new Set();
    }
  };
}

export const dockWork = createDockWork();
