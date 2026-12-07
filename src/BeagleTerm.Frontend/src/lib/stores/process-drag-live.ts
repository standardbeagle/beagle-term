/** The process-to-dock drag (process-drag.svelte.ts) over the real desktop and dock stores. */
import { desktopStore } from './desktop.svelte';
import { dockStore } from './dock.svelte';
import { createProcessDrag } from './process-drag.svelte';

export const processDrag = createProcessDrag({
  dockProcess: (desktopId, processId) => desktopStore.dockProcess(desktopId, processId),
  isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
  dockedFor: (desktopId) => dockStore.dockedFor(desktopId),
  reorder: (desktopId, ids) => dockStore.reorder(desktopId, ids)
});
