/**
 * The desktop context menu, as data.
 *
 * What the menu offers, in what order, what is disabled and what each item does are decisions,
 * and they used to be made inline in `DesktopSidebar.svelte`'s right-click handler, reading four
 * stores while it built the list. Here they are a function of plain facts plus the acts the menu
 * may perform, so they can be tested without a component tree and a later rail can render the
 * same menu from a different row.
 *
 * Pure: no store is read. The caller gathers the facts (see `remoteSessionManagerIdsOf`) and
 * supplies the acts, `confirm` included, so a test decides what the user answers.
 */
import type { SessionManagerState } from '$lib/types/session-models';

/** Structurally `ContextMenuItem` (ContextMenu.svelte), declared here so this module stays plain TS. */
export interface DesktopMenuItem {
  label: string;
  action: () => void;
  disabled?: boolean;
}

/** One desktop open in this window, as far as the menu needs to know it. */
export interface DesktopMenuDesktop {
  id: string;
  name: string;
  processCount: number;
}

export interface DesktopMenuFacts {
  /** The desktops open in this window, in their sidebar order. */
  desktops: readonly DesktopMenuDesktop[];
  /** The desktop the menu was opened on. */
  desktopId: string;
  /**
   * Some session manager is connected (`sessionManagerStore.getConnectedSessionManagerIds()`).
   * Despite the sidebar's name for it (`hasConnectedRemotes`) this counts a connected LOCAL
   * manager too; that is today's behaviour, kept as it is.
   */
  hasConnectedRemotes: boolean;
  /** The remote session managers this desktop's processes run on, without repeats. */
  remoteSessionManagerIds: readonly string[];
  /** The worst connection state across ALL of this desktop's processes' managers. */
  worstState?: SessionManagerState;
}

export interface DesktopMenuActs {
  confirm(message: string): boolean;
  rename(desktopId: string): void;
  create(name: string): void;
  close(desktopId: string): void;
  reorder(fromIndex: number, toIndex: number): void;
  attachSession(desktopId: string): void;
  disconnect(sessionManagerId: string): void;
}

/**
 * The remote session managers behind a desktop's processes, first-seen order, without repeats.
 * `isRemote` is `sessionManagerStore.isRemoteProcess`, passed in so this stays pure.
 */
export function remoteSessionManagerIdsOf<P extends { sessionManagerId?: string }>(
  processes: readonly P[],
  isRemote: (process: P) => boolean
): string[] {
  const ids = new Set<string>();
  for (const proc of processes) {
    if (proc.sessionManagerId && isRemote(proc)) ids.add(proc.sessionManagerId);
  }
  return [...ids];
}

/**
 * The menu for one desktop, or null when that desktop is not open here (the sidebar then opens
 * no menu at all).
 *
 * Six items are always present: Rename, Duplicate, Close, Close All Others, Move to Top, Move to
 * Bottom. "Attach Session" follows while any session manager is connected, and "Detach" while the
 * desktop runs on a remote host; Detach is disabled once that host is already disconnected or
 * failed.
 */
export function buildDesktopMenu(facts: DesktopMenuFacts, acts: DesktopMenuActs): DesktopMenuItem[] | null {
  const { desktops, desktopId } = facts;
  const idx = desktops.findIndex((d) => d.id === desktopId);
  if (idx < 0) return null;
  const desktop = desktops[idx];
  const items: DesktopMenuItem[] = [];

  items.push({ label: 'Rename', action: () => acts.rename(desktopId) });

  items.push({ label: 'Duplicate', action: () => acts.create(desktop.name + ' (copy)') });

  items.push({
    label: 'Close',
    disabled: desktops.length <= 1,
    action: () => {
      if (desktop.processCount > 0
        && !acts.confirm(`"${desktop.name}" has ${desktop.processCount} running process(es). Close anyway?`)) {
        return;
      }
      acts.close(desktopId);
    }
  });

  items.push({
    label: 'Close All Others',
    disabled: desktops.length <= 1,
    action: () => {
      const others = desktops.filter((d) => d.id !== desktopId);
      const othersWithProcesses = others.filter((d) => d.processCount > 0);
      if (othersWithProcesses.length > 0
        && !acts.confirm(`${othersWithProcesses.length} other desktop(s) have running processes. Close all others anyway?`)) {
        return;
      }
      for (const other of others) acts.close(other.id);
    }
  });

  items.push({ label: 'Move to Top', disabled: idx === 0, action: () => acts.reorder(idx, 0) });

  items.push({
    label: 'Move to Bottom',
    disabled: idx === desktops.length - 1,
    action: () => acts.reorder(idx, desktops.length - 1)
  });

  if (facts.hasConnectedRemotes) {
    items.push({ label: 'Attach Session', action: () => acts.attachSession(desktopId) });
  }

  if (facts.remoteSessionManagerIds.length > 0) {
    const alreadyDisconnected = facts.worstState === 'disconnected' || facts.worstState === 'failed';
    const ids = [...facts.remoteSessionManagerIds];
    items.push({
      label: 'Detach',
      disabled: alreadyDisconnected,
      action: () => {
        for (const id of ids) acts.disconnect(id);
      }
    });
  }

  return items;
}
