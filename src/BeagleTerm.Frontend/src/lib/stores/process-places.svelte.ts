/**
 * Records where each process was last seen working (`utils/process-place.ts`) on its layout row,
 * so the Projects lens can keep a terminal under its project while its host cannot be reached.
 *
 * What is recorded is what the page is told live, never a guess:
 * - a shell (any process bound to a session manager): the manager's cwd and the repository the
 *   daemon delivered with it (`sm:connected`, `sm:complete`);
 * - a desktop-level PTY tile: where it was spawned and the repository the daemon read there
 *   (`startCwd` / `startRepo`, from `process:spawned`).
 *
 * A process with nothing live (its host is down, its manager not yet connected) is left with the
 * place it had: absence of news is not news.
 */
import { untrack } from 'svelte';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { nextPlace, placeOf, samePlace, type ProcessPlace } from '$lib/utils/process-place';
import type { DesktopProcess } from '$lib/types/desktop';

/** What the page knows live about where `p` is, or undefined when it knows nothing now. */
export function livePlaceOf(
  p: DesktopProcess,
  managerOf: (id: string) => { cwd?: string; repo?: DesktopProcess['startRepo']; state?: string } | undefined
): ProcessPlace | undefined {
  // An agent's place is its launch directory and a browser panel has none: neither is a shell's.
  if (p.type !== 'pty' && p.type !== 'powershell') return undefined;
  if (p.type === 'pty' && (p.startCwd || p.startRepo)) return placeOf(p.startCwd, p.startRepo);
  const sm = p.sessionManagerId ? managerOf(p.sessionManagerId) : undefined;
  // A repository without a directory still says which project the shell is in.
  if (!sm || (!sm.cwd && !sm.repo)) return undefined;
  return placeOf(sm.cwd, sm.repo);
}

/** The places to record now: every process whose live place differs from the one it holds. */
export function placesToRecord(
  processes: Iterable<DesktopProcess>,
  managerOf: Parameters<typeof livePlaceOf>[1]
): Array<[processId: string, place: ProcessPlace]> {
  const out: Array<[string, ProcessPlace]> = [];
  for (const p of processes) {
    const place = nextPlace(p.lastPlace, livePlaceOf(p, managerOf));
    if (place && !samePlace(place, p.lastPlace)) out.push([p.id, place]);
  }
  return out;
}

/** Starts the recorder for the page's lifetime. Returns the teardown. */
export function startProcessPlaces(): () => void {
  return $effect.root(() => {
    $effect(() => {
      const changes = placesToRecord(
        desktopStore.desktops.flatMap((d) => d.processes),
        (id) => sessionManagerStore.getSessionManager(id)
      );
      if (changes.length === 0) return;
      untrack(() => {
        for (const [processId, place] of changes) desktopStore.rememberPlace(processId, place);
      });
    });
  });
}
