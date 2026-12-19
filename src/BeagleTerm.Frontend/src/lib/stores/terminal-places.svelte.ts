/**
 * Where each terminal and shell works, as its daemon read it from where it IS: the project and the branch its checkout
 * is on, else a short folder label — and, for a terminal, the directory itself and which fact said it (`cwdSource`:
 * the running program's own place first, the shell's report only while the shell is in front, a far host's report
 * behind ssh, else unknown; `PlaceObserver` on the daemon decides the order, never the page). Keyed by the id a row
 * reads by — a daemon process id, or a PowerShell tab's own process id (its session's `place` on `sm:complete` /
 * `sm:connected`).
 *
 * A module of its own, with no subscription at import: the stores that note a shell's place (execution-actions,
 * process-session) are imported by tests that mock the message bus, and importing the activity store from them ran its
 * subscriptions before those mocks existed.
 */
import { SvelteMap } from 'svelte/reactivity';
import type { PlaceDelivery } from '$lib/types/session-models';

/** The words the daemon says a directory came from (`cwdSource`). */
export type CwdSource = 'agent' | 'foreground' | 'osc7' | 'remote' | 'process' | 'start' | 'unknown' | 'pending';

const SOURCES: ReadonlySet<string> = new Set(['agent', 'foreground', 'osc7', 'remote', 'process', 'start', 'unknown', 'pending']);

/** The directory half of a terminal's place. `cwd` is null while it is unknown (behind ssh, not yet reported). */
export interface PlaceDirectory {
  cwd: string | null;
  source: CwdSource;
  /** A `remote` report's host, as the far shell named it. */
  host: string | null;
  /** When it was observed, by this page's clock (the daemon's age subtracted from receipt). */
  observedAt: number;
  startedIn: string | null;
}

/** Where a terminal works: its project (key, name, branch), else a folder label, and its directory when known. */
export interface TerminalPlace {
  project: { key: string; name: string; branch: string | null } | null;
  folder: string | null;
  dir?: PlaceDirectory;
  /**
   * The project the Projects tree files the terminal under (Decision 1, Stability): a NEW project must hold for
   * `PROJECT_HOLD_MS` before the row moves, so a build that cd's through ten folders does not make rows jump.
   * Undefined means `project`.
   */
  filed?: { key: string; name: string; branch: string | null } | null;
  /** Its place has moved to another project that has not held long enough yet: the row says `→ project`. */
  moving?: boolean;
}

/** How long a terminal's new project must hold before the Projects tree moves its row. */
export const PROJECT_HOLD_MS = 5000;
const holds = new Map<string, ReturnType<typeof setTimeout>>();

function cancelHold(id: string): void {
  const t = holds.get(id);
  if (t !== undefined) clearTimeout(t);
  holds.delete(id);
}

/**
 * The filing half of a new place: the tree keeps the project it filed the terminal under while a different one holds,
 * then moves it. Cancelled when the place becomes unknown or leaves every project.
 */
function withFiling(id: string, was: TerminalPlace | undefined, next: TerminalPlace): TerminalPlace {
  const filedBefore = was ? (was.filed !== undefined ? was.filed : was.project) : undefined;
  const unknown = next.dir?.source === 'unknown' || next.dir?.source === 'pending';
  if (!next.project || unknown || !filedBefore || filedBefore.key === next.project.key) {
    cancelHold(id);
    return next;
  }
  if (!holds.has(id) || was?.project?.key !== next.project.key) {
    cancelHold(id);
    const key = next.project.key;
    holds.set(id, setTimeout(() => {
      holds.delete(id);
      const now = places.get(id);
      if (now?.project?.key === key) places.set(id, { ...now, filed: undefined, moving: false });
    }, PROJECT_HOLD_MS));
  }
  return { ...next, filed: filedBefore, moving: true };
}

const places = new SvelteMap<string, TerminalPlace>();
/** The last directory of a terminal that has gone: what an ended tile says it was `last in`. Bounded. */
const lastDirs = new SvelteMap<string, PlaceDirectory>();
const MAX_LAST = 500;

function dirOf(delivery: PlaceDelivery, was: PlaceDirectory | undefined, now: number): PlaceDirectory | undefined {
  const source = typeof delivery.cwdSource === 'string' && SOURCES.has(delivery.cwdSource) ? delivery.cwdSource as CwdSource : null;
  if (!source) return was;   // an older daemon, or a shell's place: no directory facts
  const cwd = typeof delivery.cwd === 'string' && delivery.cwd ? delivery.cwd : null;
  const host = typeof delivery.cwdHost === 'string' && delivery.cwdHost ? delivery.cwdHost : null;
  const startedIn = typeof delivery.startedIn === 'string' && delivery.startedIn ? delivery.startedIn : null;
  const ago = typeof delivery.cwdObservedAgoMs === 'number' && delivery.cwdObservedAgoMs >= 0 ? delivery.cwdObservedAgoMs : 0;
  // The same fact re-sent keeps when it was first seen, so "12 s ago" does not reset on every push.
  if (was && was.cwd === cwd && was.source === source && was.host === host && was.startedIn === startedIn) return was;
  return { cwd, source, host, observedAt: now - ago, startedIn };
}

/**
 * Records what a delivery says. One that carries `folder` (a listing row, a push from a daemon that sends places, a
 * shell's `place`) says everything; one without it (an older daemon's push) names the project alone and keeps a branch
 * it did not mention.
 *
 * A listing row says everything even without `folder` (`listed`): the wire omits nulls, so "in no project, no folder"
 * is a row with neither key, and a rail row reserving the line for its place must learn there is none, not wait on.
 * A complete delivery is also the whole truth about the branch: one it does not name is gone.
 */
function note(id: string, delivery: PlaceDelivery, listed = false, now = Date.now()): void {
  const complete = listed || 'folder' in delivery;
  const raw = delivery.project;
  const name = typeof raw?.name === 'string' ? raw.name.trim() : '';
  const was = places.get(id);
  const dir = dirOf(delivery, was?.dir, now);
  if (!name && !complete && dir === was?.dir) return;   // a push with no project says nothing new about where it is
  const key = typeof raw?.key === 'string' ? raw.key : '';
  const branch = raw && 'branch' in raw ? (typeof raw.branch === 'string' && raw.branch ? raw.branch : null)
    : !complete && was?.project && was.project.key === key ? was.project.branch : null;
  const folder = typeof delivery.folder === 'string' && delivery.folder ? delivery.folder : complete ? null : was?.folder ?? null;
  const keepsProject = !name && !complete && was;
  const next: TerminalPlace = keepsProject
    ? { project: was.project, folder: was.folder, ...(dir ? { dir } : {}) }
    : { project: name ? { key, name, branch } : null, folder: name ? null : folder, ...(dir ? { dir } : {}) };
  if (was && was.project?.key === next.project?.key && was.project?.name === next.project?.name
    && was.project?.branch === next.project?.branch && was.folder === next.folder && was.dir === next.dir) return;
  places.set(id, withFiling(id, was, next));
}

export const terminalPlaces = {
  /** What an activity push or listing row says about where `id` is; `listed` for a listing row. */
  note(id: string, delivery: PlaceDelivery, listed = false, now = Date.now()): void {
    note(id, delivery, listed, now);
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
  /** The last directory `id` was seen in after it went (`forget`), or undefined. Reactive. */
  lastOf(id: string | undefined | null): PlaceDirectory | undefined {
    return id ? lastDirs.get(id) : undefined;
  },
  forget(id: string): void {
    const dir = places.get(id)?.dir;
    if (dir?.cwd) {
      lastDirs.set(id, dir);
      if (lastDirs.size > MAX_LAST) {
        const oldest = lastDirs.keys().next().value;
        if (oldest !== undefined) lastDirs.delete(oldest);
      }
    }
    cancelHold(id);
    places.delete(id);
  },
  clear(): void {
    for (const id of [...holds.keys()]) cancelHold(id);
    places.clear();
    lastDirs.clear();
  }
};
