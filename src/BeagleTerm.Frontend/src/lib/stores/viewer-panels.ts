/**
 * File and folder viewers as panes beside the terminal: the non-modal form of the viewer overlay.
 *
 * A viewer panel is a `viewer` desktop process (types/desktop.ts), so it splits, docks, moves and
 * comes back after a reload with the layout's own machinery — the same as a browser panel. Its row
 * holds the binding (the path, and the terminal whose host the file is on), never the contents.
 *
 * Opening a path that a panel on the desktop already shows (same path, same owner) puts that one back
 * on screen instead of adding a second. A folder panel opens the files clicked in it in ONE panel
 * beside it (`reuse`), so stepping through a folder of videos does not pile up panes. Which panel
 * that is, is recorded on the desktop (viewer-folder-links.ts), so a reload does not forget it.
 */
import { desktopStore } from './desktop.svelte';
import { dockStore } from './dock.svelte';
import { viewerFolderLinks } from './viewer-folder-links';
import { baseName } from '$lib/utils/path-display';
import type { DesktopProcess, ProcessSource } from '$lib/types/desktop';

export interface ViewerPanelOptions {
  /** The desktop process whose session reads the file (its host). Absent: this machine. */
  owner?: string | null;
  /** The pane to put it beside (the terminal that printed the path, the folder panel). */
  beside?: string;
  /** A viewer panel to point at this path instead of adding one (a folder panel's file panel). */
  reuse?: string | null;
  /**
   * The host the file is on, when the caller knows it: the folder panel it was opened from (whose
   * owner may be gone, or not connected yet), the host a `viewer open --panel` came from. Recorded
   * on the panel so it never falls back to this machine. Absent: taken from the owner.
   */
  host?: ProcessSource | null;
}

export interface ViewerPanelHost {
  desktopsNow(): readonly { id: string; processes: readonly DesktopProcess[] }[];
  add(desktopId: string, viewer: { path: string; name: string; owner?: string | null; host?: ProcessSource | null }, opts: { beside?: string }): string | null;
  update(processId: string, change: { path: string; name?: string }): void;
  /** Puts a panel the desktop already has back on screen (off the dock, beside what is in front), keyboard left alone. */
  reveal(desktopId: string, processId: string): void;
}

/** A panel's name: the file's or folder's own name, else the whole path. */
export function viewerPanelName(path: string): string {
  return baseName(path.replace(/[\\/]+$/, '')) || path;
}

/** Where a folder panel's file panel is remembered (viewer-folder-links.ts). */
export interface FolderLinks {
  fileOf(folderPanelId: string): string | undefined;
  set(desktopId: string, folderPanelId: string, filePanelId: string): void;
}

export function createViewerPanels(panelHost: ViewerPanelHost, links: FolderLinks = viewerFolderLinks) {
  function viewersOn(desktopId: string): DesktopProcess[] {
    return panelHost.desktopsNow().find((d) => d.id === desktopId)?.processes.filter((p) => p.type === 'viewer') ?? [];
  }

  /** Opens `path` in a viewer panel on `desktopId`. Returns the panel's process id, or null. */
  function open(desktopId: string, path: string, opts: ViewerPanelOptions = {}): string | null {
    const target = path.trim();
    if (!target) return null;
    const owner = opts.owner ?? null;
    const host = opts.host?.uri && opts.host.kind !== 'local' ? { kind: opts.host.kind, uri: opts.host.uri } : null;
    const viewers = viewersOn(desktopId);
    // Same binding: same owner, and — when the caller names one — the same host (a panel that names
    // none would read this machine once its owner is gone, so it is not the same binding).
    const bound = (p: DesktopProcess) => (p.viewerOwnerProcessId ?? null) === owner
      && (!host || (p.viewerHost?.kind === host.kind && p.viewerHost?.uri === host.uri));
    const same = viewers.find((p) => p.command === target && bound(p));
    if (same) {
      panelHost.reveal(desktopId, same.id);
      return same.id;
    }
    const reused = opts.reuse ? viewers.find((p) => p.id === opts.reuse) : undefined;
    if (reused && bound(reused)) {
      panelHost.update(reused.id, { path: target, name: viewerPanelName(target) });
      return reused.id;
    }
    return panelHost.add(desktopId, { path: target, name: viewerPanelName(target), owner, ...(host ? { host } : {}) },
      opts.beside ? { beside: opts.beside } : {});
  }

  /**
   * A file's View in a folder panel's listing: opened beside the folder, in the one panel that
   * folder opens its files in, bound exactly as the folder panel is — its owner AND its host. The
   * host is carried, not re-derived from the owner: a folder opened by an agent on another host, or
   * one whose owner terminal has gone, lists through a session on its host, and a file opened from it
   * that took its host from a missing owner read the same path on this machine ("File not found").
   */
  function openFromFolder(desktopId: string, folderPanelId: string, path: string): string | null {
    const folder = viewersOn(desktopId).find((p) => p.id === folderPanelId);
    if (!folder) return null;
    // The panel this folder opens its files in, remembered across a reload.
    const previous = links.fileOf(folderPanelId);
    const id = open(desktopId, path, {
      owner: folder.viewerOwnerProcessId ?? null,
      host: folder.viewerHost ?? null,
      beside: folderPanelId,
      reuse: previous && previous !== folderPanelId ? previous : null
    });
    if (id && id !== folderPanelId) links.set(desktopId, folderPanelId, id);
    return id;
  }

  /** A panel's path as the host resolved it (relative → absolute), so a reload reads the same file. */
  function pin(processId: string, path: string): void {
    if (path) panelHost.update(processId, { path, name: viewerPanelName(path) });
  }

  return { open, openFromFolder, pin };
}

export const viewerPanels = createViewerPanels({
  desktopsNow: () => desktopStore.desktops,
  add: (desktopId, viewer, opts) => desktopStore.addViewerProcess(desktopId, viewer, opts),
  update: (processId, change) => desktopStore.updateViewerProcess(processId, change),
  reveal: (desktopId, processId) => {
    if (dockStore.isDocked(desktopId, processId)) desktopStore.tileProcess(desktopId, processId);
  }
});
