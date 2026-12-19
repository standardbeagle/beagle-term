/**
 * Which browser panel shows a local HTML page through which static server (served-html.ts), so the
 * server goes when the page does.
 *
 * Viewing a local `.html` file opens it as a served page: a static server in the file's folder (the
 * Serve machinery's `static` entry, `python3 -m http.server`), and a browser panel on its page with
 * the host's port forwarded. The server is a docked terminal on the desktop. When THIS opened it, it
 * is the panel's: closing the panel ends it — unless another served panel still shows a page from
 * it. A server that was already running (the user's own, `beaglectl serve run static`) is only
 * borrowed, and never stopped here.
 *
 * The link is recorded on the desktop as an attachment owned by the panel (kind `served-page`), so a
 * reload still ends the server with its panel. Kept apart from served-html.ts so the restore pipeline
 * and the process store can reach it without importing the desktop store.
 */
import { send } from './messages';
import { sendLayoutCommand } from './layout-commands';

/** The desktop attachment kind that ties a browser panel to the static server it shows. */
export const SERVED_PAGE_KIND = 'served-page';

export function servedPageAttachmentId(panelId: string): string {
  return `${SERVED_PAGE_KIND}:${panelId}`;
}

export interface ServedPageLink {
  /** The browser panel (its process id). */
  panelId: string;
  desktopId: string;
  /** The HTML file, on its host. */
  path: string;
  /** The process whose session reads the file (the viewer's owner): the source view opens through it. */
  owner: string | null;
  /** The docked terminal running the server, when it is on this desktop. */
  serverTileId: string | null;
  /** The server's daemon process id: how a second page from the same folder finds it. */
  serverDaemonId: string | null;
  /** This panel (with any others sharing it) started the server, so closing the last one ends it. */
  owned: boolean;
}

export interface ServedPageWriter {
  record(link: ServedPageLink): void;
  forget(panelId: string): void;
}

export interface ServedPageActions {
  /** Ends the server's terminal (its tile and its process). */
  killTile(desktopId: string, tileId: string): void;
  /** Shows the page's HTML source. */
  viewSource(link: ServedPageLink): void;
}

function linkFrom(desktopId: string, payload: unknown): ServedPageLink | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const panelId = str(p.panel);
  const path = str(p.path);
  if (!panelId || !path) return null;
  return {
    panelId, desktopId, path,
    owner: str(p.owner),
    serverTileId: str(p.serverTile),
    serverDaemonId: str(p.serverDaemon),
    owned: p.owned === true
  };
}

export function createServedPageLinks(writer: ServedPageWriter) {
  const links = new Map<string, ServedPageLink>();
  // Read by `get`, so a panel's Source button appears once its link is known (it is added after the
  // panel opens, and restored on its own schedule).
  let revision = $state(0);
  let actions: ServedPageActions | null = null;

  function sharedBy(tileId: string, except: string): boolean {
    for (const l of links.values()) if (l.panelId !== except && l.serverTileId === tileId) return true;
    return false;
  }

  /** Ends the server a link owns, unless another served panel still shows a page from it. */
  function release(link: ServedPageLink): void {
    if (link.owned && link.serverTileId && !sharedBy(link.serverTileId, link.panelId)) {
      actions?.killTile(link.desktopId, link.serverTileId);
    }
  }

  return {
    /** Wires what ending a server and showing a source mean (served-html.ts). */
    configure(next: ServedPageActions): void {
      actions = next;
    },

    get(panelId: string): ServedPageLink | undefined {
      void revision;
      return links.get(panelId);
    },

    /** An owned link of a server another panel already started: a second page from the same folder shares it. */
    ownedLinkFor(serverDaemonId: string | null | undefined): ServedPageLink | undefined {
      if (!serverDaemonId) return undefined;
      for (const l of links.values()) if (l.owned && l.serverDaemonId === serverDaemonId) return l;
      return undefined;
    },

    add(link: ServedPageLink): void {
      links.set(link.panelId, link);
      revision++;
      writer.record(link);
    },

    /** The panel's process is gone (the user closed it, an agent did): its server goes too, if it was the panel's. */
    panelClosed(panelId: string): void {
      const link = links.get(panelId);
      if (!link) return;
      links.delete(panelId);
      revision++;
      writer.forget(panelId);
      release(link);
    },

    /** The panel's "Source": the file's HTML, which the served page no longer shows. */
    viewSource(panelId: string): boolean {
      const link = links.get(panelId);
      if (!link || !actions) return false;
      actions.viewSource(link);
      return true;
    },

    /**
     * A desktop's recorded links, from its restored attachments. A link whose panel did not come back
     * is forgotten, and the server it owned is ended (it was only running for that page).
     */
    restore(
      desktopId: string,
      attachments: ReadonlyArray<{ kind: string; payload?: unknown }>,
      processes: ReadonlyArray<{ id: string; type: string }>
    ): void {
      const ids = new Map(processes.map((p) => [p.id, p.type]));
      const gone: ServedPageLink[] = [];
      for (const a of attachments) {
        if (a.kind !== SERVED_PAGE_KIND) continue;
        const link = linkFrom(desktopId, a.payload);
        if (!link) continue;
        const tile = link.serverTileId && ids.get(link.serverTileId) === 'pty' ? link.serverTileId : null;
        if (ids.get(link.panelId) === 'browser') {
          links.set(link.panelId, { ...link, serverTileId: tile });
        } else {
          writer.forget(link.panelId);
          gone.push({ ...link, serverTileId: tile });
        }
      }
      revision++;
      for (const link of gone) release(link);
    }
  };
}

export const servedPageLinks = createServedPageLinks({
  record: (link) =>
    // A binding, not a session: owned by the browser panel, re-read on restore, never verified.
    sendLayoutCommand('desktop:recordAttachment', {
      desktopId: link.desktopId, id: servedPageAttachmentId(link.panelId), kind: SERVED_PAGE_KIND, command: null,
      ownerProcessId: link.panelId, sourceKind: null, sourceUri: null,
      payload: {
        panel: link.panelId, path: link.path, owner: link.owner, serverTile: link.serverTileId,
        serverDaemon: link.serverDaemonId, owned: link.owned
      }
    }),
  forget: (panelId) => send('desktop:forgetAttachment', { id: servedPageAttachmentId(panelId) })
});
