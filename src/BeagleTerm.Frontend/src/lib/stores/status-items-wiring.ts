/**
 * Connects the status-items store to the rest of the window (docs/features/status-items.md): which host a session
 * manager is on, which managers are connected, what Settings configured — and what a click on an item does, which the
 * daemon decided (`clickAction`) and the window carries out.
 */
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { statusCommands } from './status-commands.svelte';
import { statusItemsStore, type StatusItemsDeps } from './status-items.svelte';
import { launchArgv, type LaunchArgv } from './launch';
import { settingsDialog } from './settings-dialog.svelte';
import { hostLinks, hostKeyOfRoute } from './host-links.svelte';
import { connectionKindFromString } from '$lib/utils/connection';
import { hostLabelOf } from '$lib/utils/host-name';
import { openNode } from '$lib/utils/rail-open';
import { planView } from './plan-view.svelte';
import type { HostedStatusItem } from '$lib/utils/status-items';

export const statusItemsDeps: StatusItemsDeps = {
  hostOf(sessionManagerId) {
    const key = hostKeyOfRoute(sessionManagerId);
    if (!key) return null;
    return { key, label: hostLabelOf(key, hostLinks.get(key)?.hostLabel ?? sessionManagerStore.getSessionManager(sessionManagerId)?.hostLabel) };
  },
  connectedHosts: () => hostLinks.all.map((l) => l.sessionManagerId),
  // Not known until the stored list has answered: a reload must not tell a host "none" for a moment.
  configured: () => (statusCommands.loaded ? statusCommands.list : null),
};

/** Wires the store; returns the undo. Called once by the status bar. */
export function wireStatusItems(): () => void {
  statusItemsStore.setDeps(statusItemsDeps);
  let live = true;
  // The hosts already connected when the bar mounted: what they show now, and what Settings say once these answered.
  for (const sm of statusItemsDeps.connectedHosts()) void statusItemsStore.refresh(sm);
  void statusCommands.whenLoaded().then(() => {
    if (live) statusItemsStore.configureAll();
  });
  return () => {
    live = false;
  };
}

/**
 * What a status item's line runs on its host. The item names a host, not a session: any session there reads the line, so
 * one that has ended is passed over (a replaced server's is still listed here). With none left, its words are the command.
 */
async function launchOnHost(line: string, hostKey: string): Promise<LaunchArgv> {
  for (const sessionManagerId of hostLinks.managerIdsOn(hostKey)) {
    const run = await launchArgv(line, { sessionManagerId });
    if (!('error' in run)) return run;
  }
  const words = await launchArgv(line);
  return 'error' in words ? { command: undefined, args: [] } : words;
}

/** What a click on an item does, as its daemon decided. Resolves to a message for the user, or null. */
export async function clickStatusItem(item: HostedStatusItem): Promise<string | null> {
  switch (item.clickAction) {
    case 'rerun':
      await statusItemsStore.rerun(item);
      return null;
    case 'addons':
      settingsDialog.open({ category: 'addons', item: `program:${item.key ?? ''}`.toLowerCase() });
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
      // On the item's host: a remote host's tile connects through the same connection the host is on.
      const host = hostLinks.get(item.hostKey);
      const source = host && host.connectionKey !== 'local' && host.connectionKind && host.uri
        ? { kind: connectionKindFromString(host.connectionKind), uri: host.uri }
        : undefined;
      const run = await launchOnHost(item.click, item.hostKey);
      if (!run.command) return null;
      planView.close();
      desktopStore.createPtyProcess(desktopId, run.command, run.args, undefined, {
        name: item.key ?? item.click,
        byUser: true,
        ...(source ? { source } : {})
      });
      return null;
    }
  }
}
