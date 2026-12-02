/**
 * "Open as panel" for the HTTP client under a typed curl: the request becomes an `httpRequest`
 * widget panel on the desktop showing it, bound to the same session, owned by the foreground
 * process (the durable half of a binding). The panel's identity is a fresh `http:<uuid>` so two
 * pop-outs are two panels. The response it opens with is handed over once (`seedPanelResponse`);
 * what persists is the request definition only.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { HTTP_WIDGET_KIND, restoreArgs, seedPanelResponse, type HttpPanelData } from '$lib/stores/http-client';

export function popOutHttpPanel(data: HttpPanelData, sessionManagerId: string): boolean {
  const desktopId = desktopStore.activeDesktopId;
  const args = restoreArgs(data as unknown as Record<string, unknown>);
  if (!desktopId || !sessionManagerId || !args) return false;
  const repoPath = `http:${crypto.randomUUID()}`;
  seedPanelResponse(repoPath, data.response);
  widgetPanelStore.open(desktopId, HTTP_WIDGET_KIND, { sessionManagerId, repoPath }, args,
    desktopStore.activeForegroundProcess?.id ?? null);
  return true;
}
