/**
 * The context menu of one desktop process, as data.
 *
 * It was built inline in the process taskbar's right-click handler. The taskbar is gone — the
 * left rail lists a desktop's processes and the dock holds the ones put away — so the menu is a
 * function of plain facts plus the acts it may perform, and the rail row renders it.
 *
 * Pure: no store is read. The caller gathers the facts and supplies the acts.
 */
import type { DesktopMenuItem } from './desktop-menu';

export interface ProcessMenuFacts {
  type: string;
  /** The process is on the dock (`dockStore.isDocked`). */
  docked: boolean;
  /** It runs through a remote session manager (`sessionManagerStore.isRemoteProcess`). */
  remote: boolean;
  /** Its session manager is already down: Detach then has nothing to detach. */
  disconnected: boolean;
  /** Still connecting (`connectionStatus === 'Connecting...'`): Close abandons the connect. */
  connecting: boolean;
  /**
   * What clears it when it is already gone (process-clear.ts), if anything. A process that removes
   * itself this way gets no separate Close: closing a gone process IS clearing it.
   */
  clear?: { label: string; removesProcess: boolean };
  /**
   * Auto-continue after a restart, for this pane (auto-continue.ts): its current switch, or absent
   * when auto-continue is off altogether (then there is nothing to switch per pane).
   */
  autoContinue?: boolean;
}

export interface ProcessMenuActs {
  rename(): void;
  /** Docks it, or brings it back from the dock and to the front. */
  toggleDock(): void;
  detach(): void;
  clear(): void;
  close(): void;
  /** Flips this pane's auto-continue switch. */
  toggleAutoContinue?(): void;
}

/** The short form of a clear action's tooltip, for a menu line. */
function clearLabel(label: string): string {
  const cut = label.indexOf(' — ');
  return cut > 0 ? label.slice(0, cut) : label;
}

/**
 * Rename, Dock to right rail / Restore from dock, then Detach for a remote process (disabled once
 * its host is down), then the clear action when there is something gone, then Close — named for
 * what it does to an agent or to a connect still in flight. Close is always offered: a tab stuck
 * on "Connecting..." against a host that never answers must be stoppable from where it is shown.
 */
export function buildProcessMenu(facts: ProcessMenuFacts, acts: ProcessMenuActs): DesktopMenuItem[] {
  const items: DesktopMenuItem[] = [
    { label: 'Rename', action: acts.rename },
    { label: facts.docked ? 'Restore from dock' : 'Dock to right rail', action: acts.toggleDock }
  ];
  if (facts.remote) {
    items.push({ label: 'Detach', disabled: facts.disconnected, action: acts.detach });
  }
  if (facts.autoContinue !== undefined && acts.toggleAutoContinue) {
    items.push({
      label: facts.autoContinue ? 'Turn off auto-continue after restart' : 'Turn on auto-continue after restart',
      action: acts.toggleAutoContinue
    });
  }
  if (facts.clear && !facts.clear.removesProcess) {
    items.push({ label: clearLabel(facts.clear.label), action: acts.clear });
  }
  if (facts.clear?.removesProcess) {
    items.push({ label: 'Close', action: acts.clear });
  } else {
    items.push({
      label: facts.type === 'agent' ? 'Close (ends the agent)'
        : facts.connecting ? 'Cancel connection and close' : 'Close',
      action: acts.close
    });
  }
  return items;
}
