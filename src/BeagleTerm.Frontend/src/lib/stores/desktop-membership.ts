/**
 * Which desktop a process belongs to — whether that desktop is a tab or detached.
 *
 * Detaching keeps a desktop's work running by design (closing a tab is a detach, not a shutdown),
 * so anything that lands for one of its processes while it is detached still belongs to it: a PTY
 * spawn answered after the tab closed, an object that spawns a widget panel, output. Every lookup
 * used to search the TABS only (`desktops.find(d => d.processes.some(...))`), so each of those
 * found no owner and quietly did nothing — a spawn that landed then was never recorded, and a
 * reload spawned the terminal a second time.
 *
 * The tabs are the store's own state, read through the accessor; a detached desktop's processes
 * are remembered as they were when its tab went (`rememberDetached`), until it is reattached or
 * shut down. Nothing here survives a reload: after one, a detached desktop has nothing running in
 * this page that could ask.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

export interface ProcessOwner {
  desktopId: string;
  /** The desktop is not a tab: it is on the Detached list, still running. */
  detached: boolean;
  process: DesktopProcess;
}

export type DesktopMembership = ReturnType<typeof createDesktopMembership>;

export function createDesktopMembership(getTabs: () => readonly Desktop[]) {
  /** Detached desktop id → its processes as they were when its tab went. */
  const detached = new Map<string, DesktopProcess[]>();

  /** The first process matching `match`, tabs before detached desktops. */
  function find(match: (p: DesktopProcess) => boolean): ProcessOwner | undefined {
    for (const desktop of getTabs()) {
      const process = desktop.processes.find(match);
      if (process) return { desktopId: desktop.id, detached: false, process };
    }
    for (const [desktopId, processes] of detached) {
      const process = processes.find(match);
      if (process) return { desktopId, detached: true, process };
    }
    return undefined;
  }

  function ownerOf(processId: string): ProcessOwner | undefined {
    return find((p) => p.id === processId);
  }

  return {
    ownerOf,
    find,
    /** The desktop's tab is going; its processes stay its own. */
    rememberDetached(desktop: Desktop) {
      detached.set(desktop.id, [...desktop.processes]);
    },
    /** A detached desktop's process changed (a daemon linkage learned while it was detached). */
    updateDetached(desktopId: string, processId: string, updater: (p: DesktopProcess) => DesktopProcess) {
      const processes = detached.get(desktopId);
      if (!processes) return;
      detached.set(desktopId, processes.map((p) => (p.id === processId ? updater(p) : p)));
    },
    /** Reattached (a tab again) or shut down (gone). */
    forgetDetached(desktopId: string) {
      detached.delete(desktopId);
    },
    /** Process ids of a detached desktop this page remembers. */
    detachedProcessIds(desktopId: string): string[] {
      return (detached.get(desktopId) ?? []).map((p) => p.id);
    },
    reset() {
      detached.clear();
    }
  };
}
