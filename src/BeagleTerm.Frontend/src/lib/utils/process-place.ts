/**
 * Where a process was last seen working: its directory and the repository its host's daemon said
 * that directory is in. Recorded on the process's layout row (`desktop:updateProcess {place}`,
 * `desktop_processes.place_json`) so a terminal whose host cannot be reached right now — a machine
 * that is off, a VPN that dropped, a page reloaded while it was down — still says which project it
 * is in. Without it the Projects lens read a shell's place only from its LIVE session manager and a
 * tile's repository only from the page that spawned it, so every terminal on an unreachable host
 * fell to "Unknown repository" / "unknown folder".
 *
 * Pure: what a place is, how it travels, and when two are the same. `process-places.svelte.ts`
 * records them; `projects.svelte.ts` reads them when nothing live says otherwise.
 */
import type { RepoIdentity } from '$lib/types';

export interface ProcessPlace {
  cwd?: string;
  /** The repository `cwd` is in, as the daemon read it. Only `repo` and `none` are kept. */
  repo?: RepoIdentity;
}

/** The longest string a place field is kept at (the daemon caps the whole record at 4096). */
const MAX_FIELD = 1024;

function str(v: unknown): string | undefined {
  return typeof v === 'string' && v !== '' && v.length <= MAX_FIELD ? v : undefined;
}

/**
 * The part of a repository identity worth keeping. A failed read (`error`) is not a place: it says
 * nothing about where the terminal is, and kept it would overwrite one that did.
 */
function keptRepo(raw: unknown): RepoIdentity | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  if (r.state === 'none') return { state: 'none' };
  if (r.state !== 'repo') return undefined;
  const repo: RepoIdentity = { state: 'repo' };
  for (const k of ['root', 'mainRoot', 'branch', 'originUrl', 'projectKey'] as const) {
    const v = str(r[k]);
    if (v) repo[k] = v;
  }
  if (r.isLinkedWorktree === true) repo.isLinkedWorktree = true;
  if (r.detached === true) repo.detached = true;
  return repo.root || repo.mainRoot ? repo : undefined;
}

/** A place made from what the page knows live, or undefined when it knows nothing worth keeping. */
export function placeOf(cwd: string | null | undefined, repo: RepoIdentity | null | undefined): ProcessPlace | undefined {
  const c = str(cwd);
  const r = keptRepo(repo);
  if (!c && !r) return undefined;
  return { ...(c ? { cwd: c } : {}), ...(r ? { repo: r } : {}) };
}

/** A row's `place` (the JSON the layout stores, or an already-parsed object), made safe to hold. */
export function parsePlace(raw: unknown): ProcessPlace | undefined {
  let value = raw;
  if (typeof raw === 'string') {
    try {
      value = JSON.parse(raw);
    } catch {
      return undefined;
    }
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) return undefined;
  const v = value as Record<string, unknown>;
  return placeOf(v.cwd as string | undefined, v.repo as RepoIdentity | undefined);
}

/** The JSON a place is stored as. Keys in a fixed order, so two equal places serialise alike. */
export function placeJson(place: ProcessPlace): string {
  const r = place.repo;
  return JSON.stringify({
    ...(place.cwd ? { cwd: place.cwd } : {}),
    ...(r
      ? {
          repo: {
            state: r.state,
            ...(r.root ? { root: r.root } : {}),
            ...(r.mainRoot ? { mainRoot: r.mainRoot } : {}),
            ...(r.branch ? { branch: r.branch } : {}),
            ...(r.originUrl ? { originUrl: r.originUrl } : {}),
            ...(r.projectKey ? { projectKey: r.projectKey } : {}),
            ...(r.isLinkedWorktree ? { isLinkedWorktree: true } : {}),
            ...(r.detached ? { detached: true } : {})
          }
        }
      : {})
  });
}

export function samePlace(a: ProcessPlace | undefined, b: ProcessPlace | undefined): boolean {
  if (!a || !b) return a === b;
  return placeJson(a) === placeJson(b);
}

/**
 * Merges what is known now into the last place: a directory reported without a repository (an
 * older daemon, a read still in flight) keeps the repository recorded for the SAME directory, and
 * drops it for another one — a repository describes the directory it was read for, never the next.
 */
export function nextPlace(last: ProcessPlace | undefined, now: ProcessPlace | undefined): ProcessPlace | undefined {
  if (!now) return undefined;
  if (now.repo || !last?.repo || now.cwd !== last.cwd) return now;
  return { ...now, repo: last.repo };
}
