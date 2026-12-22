/**
 * Peeling a panel out of its pane's tab group, and putting it back (model `pane-tabs`).
 *
 * Peeled out, a panel is a `panel` process — a view process like a browser panel — so everything the layout
 * already does for a tile it does for the panel: a pane beside the one it came from, a card on the dock, a
 * process of another desktop, a drag to any of those (process-drag's stand-in), a split, a zoom, a restore.
 * Nothing about the panel itself changes: the surface stays its program's, the widget panel its process's.
 *
 * Put back takes the process away WITHOUT closing its panel, so the panel is a tab of its pane again, and
 * brings that tab to the front. Closing the panel process (its ×) closes the panel instead (process-state).
 *
 * A process of its own — a browser page, a file viewer, an agent chat — goes the other way: it is FOLDED into a
 * pane as a tab (`foldIntoTabs`: dropped on the pane's tab bar, or opened beside a pane that already has tabs), and
 * peeling its tab makes it a pane again. It stays the same process throughout; only where it is drawn changes.
 */
import { desktopStore } from './desktop.svelte';
import { paneTabs } from './pane-tabs.svelte';
import { resolvePanelView } from './panel-views.svelte';
import { CLI_TAB, parseTabKey } from '$lib/utils/pane-tabs';
import { closeActFor } from './process-close';
import { dockStore } from './dock.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

/** Where a peeled-out panel goes: the four targets of the console's drop bar. */
export type PeelTarget = 'pane-right' | 'pane-below' | 'dock' | 'new-desktop';

export const PEEL_TARGETS: ReadonlyArray<{ id: PeelTarget; label: string; key: string }> = [
  { id: 'pane-right', label: 'New pane right', key: 'r' },
  { id: 'pane-below', label: 'New pane below', key: 'b' },
  { id: 'dock', label: 'Dock', key: 'd' },
  { id: 'new-desktop', label: 'New desktop', key: 'n' }
];

function findProcess(processId: string): { desktopId: string; process: DesktopProcess } | null {
  for (const d of desktopStore.desktops) {
    const p = d.processes.find((x) => x.id === processId);
    if (p) return { desktopId: d.id, process: p };
  }
  return null;
}

/**
 * Makes the panel a process of its own, beside the pane it was a tab of. Returns its process id, or null when
 * the panel or its pane is not there. `target` absent: the process is only made (a drag places it itself).
 */
export function peelTab(desktopId: string, hostProcessId: string, key: string, target?: PeelTarget): string | null {
  if (key === CLI_TAB) return null;
  const ref = parseTabKey(key);
  if (ref?.kind === 'process') return unfoldTo(desktopId, hostProcessId, ref.id, target);
  const view = resolvePanelView(key, desktopStore.desktops.map((d) => d.id));
  if (!view || !findProcess(hostProcessId)) return null;
  const pid = desktopStore.addPanelProcess(desktopId, { key, name: view.title, host: hostProcessId },
    { show: target !== 'dock', beside: hostProcessId });
  if (!pid) return null;
  // The same id as the last time this panel was out: a dock record left from then does not hold it.
  if (target !== 'dock' && dockStore.isDocked(desktopId, pid)) dockStore.undock(desktopId, pid);
  if (target === 'pane-right' || target === 'pane-below')
    desktopStore.dropProcessOnPane(desktopId, pid, desktopId, hostProcessId, { dir: target === 'pane-below' ? 'v' : 'h' });
  else if (target === 'new-desktop') desktopStore.moveProcess(pid, desktopStore.createDesktop());
  // The pane it left shows its CLI again (or its next panel): the panel is no longer one of its tabs.
  paneTabs.select(desktopId, hostProcessId, CLI_TAB);
  return pid;
}

/** Where a tile (a peeled-out panel, the command beside it) can go: the dock, another desktop, a new one. */
export function moveTargets(processId: string): { id: string; label: string }[] {
  const found = findProcess(processId);
  if (!found) return [];
  return [
    ...(dockStore.isDocked(found.desktopId, processId) ? [] : [{ id: 'dock', label: 'Dock' }]),
    ...desktopStore.desktops.filter((d) => d.id !== found.desktopId).map((d) => ({ id: `desktop:${d.id}`, label: d.name })),
    { id: 'new-desktop', label: 'New desktop' }
  ];
}

/** Moves a tile to one of `moveTargets`. A panel stays its program's: Back into still works from there. */
export function moveTo(processId: string, target: string): void {
  const found = findProcess(processId);
  if (!found) return;
  if (target === 'dock') desktopStore.dockProcess(found.desktopId, processId);
  else if (target === 'new-desktop') desktopStore.moveProcess(processId, desktopStore.createDesktop());
  else if (target.startsWith('desktop:')) desktopStore.moveProcess(processId, target.slice('desktop:'.length));
}

/** Why a peeled-out panel cannot go back, or null when it can. */
export function putBackRefusal(panelProcessId: string): string | null {
  const found = findProcess(panelProcessId);
  if (!found || found.process.type !== 'panel') return 'This is not a panel.';
  const host = found.process.panelHostProcessId;
  if (!host || !findProcess(host)) return 'The pane it came from is gone.';
  return null;
}

/**
 * Puts a peeled-out panel back as a tab of the pane it came from, in front, and shows that pane. Its process
 * goes; its panel does not. False when it cannot (`putBackRefusal`).
 */
export function putBack(panelProcessId: string): boolean {
  if (putBackRefusal(panelProcessId)) return false;
  const found = findProcess(panelProcessId)!;
  const host = found.process.panelHostProcessId!;
  const hostAt = findProcess(host)!;
  const key = found.process.command ?? '';
  desktopStore.removeProcess(found.desktopId, panelProcessId);
  paneTabs.select(hostAt.desktopId, host, key);
  if (desktopStore.activeDesktopId !== hostAt.desktopId) desktopStore.setActiveDesktop(hostAt.desktopId);
  // Its CLI closed to the dock (the CLI tab's ×): putting the panel back brings the pane back with it.
  if (dockStore.isDocked(hostAt.desktopId, host)) dockStore.undock(hostAt.desktopId, host);
  desktopStore.foregroundProcess(hostAt.desktopId, host);
  return true;
}

/**
 * Whether a pane's CLI can leave its pane: a tile can (a terminal, a chat); the desktop's console cannot — it is
 * the desktop's, and its panels peel out instead.
 */
export function cliCanLeave(hostProcessId: string): boolean {
  const found = findProcess(hostProcessId);
  return !!found && found.process.cliRole !== 'cli' && found.process.type !== 'panel';
}

/**
 * Peels the CLI away from its panels: the panel in front keeps the pane, and the CLI goes to `target` — a
 * pane beside it, the dock, a new desktop. The pane's other panels stay its tabs (they are its program's).
 * Returns the panel's process id, or null.
 */
export function peelCli(desktopId: string, hostProcessId: string, panelKey: string, target: PeelTarget): string | null {
  if (!cliCanLeave(hostProcessId)) return null;
  const pid = peelTab(desktopId, hostProcessId, panelKey, target === 'pane-below' ? 'pane-below' : 'pane-right');
  if (!pid) return null;
  if (target === 'pane-right' || target === 'pane-below') desktopStore.dropProcessOnPane(desktopId, pid, desktopId, hostProcessId, null);
  else if (target === 'dock') desktopStore.dockProcess(desktopId, hostProcessId);
  else desktopStore.moveProcess(hostProcessId, desktopStore.createDesktop());
  desktopStore.foregroundProcess(desktopId, pid);
  return pid;
}

/**
 * The CLI tab's ×: closes the CLI's VIEW, never its work (panel-close.ts). The panels stay on screen as panels
 * of their own — the first takes the pane, the rest go beside it — and the CLI is closed as any tile is: running
 * work keeps running on the dock, an idle shell closes. The console's CLI has no × (`cliCanLeave`).
 */
export function closeCliTab(desktopId: string, hostProcessId: string, panelKeys: readonly string[]): boolean {
  if (!cliCanLeave(hostProcessId) || panelKeys.length === 0) return false;
  const [first, ...rest] = panelKeys;
  const pid = peelTab(desktopId, hostProcessId, first, 'pane-right');
  if (!pid) return false;
  desktopStore.dropProcessOnPane(desktopId, pid, desktopId, hostProcessId, null);
  for (const key of rest) {
    const next = peelTab(desktopId, hostProcessId, key, 'pane-right');
    if (next) desktopStore.dropProcessOnPane(desktopId, next, desktopId, pid, { dir: 'h' });
  }
  closeActFor(desktopId, hostProcessId)?.run();
  desktopStore.foregroundProcess(desktopId, pid);
  return true;
}

/** The process types that can be a pane's tab: a page, a file view, an agent chat. */
const FOLDABLE: ReadonlySet<string> = new Set(['browser', 'viewer', 'agent']);
/** The pane types that hold tabs of their own (a page or a viewer is a tab, not a group). */
const NO_GROUP: ReadonlySet<string> = new Set(['browser', 'viewer', 'panel']);

/** Why `processId` cannot be folded into `hostProcessId`'s tab group, or null when it can. */
export function foldRefusal(desktopId: string, processId: string, hostProcessId: string): string | null {
  const d = desktopStore.desktops.find((x) => x.id === desktopId);
  const p = d?.processes.find((x) => x.id === processId);
  const host = d?.processes.find((x) => x.id === hostProcessId);
  if (!p || !host) return 'It is not on this desktop.';
  if (processId === hostProcessId) return 'A pane cannot be a tab of itself.';
  if (!FOLDABLE.has(p.type)) return 'Only a page, a file view or an agent chat can be a tab.';
  if (NO_GROUP.has(host.type)) return 'That pane holds no tabs.';
  if (paneTabs.isFolded(desktopId, hostProcessId)) return 'That pane is itself a tab.';
  if (paneTabs.foldedOf(desktopId, processId).length > 0) return 'It holds tabs of its own.';
  return null;
}

/**
 * Folds a process into a pane as a tab, in front, and shows that pane: off the dock and out of the layout (the
 * layout prunes a folded process), the same process. False when it cannot (`foldRefusal`).
 */
export function foldIntoTabs(desktopId: string, processId: string, hostProcessId: string): boolean {
  if (foldRefusal(desktopId, processId, hostProcessId)) return false;
  if (dockStore.isDocked(desktopId, processId)) dockStore.undock(desktopId, processId);
  paneTabs.fold(desktopId, hostProcessId, processId, { select: true });
  desktopStore.foregroundProcess(desktopId, hostProcessId);
  return true;
}

/** A folded process's tab peeled out: a pane of its own again, at `target` (absent: a drag places it). */
function unfoldTo(desktopId: string, hostProcessId: string, processId: string, target?: PeelTarget): string | null {
  if (paneTabs.foldedHostOf(desktopId, processId) !== hostProcessId) return null;
  paneTabs.unfold(desktopId, processId);
  if (target === 'pane-right' || target === 'pane-below')
    desktopStore.dropProcessOnPane(desktopId, processId, desktopId, hostProcessId, { dir: target === 'pane-below' ? 'v' : 'h' });
  else if (target === 'dock') desktopStore.dockProcess(desktopId, processId);
  else if (target === 'new-desktop') desktopStore.moveProcess(processId, desktopStore.createDesktop());
  return processId;
}
