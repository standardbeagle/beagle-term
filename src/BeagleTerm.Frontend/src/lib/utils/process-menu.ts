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
  /** The desktop's console: it is called that everywhere, so there is no Rename. */
  console?: boolean;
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
}

export interface ProcessMenuActs {
  rename(): void;
  /** Opens the place card (Decision 2: the same card as the tile's `⋯ → Location…`); offered when given. */
  location?(): void;
  /** Docks it, or brings it back from the dock and to the front. */
  toggleDock(): void;
  detach(): void;
  clear(): void;
  close(): void;
}

/** The short form of a clear action's tooltip, for a menu line. */
function clearLabel(label: string): string {
  const cut = label.indexOf(' — ');
  return cut > 0 ? label.slice(0, cut) : label;
}

/**
 * Rename (not for the console), Dock to right rail / Restore from dock, then Detach for a remote process (disabled once
 * its host is down), then the clear action when there is something gone, then Close — named for
 * what it does to an agent or to a connect still in flight. Close is always offered: a tab stuck
 * on "Connecting..." against a host that never answers must be stoppable from where it is shown.
 */
export function buildProcessMenu(facts: ProcessMenuFacts, acts: ProcessMenuActs): DesktopMenuItem[] {
  const items: DesktopMenuItem[] = [
    ...(facts.console ? [] : [{ label: 'Rename', action: acts.rename }]),
    ...(acts.location ? [{ label: 'Location…', action: acts.location }] : []),
    { label: facts.docked ? 'Restore from dock' : 'Dock to right rail', action: acts.toggleDock }
  ];
  if (facts.remote) {
    items.push({ label: 'Detach', disabled: facts.disconnected, action: acts.detach });
  }
  if (facts.clear && !facts.clear.removesProcess) {
    items.push({ label: clearLabel(facts.clear.label), action: acts.clear });
  }
  items.push(closeItem(facts, acts));
  return items;
}

/** The facts {@link closeItem} reads: what kind of process, whether it is connecting, and its clear. */
export type CloseFacts = Pick<ProcessMenuFacts, 'type' | 'connecting' | 'clear'>;

/**
 * The one Close of a desktop process — its label and which act it performs — for every place that
 * offers it: the rail's menu, a tile's × and its ⋯ menu. A process that is already gone is closed
 * by clearing it (never a kill); anything else by `close`, named for what it does to an agent or to
 * a connect still in flight.
 */
export function closeItem(facts: CloseFacts, acts: Pick<ProcessMenuActs, 'clear' | 'close'>): DesktopMenuItem {
  if (facts.clear?.removesProcess) return { label: 'Close', action: acts.clear };
  return {
    label: facts.type === 'agent' ? 'Close (ends the agent)'
      : facts.connecting ? 'Cancel connection and close' : 'Close',
    action: acts.close
  };
}
