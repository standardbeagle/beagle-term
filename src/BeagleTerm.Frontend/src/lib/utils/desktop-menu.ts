/**
 * The desktop context menu, as data.
 *
 * What the menu offers, in what order, what is disabled and what each item does are decisions,
 * and they used to be made inline in `DesktopSidebar.svelte`'s right-click handler, reading four
 * stores while it built the list. Here they are a function of plain facts plus the acts the menu
 * may perform, so they can be tested without a component tree and a later rail can render the
 * same menu from a different row.
 *
 * Pure: no store is read. The caller gathers the facts (the desktop's hosts are
 * `railGraph().hostsOf`) and supplies the acts, `confirm` included, so a test decides what the user answers.
 */
import type { ConnectionStateName } from '$lib/stores/connection.svelte';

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
  /** The remote hosts this desktop's processes run on, first-seen order. */
  hosts: readonly DesktopMenuHost[];
  /**
   * The machines this desktop's terminals run on, as home choices (Decision 3: the home is the user's to change, and
   * only theirs). `key` is the daemon's stored form (`utils/desktop-home.ts`); `current` marks the home now.
   */
  homeChoices?: readonly { key: string; label: string; current: boolean }[];
}

export interface DesktopMenuHost {
  /** The connection key. */
  key: string;
  label: string;
  /** Undefined when nothing has reported on the host. */
  state?: ConnectionStateName;
}

export interface DesktopMenuActs {
  confirm(message: string): boolean;
  rename(desktopId: string): void;
  create(name: string): void;
  close(desktopId: string): void;
  reorder(fromIndex: number, toIndex: number): void;
  attachSession(desktopId: string): void;
  /**
   * Shuts the desktop down — ends its work and forgets it — asking first
   * (`confirmShutdownDesktop`). Offered beside Close so ending a tab is one act, not a close
   * followed by a shutdown from the Detached list.
   */
  shutdown?(desktopId: string): void;
  /** Makes `homeHostKey` the desktop's home machine (`desktop:setHomeHost`). */
  setHomeHost?(desktopId: string, homeHostKey: string): void;
  /** Disconnects the host (`connection:detach`); it asks the user first. */
  disconnectHost(connectionKey: string, label: string): void;
  /**
   * Starts another process on this desktop (the connection picker). Offered first when given: it
   * is what the process taskbar's "+" did, and the rail is where processes are managed now.
   */
  newProcess?(desktopId: string): void;
}

/**
 * The menu for one desktop, or null when that desktop is not open here (the sidebar then opens
 * no menu at all).
 *
 * Six items are always present: Rename, Duplicate, Close, Close All Others, Move to Top, Move to
 * Bottom. "Attach Session" follows while any session manager is connected, then one
 * "Disconnect <host>…" per remote host the desktop runs on (spec v11 §4.2), disabled while that
 * host is already down. Disconnect is the host's act, not the desktop's: it leaves every desktop
 * on the host, and the host's sessions keep running there.
 */
/**
 * What closing a desktop with work on it asks. Closing DETACHES (it keeps running, listed under
 * Detached); "Close anyway?" read as ending the work, and a user who meant to end an agent closed
 * the desktop and left it running. Shut Down is the act that ends it, and the question says so.
 */
export function closeDesktopQuestion(name: string, running: number): string {
  return `"${name}" has ${running} running process(es). Closing detaches it: they keep running, listed under Detached `
    + `(use Shut Down to end them). Close anyway?`;
}

export function buildDesktopMenu(facts: DesktopMenuFacts, acts: DesktopMenuActs): DesktopMenuItem[] | null {
  const { desktops, desktopId } = facts;
  const idx = desktops.findIndex((d) => d.id === desktopId);
  if (idx < 0) return null;
  const desktop = desktops[idx];
  const items: DesktopMenuItem[] = [];

  if (acts.newProcess) {
    const start = acts.newProcess;
    items.push({ label: 'New Process…', action: () => start(desktopId) });
  }

  items.push({ label: 'Rename', action: () => acts.rename(desktopId) });

  items.push({ label: 'Duplicate', action: () => acts.create(desktop.name + ' (copy)') });

  items.push({
    label: 'Close',
    disabled: desktops.length <= 1,
    action: () => {
      if (desktop.processCount > 0
        && !acts.confirm(closeDesktopQuestion(desktop.name, desktop.processCount))) {
        return;
      }
      acts.close(desktopId);
    }
  });

  if (acts.shutdown) {
    const shutdown = acts.shutdown;
    items.push({ label: 'Shut Down…', action: () => shutdown(desktopId) });
  }

  items.push({
    label: 'Close All Others',
    disabled: desktops.length <= 1,
    action: () => {
      const others = desktops.filter((d) => d.id !== desktopId);
      const othersWithProcesses = others.filter((d) => d.processCount > 0);
      if (othersWithProcesses.length > 0
        && !acts.confirm(`${othersWithProcesses.length} other desktop(s) have running processes. Closing detaches them: they keep running, listed under Detached. Close all others anyway?`)) {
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

  // Home machine (Decision 3): offered only when there is a choice — a terminal on a machine that is not the home.
  const choices = facts.homeChoices ?? [];
  if (acts.setHomeHost && choices.some((c) => !c.current)) {
    const set = acts.setHomeHost;
    for (const c of choices) {
      if (c.current) continue;
      items.push({ label: `Home machine: ${c.label}`, action: () => set(desktopId, c.key) });
    }
  }

  for (const host of facts.hosts) {
    items.push({
      label: `Disconnect ${host.label}…`,
      disabled: host.state === 'disconnected' || host.state === 'failed',
      action: () => acts.disconnectHost(host.key, host.label)
    });
  }

  return items;
}
