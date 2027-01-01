/** The placement acts (pane-actions.ts) over the real desktop and dock stores. */
import { desktopStore } from './desktop.svelte';
import { dockStore } from './dock.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { createPaneActions, newTerminalPlaceFor } from './pane-actions';
import { leaves } from '$lib/utils/pane-layout';

export const paneActions = createPaneActions({
  desktops: () => desktopStore.desktops,
  visiblePanes: (desktopId) => leaves(desktopStore.visiblePaneLayout(desktopId)?.root),
  isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
  tile: (desktopId, processId) => desktopStore.tileProcess(desktopId, processId),
  closeSplit: (desktopId) => desktopStore.closeSplit(desktopId),
  foreground: (desktopId, processId) => desktopStore.foregroundProcess(desktopId, processId),
  dock: (desktopId, processId) => desktopStore.dockProcess(desktopId, processId),
  undock: (desktopId, processId) => dockStore.undock(desktopId, processId),
  move: (processId, toDesktopId) => desktopStore.moveProcess(processId, toDesktopId),
  merge: (desktopId, processId) =>
    desktopStore.canMergeTerminal(desktopId, processId) && desktopStore.mergeTerminal(desktopId, processId).ok,
  zoomedPane: (desktopId) => desktopStore.visiblePaneLayout(desktopId)?.zoomed ?? null,
  zoom: (desktopId, processId) => { desktopStore.togglePaneZoom(desktopId, processId); },
  openTerminalSplit: (desktopId, processId, split, program) => {
    const process = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    const sm = process?.sessionManagerId ? sessionManagerStore.getSessionManager(process.sessionManagerId) : undefined;
    const place = newTerminalPlaceFor(process, sm, (id) => sessionManagerStore.getCwd(id));
    desktopStore.createPtyProcess(desktopId, program, undefined, undefined, { ...place, beside: processId, split, byUser: true });
  }
});
