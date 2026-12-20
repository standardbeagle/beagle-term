/**
 * Connects the status-items store to the rest of the window (docs/features/status-items.md): which host a session
 * manager is on, which managers are connected, what Settings configured — and what a click on an item does, which the
 * daemon decided (`clickAction`) and the window carries out.
 */
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { statusCommands } from './status-commands.svelte';
import { statusItemsStore, type StatusItemsDeps } from './status-items.svelte';
import { launchArgv } from './launch';
import { managerConnectionKey } from '$lib/utils/connection';
import { hostLabelOf } from '$lib/utils/host-name';
import { openNode } from '$lib/utils/rail-open';
import type { HostedStatusItem } from '$lib/utils/status-items';

export const statusItemsDeps: StatusItemsDeps = {
  hostOf(sessionManagerId) {
    const sm = sessionManagerStore.getSessionManager(sessionManagerId);
    if (!sm) return null;
    const key = managerConnectionKey(sm);
    if (!key) return null;
    return { key, label: hostLabelOf(key, sm.hostLabel) };
  },
  connectedSessionManagers() {
    return [...sessionManagerStore.sessionManagers.values()].filter((m) => m.state === 'connected').map((m) => m.id);
  },
  // Nothing is configured until the stored list has answered: a reload must not tell a host "none" for a moment.
  configured: () => (statusCommands.loaded ? statusCommands.list : []),
};

/** Wires the store; returns the undo. Called once by the status bar. */
export function wireStatusItems(): () => void {
  statusItemsStore.setDeps(statusItemsDeps);
  let live = true;
  // The hosts already connected when the bar mounted, once Settings have answered.
  void statusCommands.whenLoaded().then(() => {
    if (!live) return;
    for (const sm of statusItemsDeps.connectedSessionManagers()) void statusItemsStore.refresh(sm);
    statusItemsStore.configureAll();
  });
  return () => {
    live = false;
  };
}

/** What a click on an item does, as its daemon decided. Resolves to a message for the user, or null. */
export async function clickStatusItem(item: HostedStatusItem): Promise<string | null> {
  switch (item.clickAction) {
    case 'rerun':
      await statusItemsStore.rerun(item);
      return null;
    case 'focus': {
      const pane = item.ownerProcessId ? desktopStore.locateDaemonProcessPane(item.ownerProcessId) : undefined;
      if (!pane) return 'The terminal that set this item is not on an open desktop';
      openNode({ to: 'process', desktopId: pane.desktopId, processId: pane.processId });
      return null;
    }
    case 'run': {
      if (!item.click) return null;
      const desktopId = desktopStore.activeDesktopId;
      if (!desktopId) return 'No desktop to open the terminal on';
      const sm = sessionManagerStore.getSessionManager(item.sessionManagerId);
      // On the item's host: a remote host's tile connects through the same connection the host is on.
      const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
        ? { kind: sm.connectionKind, uri: sm.connectionUri }
        : undefined;
      const run = await launchArgv(item.click, { sessionManagerId: item.sessionManagerId });
      if (!run.command) return null;
      desktopStore.createPtyProcess(desktopId, run.command, run.args, undefined, {
        name: item.key ?? item.click,
        byUser: true,
        ...(source ? { source } : {})
      });
      return null;
    }
  }
}
