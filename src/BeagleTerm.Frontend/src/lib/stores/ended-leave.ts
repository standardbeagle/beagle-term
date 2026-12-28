/**
 * Ended programs leave the desktop's lists by themselves: the dock and the rail show what runs, and nobody has to
 * dismiss what does not. One known to have ended well goes at once. One that failed, or whose exit code nobody reported,
 * stays, marked, until the user has seen it: its desktop in front of them, in a window they are using
 * (user-present.svelte.ts), for a few seconds. Away from the desk, it waits. The pane the user is looking at is left
 * alone: its header says how it ended and offers Resume, and it goes once it is no longer on screen.
 *
 * Only a proven exit leaves. A terminal lost with its session server is not one (its record is kept, with Restart), and
 * an agent's conversation stays in its own history whatever happens to its terminal.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { stoppedOnRequest } from '$lib/utils/run-outcome';

/** How long a failed one is in front of the user before it counts as seen. */
export const SEEN_MS = 8_000;

/** What the rule reads of a program: a desktop's process, or background work in the dock (dock-work.svelte.ts). */
export type EndedCandidate = Pick<DesktopProcess, 'id' | 'type' | 'state' | 'exitCode' | 'exitOutcome'>;

export interface EndedLeaveDeps {
  desktops(): ReadonlyArray<{ id: string; processes: readonly EndedCandidate[] }>;
  /** Drawn in the desktop's panes now (not docked, not behind another). */
  onScreen(desktopId: string, processId: string): boolean;
  /** The user has the desktop in front of them: it is the open tab, and somebody is at the window. */
  watched(desktopId: string): boolean;
  /** Removes an ended process from its desktop; it never ends anything (`desktopStore.dismissProcess`). */
  dismiss(desktopId: string, processId: string): void;
}

/** Whether the user should see that it ended: anything but a clean exit or an end somebody asked for. */
function worthSeeing(p: Pick<DesktopProcess, 'exitCode' | 'exitOutcome'>): boolean {
  return p.exitCode !== 0 && !stoppedOnRequest(p.exitOutcome);
}

export function createEndedLeave(deps: EndedLeaveDeps) {
  // Plain: nothing draws it, and a reactive map would wake the effect that calls `sync`.
  const timers = new Map<string, ReturnType<typeof setTimeout>>();

  function cancel(id: string): void {
    const t = timers.get(id);
    if (t !== undefined) clearTimeout(t);
    timers.delete(id);
  }

  return {
    /** Run whenever the desktops, the dock or what is in front changes. */
    sync(): void {
      const ended = new Set<string>();
      for (const d of deps.desktops()) {
        for (const p of d.processes) {
          if (p.type !== 'pty' || p.state !== 'exited' || deps.onScreen(d.id, p.id)) continue;
          // Not looked at yet: its time starts, or starts again, when it is.
          if (worthSeeing(p) && !deps.watched(d.id)) continue;
          ended.add(p.id);
          if (timers.has(p.id)) continue;
          // Never inside the caller's own pass over the desktops: the removal is a write to what it is reading.
          timers.set(p.id, setTimeout(() => {
            timers.delete(p.id);
            deps.dismiss(d.id, p.id);
          }, worthSeeing(p) ? SEEN_MS : 0));
        }
      }
      // Brought back on screen, restarted, already gone, or no longer watched: nothing is due any more.
      for (const id of [...timers.keys()]) if (!ended.has(id)) cancel(id);
    },
    stop(): void {
      for (const id of [...timers.keys()]) cancel(id);
    }
  };
}
