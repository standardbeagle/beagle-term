/**
 * Where each terminal and shell works, as its daemon read it from where it IS: the project and the branch its checkout
 * is on, else a short folder label. Keyed by the id a row reads by — a daemon process id, or a PowerShell tab's own
 * process id (its session's `place` on `sm:complete` / `sm:connected`).
 *
 * A module of its own, with no subscription at import: the stores that note a shell's place (execution-actions,
 * process-session) are imported by tests that mock the message bus, and importing the activity store from them ran its
 * subscriptions before those mocks existed.
 */
import { SvelteMap } from 'svelte/reactivity';
import type { PlaceDelivery } from '$lib/types/session-models';

/** Where a terminal works: its project (key, name, branch), else a folder label. */
export interface TerminalPlace {
  project: { key: string; name: string; branch: string | null } | null;
  folder: string | null;
}

const places = new SvelteMap<string, TerminalPlace>();

/**
 * Records what a delivery says. One that carries `folder` (a listing row, a push from a daemon that sends places, a
 * shell's `place`) says everything; one without it (an older daemon's push) names the project alone and keeps a branch
 * it did not mention.
 *
 * A listing row says everything even without `folder` (`listed`): the wire omits nulls, so "in no project, no folder"
 * is a row with neither key, and a rail row reserving the line for its place must learn there is none, not wait on.
 * A complete delivery is also the whole truth about the branch: one it does not name is gone.
 */
function note(id: string, delivery: PlaceDelivery, listed = false): void {
  const complete = listed || 'folder' in delivery;
  const raw = delivery.project;
  const name = typeof raw?.name === 'string' ? raw.name.trim() : '';
  const was = places.get(id);
  if (!name && !complete) return;   // a push with no project says nothing new about where it is
  const key = typeof raw?.key === 'string' ? raw.key : '';
  const branch = raw && 'branch' in raw ? (typeof raw.branch === 'string' && raw.branch ? raw.branch : null)
    : !complete && was?.project && was.project.key === key ? was.project.branch : null;
  const folder = typeof delivery.folder === 'string' && delivery.folder ? delivery.folder : complete ? null : was?.folder ?? null;
  const next: TerminalPlace = { project: name ? { key, name, branch } : null, folder: name ? null : folder };
  if (was && was.project?.key === next.project?.key && was.project?.name === next.project?.name
    && was.project?.branch === next.project?.branch && was.folder === next.folder) return;
  places.set(id, next);
}

export const terminalPlaces = {
  /** What an activity push or listing row says about where `id` is; `listed` for a listing row. */
  note(id: string, delivery: PlaceDelivery, listed = false): void {
    note(id, delivery, listed);
  },
  /**
   * A PowerShell tab's place, from its session's `sm:complete` / connect reply (`place`), under the tab's process id —
   * the id its row reads by. A shell is no daemon process, so no activity push or listing ever names it. Absent (an
   * older daemon) leaves what is held.
   */
  noteShell(processId: string | undefined | null, place: PlaceDelivery | null | undefined): void {
    if (!processId || !place || typeof place !== 'object') return;
    note(processId, { project: place.project ?? null, folder: place.folder ?? null });
  },
  /** Where `id` works, or undefined. Reactive. */
  of(id: string | undefined | null): TerminalPlace | undefined {
    return id ? places.get(id) : undefined;
  },
  forget(id: string): void {
    places.delete(id);
  },
  clear(): void {
    places.clear();
  }
};
