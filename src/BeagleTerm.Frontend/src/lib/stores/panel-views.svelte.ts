/**
 * The panels a pane's tab group can hold that are not processes of their own (utils/pane-tabs.ts): which ones
 * a pane holds, what a tab key shows, its title, and closing one. One place, so the tab group (PaneTabs), a
 * peeled-out panel (PanelHost, a `panel` process) and its Close all agree on what a key is.
 *
 * - A surface the pane's program posted with placement `panel`. Pinned notes, interviews, questions and
 *   answered reviews are not panels: they keep their own places (SurfaceStrip, the post column).
 * - A widget panel the pane's process spawned (`ownerProcessId`), on the pane's desktop.
 * - A post (a page, a question, a message) the user dragged out of the window's side panel: never a tab, only a panel of its own.
 * - A process of its own the user folded into the pane (a browser page, a viewer, an agent chat — pane-tabs
 *   `procs`): drawn by its own host, closed by its own Close.
 *
 * Imports no desktop state: the caller passes the desktops it can see, so process-state can close a panel
 * process's view without a cycle.
 */
import { notices, type Post } from './posts.svelte';
import { noticeHeadline } from './post-model';
import { PROMPT_CARRIER, surfaces, type Surface } from './surfaces.svelte';
import { widgetPanelStore, type WidgetPanel } from './widget-panels.svelte';
import { panelKinds } from './widget-panel-kinds.svelte';
import { surfaceRoute } from '$lib/utils/post-open';
import { paneTabs } from './pane-tabs.svelte';
import { CLI_TAB, parseTabKey, processTabKey, sideTabKey, surfaceTabKey, widgetTabKey } from '$lib/utils/pane-tabs';

/** The process type of a peeled-out panel: its row's command is the tab key of what it shows. */
export const PANEL_PROCESS_TYPE = 'panel';

export type PanelView =
  | { key: string; kind: 'surface'; title: string; surface: Surface }
  | { key: string; kind: 'widget'; title: string; desktopId: string; panel: WidgetPanel }
  | { key: string; kind: 'post'; title: string; post: Post; live: boolean }
  | { key: string; kind: 'process'; title: string; processId: string; type: string };

/** Whether a surface is a panel (a tab), rather than a note, a question or a review. */
export function isPanelSurface(s: Surface): boolean {
  return s.placement === 'panel' && surfaceRoute(s) === 'display';
}

/** Whether a new panel opens beside the pane instead of over it: a table made at the prompt, which is typed at next. */
export const opensBeside = (s: Surface): boolean => s.carrier === PROMPT_CARRIER;

function surfaceTitle(s: Surface): string {
  return s.title || s.emitter?.name || s.id;
}

function widgetTitle(p: WidgetPanel): string {
  return `${panelKinds.titleOf(p.kind)} · ${panelKinds.subjectOf(p.kind, p.target, p.args)}`;
}

/** The desktops a caller can see, as the few facts this needs. */
export interface DesktopView {
  id: string;
  processes: ReadonlyArray<{ id: string; type: string; command?: string | null; name?: string | null }>;
}

/** Every tab key a peeled-out panel already shows, on any desktop: those are not tabs of their pane. */
export function peeledKeys(desktops: readonly DesktopView[]): Set<string> {
  const out = new Set<string>();
  for (const d of desktops)
    for (const p of d.processes) if (p.type === PANEL_PROCESS_TYPE && p.command) out.add(p.command);
  return out;
}

/**
 * The panels a pane holds, oldest first (the CLI is not among them): its program's panel surfaces, posted by
 * the pane's process or any daemon process behind it (`owners`), and the widget panels its process spawned —
 * less any already peeled out.
 */
export function panelsOfPane(desktopId: string, hostProcessId: string, owners: readonly (string | null | undefined)[],
  desktops: readonly DesktopView[]): PanelView[] {
  const peeled = peeledKeys(desktops);
  const out: PanelView[] = [];
  for (const s of surfaces.forProcess(hostProcessId, undefined, owners, { includeAnswered: true })) {
    if (!isPanelSurface(s)) continue;
    const key = surfaceTabKey(s.ownerProcessId, s.id);
    if (!peeled.has(key) && !peeled.has(sideTabKey(s.ownerProcessId, s.id))) out.push({ key, kind: 'surface', title: surfaceTitle(s), surface: s });
  }
  // Its process's widget panels wherever they were made: a pane moved to another desktop keeps its panels.
  for (const d of desktops.some((x) => x.id === desktopId) ? desktops : [{ id: desktopId, processes: [] }]) {
    for (const p of widgetPanelStore.panelsFor(d.id)) {
      if (p.ownerProcessId !== hostProcessId) continue;
      const key = widgetTabKey(p.id);
      if (!peeled.has(key)) out.push({ key, kind: 'widget', title: widgetTitle(p), desktopId: d.id, panel: p });
    }
  }
  // The processes folded into it, as their own hosts draw them.
  const here = desktops.find((d) => d.id === desktopId);
  for (const id of paneTabs.foldedOf(desktopId, hostProcessId)) {
    const p = here?.processes.find((x) => x.id === id);
    if (p) out.push({ key: processTabKey(id), kind: 'process', title: p.name || p.command || p.type, processId: id, type: p.type });
  }
  return out;
}

/** What a tab key shows now, wherever it is; null when it is gone (or is the CLI). */
export function resolvePanelView(key: string, desktopIds: readonly string[]): PanelView | null {
  const ref = parseTabKey(key);
  // A folded process is no panel: its own process is what is drawn and closed (pane-tab-peel).
  if (!ref || ref.kind === 'cli' || ref.kind === 'process') return null;
  if (ref.kind === 'post') {
    const held = notices.find(ref.hostKey, ref.id);
    const post = held ?? notices.gone(ref.hostKey, ref.id)?.notice;
    return post ? { key, kind: 'post', title: noticeHeadline(post), post, live: !!held } : null;
  }
  if (ref.kind === 'surface' || ref.kind === 'side') {
    // The session-manager id a surface arrived on is minted per connect: the owner and the id name it.
    const s = surfaces.all.find((x) => x.ownerProcessId === ref.owner && x.id === ref.id);
    return s ? { key, kind: 'surface', title: surfaceTitle(s), surface: s } : null;
  }
  for (const desktopId of desktopIds) {
    const p = widgetPanelStore.panelsFor(desktopId).find((x) => x.id === ref.id);
    if (p) return { key, kind: 'widget', title: widgetTitle(p), desktopId, panel: p };
  }
  return null;
}

/**
 * Closes what a tab key shows, for good: a surface is dismissed (its program is told), a widget panel is closed;
 * nothing else ends (its command keeps running). A folded process is closed by its own Close, never here. Resolves to null once it is closed (or was gone already), or to why its host
 * refused or did not answer — then the panel is still there, and the caller keeps it where it was.
 */
export async function closePanelView(key: string, desktopIds: readonly string[]): Promise<string | null> {
  const view = resolvePanelView(key, desktopIds);
  if (!view) return null;
  // What was taken out of the side panel stays where it waits: closing what shows it answers and dismisses nothing.
  if (parseTabKey(key)?.kind === 'side') return null;
  if (view.kind === 'surface') return surfaces.dismiss(view.surface);
  if (view.kind !== 'widget') return null;
  widgetPanelStore.close(view.desktopId, view.panel.id);
  return null;
}

/** The tab key that names the CLI. */
export { CLI_TAB };
