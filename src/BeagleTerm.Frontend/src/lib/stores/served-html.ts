/**
 * A local HTML page is viewed as a SERVED page, never rendered from its file contents.
 *
 * A page read as file contents has no base it can load from: `<video src="clip.webm">`, a stylesheet,
 * a script, an `<img>` — every relative asset — resolved against the viewer's file URL and failed, so a
 * gallery page showed eighteen dead players. The robust answer is the one a user reaches by hand: start
 * a static server in the page's folder and open the page from it, with the host's port forwarded. This
 * does that, whichever way the page was opened (the viewer, a folder panel's View, `ui viewer open`):
 *
 *  1. ask the host what can serve the folder (`serve:detect`, the Serve machinery's `static` entry);
 *  2. reuse the static server already running there, or start one — a docked terminal on the desktop,
 *     so it is visible and stoppable like any other;
 *  3. open the page in a browser panel (`reachPage` forwards the host's port);
 *  4. tie the server to that panel (served-page-links.ts): closing the panel ends a server this started.
 *
 * Every `.html` / `.htm` file goes this way, not only pages found to reference relative assets.
 * Deciding by reading the page would miss assets a script loads, `srcset`, CSS `url()` and `<base>`,
 * would need the whole file read first, and would give two behaviours for one file type; a served page
 * renders a self-contained page exactly as well. The viewer keeps its Source view, and the browser panel
 * offers Source too. Where nothing can serve (no python3 on the host), the viewer falls back to the
 * inert rendering it always had, and says why.
 */
import type { ServeDetection, ServeEntry } from './serve.svelte';
import { servedPageLinks, type ServedPageLink } from './served-page-links.svelte';

/** Whether a path is a web page the viewer shows as a served page. */
export function isHtmlPath(path: string): boolean {
  return /\.(html?|xhtml)$/i.test(path);
}

/** The page's address on a static server in its folder. */
export function servedPageUrl(port: number, detection: Pick<ServeDetection, 'path' | 'isDirectory'>): string {
  const page = detection.isDirectory ? '' : encodeURIComponent(detection.path.split(/[\\/]/).pop() ?? '');
  return `http://127.0.0.1:${port}/${page}`;
}

export interface ServedHtmlRequest {
  desktopId: string;
  /** The session that reads the file: the host the server runs on and the port is forwarded from. */
  sessionManagerId: string;
  path: string;
  /** The viewer's owner process, for the panel's Source view. */
  owner?: string | null;
  /** The pane to open the browser panel beside. */
  beside?: string | null;
}

export type ServedHtmlOutcome =
  | { ok: true; url: string; panelId: string; reused: boolean }
  | { ok: false; reason: string };

export interface ServedHtmlDeps {
  detect(sessionManagerId: string, path: string): Promise<{ ok: true; detection: ServeDetection } | { ok: false; error: string }>;
  /** Starts the entry as a docked terminal in the folder; its tile id, or null. */
  startServer(desktopId: string, sessionManagerId: string, detection: ServeDetection, entry: ServeEntry): string | null;
  waitListening(sessionManagerId: string, detection: ServeDetection, entry: ServeEntry):
    Promise<{ listening: boolean; ports: number[]; processId?: string | null; reason?: string | null }>;
  /** Opens a browser panel on the (already reachable) address; its panel id. */
  openPanel(desktopId: string, url: string, sessionManagerId: string, beside: string | null): Promise<string>;
  killTile(desktopId: string, tileId: string): void;
}

export interface ServedLinks {
  ownedLinkFor(serverDaemonId: string | null | undefined): ServedPageLink | undefined;
  add(link: ServedPageLink): void;
}

export function createServedHtml(deps: ServedHtmlDeps, links: ServedLinks = servedPageLinks) {
  /** One page opening at a time per folder: two Views of one gallery must share one server, not race to start two. */
  const pending = new Map<string, Promise<ServedHtmlOutcome>>();

  async function run(req: ServedHtmlRequest): Promise<ServedHtmlOutcome> {
    const found = await deps.detect(req.sessionManagerId, req.path);
    if (!found.ok) return { ok: false, reason: found.error || 'The host could not say how to serve this folder' };
    const detection = found.detection;
    const entry = detection.static;
    if (!entry) return { ok: false, reason: 'This host has no static file server to show the page with' };

    let port: number;
    let serverTileId: string | null = null;
    let serverDaemonId: string | null = null;
    let owned = false;
    const running = entry.running && entry.running.ports.length > 0 ? entry.running : null;
    if (running) {
      // A static server already serves this folder: reuse it. It is the panel's to stop only if it was
      // started for another served page (and then it is shared), never when the user started it.
      port = running.ports[0];
      serverDaemonId = running.processId;
      const shared = links.ownedLinkFor(serverDaemonId);
      if (shared) {
        serverTileId = shared.serverTileId;
        owned = true;
      }
    } else {
      if (!entry.command) return { ok: false, reason: entry.reason || 'This host has no static file server to show the page with' };
      serverTileId = deps.startServer(req.desktopId, req.sessionManagerId, detection, entry);
      if (!serverTileId) return { ok: false, reason: 'The static server could not be started' };
      owned = true;
      const waited = await deps.waitListening(req.sessionManagerId, detection, entry);
      if (!waited.listening || waited.ports.length === 0) {
        deps.killTile(req.desktopId, serverTileId);
        return { ok: false, reason: `The static server did not start listening (${waited.reason || 'timed out'})` };
      }
      port = waited.ports[0];
      serverDaemonId = waited.processId ?? null;
    }

    const url = servedPageUrl(port, detection);
    let panelId: string;
    try {
      panelId = await deps.openPanel(req.desktopId, url, req.sessionManagerId, req.beside ?? null);
    } catch (err) {
      if (owned && serverTileId && !running) deps.killTile(req.desktopId, serverTileId);
      return { ok: false, reason: err instanceof Error ? err.message : String(err) };
    }
    links.add({
      panelId, desktopId: req.desktopId, path: detection.path || req.path, owner: req.owner ?? null,
      serverTileId, serverDaemonId, owned
    });
    return { ok: true, url, panelId, reused: !!running };
  }

  return {
    open(req: ServedHtmlRequest): Promise<ServedHtmlOutcome> {
      const folder = `${req.sessionManagerId}\u0000${req.path.replace(/[\\/][^\\/]*$/, '')}`;
      const before = pending.get(folder) ?? Promise.resolve(null);
      // Chained, not deduplicated: the second page waits for the first, then finds its server running.
      const next = before.then(() => run(req), () => run(req));
      pending.set(folder, next);
      void next.finally(() => { if (pending.get(folder) === next) pending.delete(folder); });
      return next;
    }
  };
}
