/**
 * The live served-HTML opener (served-html.ts) and what ending a served page's server and showing its
 * source mean in this window (served-page-links.ts). Kept apart from both so they stay testable without
 * the desktop store.
 */
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { reachPage } from './browser-open';
import { notificationStore } from './notifications.svelte';
import { windowOverlayManager } from './overlay-manager.svelte';
import { serveStore, SERVE_LISTEN_WAIT_MS, type ServeDetection } from './serve.svelte';
import { createServedHtml } from './served-html';
import { servedPageLinks } from './served-page-links.svelte';

servedPageLinks.configure({
  killTile: (desktopId, tileId) => desktopStore.killProcess(desktopId, tileId),
  viewSource: (link) => {
    const overlays = windowOverlayManager();
    overlays?.openEditor(overlays.getOrCreateOverlay(link.desktopId), link.path, { ownerProcessId: link.owner });
  }
});

export const servedHtml = createServedHtml({
  async detect(sessionManagerId, path) {
    // Always asked afresh: whether a server is running in the folder is what decides reuse.
    const outcome = await tryRequest<ServeDetection>('serve:detect', { sessionManagerId, path });
    if (!outcome.ok) return { ok: false, error: outcome.error.message };
    const d = outcome.value;
    return {
      ok: true,
      detection: {
        path: d.path, directory: d.directory, isDirectory: !!d.isDirectory,
        static: d.static ?? null, commands: Array.isArray(d.commands) ? d.commands : [], notes: Array.isArray(d.notes) ? d.notes : []
      }
    };
  },
  startServer(desktopId, sessionManagerId, detection, entry) {
    if (!entry.command) return null;
    const sm = sessionManagerStore.getSessionManager(sessionManagerId);
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri }
      : undefined;
    const tile = desktopStore.createPtyProcess(desktopId, entry.command, entry.args, undefined, {
      name: entry.title, cwd: detection.directory, docked: true, ...(source ? { source } : {})
    });
    serveStore.invalidate(sessionManagerId, detection.path);
    return tile || null;
  },
  async waitListening(sessionManagerId, detection, entry) {
    const outcome = await tryRequest<{ listening: boolean; ports: number[]; processId?: string | null; reason?: string }>(
      'serve:waitListening',
      { sessionManagerId, path: detection.path, entryId: entry.id, ...(entry.port ? { port: entry.port } : {}), timeoutMs: SERVE_LISTEN_WAIT_MS },
      { timeoutMs: SERVE_LISTEN_WAIT_MS + 15_000 });
    if (!outcome.ok) return { listening: false, ports: [], reason: outcome.error.message };
    return { listening: !!outcome.value.listening, ports: outcome.value.ports ?? [], processId: outcome.value.processId ?? null,
      reason: outcome.value.reason ?? null };
  },
  async openPanel(desktopId, url, sessionManagerId, beside) {
    const reached = await reachPage(url, sessionManagerId);
    const panel = await browserPanelStore.open(desktopId, reached.url, beside ? { beside } : {});
    if (reached.trouble) notificationStore.showToast('Opened in a browser panel', `${reached.url} — ${reached.notes.join(' ')}`, 'warning');
    return panel.id;
  },
  killTile: (desktopId, tileId) => desktopStore.killProcess(desktopId, tileId)
});
