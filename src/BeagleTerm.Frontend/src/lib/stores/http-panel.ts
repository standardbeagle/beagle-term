/**
 * Opens an `httpRequest` widget panel — what `beaglectl http` / the MCP `http_request` tool asks the
 * window for (`window.call panel http`, sent by the daemon after IT parsed the request). The panel is
 * bound to the session it was asked beside and owned by that terminal's desktop process (the durable
 * half of a binding). Its identity is a fresh `http:<uuid>`, so two requests are two panels. A
 * response the daemon already got (`--send`) is handed over once (`seedPanelResponse`); what persists
 * is the request definition only, and the daemon/GUI layout blanks its typed credentials as it does.
 */
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { HTTP_WIDGET_KIND, normalizeRequest, normalizeResponse, restoreArgs, seedPanelResponse } from '$lib/stores/http-client';

export interface OpenedHttpPanel {
  id: string;
  target: { sessionManagerId: string; repoPath: string };
}

export function openHttpPanel(
  desktopId: string, sessionManagerId: string, request: unknown, response: unknown, ownerProcessId: string
): OpenedHttpPanel | null {
  const data = { request: normalizeRequest(request), response: normalizeResponse(response) };
  const args = restoreArgs(data as unknown as Record<string, unknown>);
  if (!desktopId || !sessionManagerId || !args) return null;
  const repoPath = `http:${crypto.randomUUID()}`;
  seedPanelResponse(repoPath, data.response);
  return widgetPanelStore.open(desktopId, HTTP_WIDGET_KIND, { sessionManagerId, repoPath }, args, ownerProcessId);
}
