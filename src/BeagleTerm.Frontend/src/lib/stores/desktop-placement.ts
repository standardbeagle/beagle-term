/**
 * Where a process shows on its desktop: in front, as a pane beside what is in front, as a tab of a pane, or on the
 * dock. The rules between them live here; the pane layout itself is desktop-panes.ts and the dock is dock.svelte.ts.
 */
import { type DesktopContext, successorForegroundProcessId } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { ExecutionActions } from './execution-actions.svelte';
import type { DesktopPanes } from './desktop-panes';
import type { DesktopCore } from './desktop-core.svelte';
import type { ProcessActions } from './process-state.svelte';
import type { TmuxPanes } from './tmux-panes';
import { flushSync } from 'svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import { browserPanelStore, panelLabel } from './browser-panels.svelte';
import type { NotificationTarget } from './notification-target';
import { dockStore } from './dock.svelte';
import { paneTabs } from './pane-tabs.svelte';
import { agentProcesses } from './agent-processes.svelte';
import { CLI_TAB } from '$lib/utils/pane-tabs';
import { hasPane, leaves, type SplitOptions } from '$lib/utils/pane-layout';

export interface DesktopPlacementDeps {
  ctx: DesktopContext;
  membership: DesktopMembership;
  panes: DesktopPanes;
  core: DesktopCore;
  proc: ProcessActions;
  exec: Pick<ExecutionActions, 'createPtyExecutionForProcess'>;
  tmuxPanes: Pick<TmuxPanes, 'adopt'>;
  moveProcessToDesktop(processId: string, toDesktopId: string): boolean;
  /** The blocks that hold a daemon process (inline-pty-ends.ts). */
  openBlocksHolding(sessionId: string): { executionId: string; ownerId: string }[];
}

export function createDesktopPlacement(deps: DesktopPlacementDeps) {
  const { ctx, membership, panes, core, proc, exec, tmuxPanes, moveProcessToDesktop, openBlocksHolding } = deps;
  const { setForeground } = ctx;
  const { splitWith } = panes;

  /**
   * The dock is a drawer for the processes that are NOT panes. Docking one (here, from the daemon,
   * or from another window) takes it out of the pane tree. Undocking one adds no pane: whoever
   * undocked it says where it shows (a dock card's click brings it to the front; tileProcess and a
   * tmux split lay it out). Neither changes its place in the desktop's process list, which is the
   * user's order, here or on the daemon (SetPlacement).
   */
  function onPlacement(desktopId: string, processId: string, kind: 'drawer' | 'pane', origin: 'local' | 'applied') {
    if (kind !== 'drawer') return;
    // The front goes to a neighbouring pane first, so the rest of the layout stays on screen.
    // The stored tree, not the drawn one: the dock already prunes this process from what is drawn.
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    const shown = leaves(d?.paneLayout?.root).filter((id) => d?.processes.some((p) => p.id === id));
    const at = shown.indexOf(processId);
    // A process shown alone, outside the tree, has no neighbour there: the ordinary rule picks.
    if (d?.foregroundProcessId === processId && shown.length >= 2 && at >= 0) {
      const next = shown[at > 0 ? at - 1 : 1];
      if (next && next !== processId) setForeground(desktopId, next);
    }
    panes.forgetProcess(desktopId, processId);
    // Whatever docked it here: the header, the rail's menu, a column move asked for by a window call.
    if (origin === 'local') keepFrontOffDock(desktopId);
  }

  /**
   * A docked process is not what its desktop shows while anything undocked is there to show: hands the
   * front to the process that would take it if the docked one left (successorForegroundProcessId).
   * With everything docked the front stays, so the desktop keeps something to type into.
   *
   * For a placement another client made, desktop-sync.ts asks once ALL the rows of a change are
   * applied: asked row by row, the front would hop along a desktop whose processes are all docked.
   */
  function keepFrontOffDock(desktopId: string) {
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    const front = d?.foregroundProcessId;
    if (!d || !front || !dockStore.isDocked(desktopId, front)) return;
    const next = successorForegroundProcessId(d.processes, front, dockedOn(desktopId));
    if (next === front) return;
    setForeground(desktopId, next);
    const shown = d.processes.find((p) => p.id === next);
    if (shown?.sessionId) environmentStore.refresh(shown.sessionId);
  }

  /**
   * Shows a process as a pane beside what is in front, taking it off the dock first. With nothing
   * else in front — or past the pane limit — it takes the front instead, so it is on screen either way.
   */
  function tileProcess(desktopId: string, processId: string) {
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    if (!d?.processes.some((p) => p.id === processId)) return;
    paneTabs.unfold(desktopId, processId);
    if (dockStore.isDocked(desktopId, processId)) dockStore.undock(desktopId, processId);
    const now = ctx.getDesktops().find((x) => x.id === desktopId);
    const fg = now?.foregroundProcessId;
    // A docked front (everything else is on the dock) is not on screen to be beside.
    if (fg && fg !== processId && dockStore.isDocked(desktopId, fg)) {
      setForeground(desktopId, processId);
      return;
    }
    if (fg === processId) {
      // Alone in front: the process that would take the front from it comes in beside it.
      const partner = successorForegroundProcessId(now!.processes, processId, dockedOn(desktopId));
      if (partner && partner !== processId) splitWith(desktopId, partner);
      return;
    }
    if (!fg || !panes.addPane(desktopId, processId, fg, { dir: 'h' })) setForeground(desktopId, processId);
  }

  /**
   * A pane dropped on another (process-drag.svelte.ts): to the target's desktop first when it came
   * from another (`moveProcessToDesktop`, join-pane across windows), off the dock if it was there,
   * then split the target (`split`, desktop-panes `movePane` — tmux join-pane) or swap with it (null,
   * tmux swap-pane). The dropped pane takes the focus. True when the layout changed.
   */
  function dropProcessOnPane(fromDesktopId: string, processId: string, toDesktopId: string, targetId: string,
    split: SplitOptions | null): boolean {
    if (processId === targetId) return false;
    if (fromDesktopId !== toDesktopId && !moveProcessToDesktop(processId, toDesktopId)) return false;
    paneTabs.unfold(toDesktopId, processId);
    if (dockStore.isDocked(toDesktopId, processId)) dockStore.undock(toDesktopId, processId);
    const ok = split ? panes.movePane(toDesktopId, processId, targetId, split) : panes.swap(toDesktopId, processId, targetId);
    if (ok) setForeground(toDesktopId, processId);
    return ok;
  }

  /** Focus one pane of the layout: it becomes the foreground; the layout stays as it is. */
  function focusSplitPane(desktopId: string, processId: string) {
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    if (!d || !d.foregroundProcessId || d.foregroundProcessId === processId) return;
    if (desktopId === ctx.getActiveDesktopId()) core.stay();
    setForeground(desktopId, processId);
  }

  /** Whether a process is on `desktopId`'s dock, for the rules that pick who is in front (desktop-shared). */
  // Never handed the front: a docked process, or one folded into a pane as a tab (its pane is shown instead).
  const dockedOn = (desktopId: string) => (processId: string) =>
    dockStore.isDocked(desktopId, processId) || foldHost(desktopId, processId) !== null;

  /**
   * The pane a process is folded into, while that pane is on the desktop. A fold naming a pane that is gone (moved
   * by another window, merged into the CLI, not restored) hides nothing: the process is a pane of its own again.
   */
  function foldHost(desktopId: string, processId: string): string | null {
    const host = paneTabs.foldedHostOf(desktopId, processId);
    if (!host) return null;
    return ctx.getDesktops().find((d) => d.id === desktopId)?.processes.some((p) => p.id === host) ? host : null;
  }

  /**
   * A browser page or viewer opened beside a pane that is a tab group joins it as a tab, in front, rather than
   * splitting it: the pane already shows its views one at a time. Beside a plain pane it is a pane, as always.
   */
  function joinTabGroup(desktopId: string, beside: string, processId: string): boolean {
    const type = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.type;
    if (type !== 'browser' && type !== 'viewer') return false;
    if (!paneTabs.hasTabs(desktopId, beside)) return false;
    paneTabs.fold(desktopId, beside, processId, { select: true });
    return true;
  }

  /**
   * Bring forward whatever raised a notification: switch to its desktop, and bring its process to
   * the front the way clicking its tab or dock card does. Takes a target resolved just now —
   * resolution happens when the action is shown, never when the notification was raised.
   */
  function focusNotificationTarget(target: Extract<NotificationTarget, { kind: 'focus' }>): void {
    if (!ctx.getDesktops().some((d) => d.id === target.desktopId)) return;
    core.setActiveDesktop(target.desktopId);
    if (target.processId) goToProcess(target.desktopId, target.processId);
  }

  /** The user goes to a process. A pane behind another one's zoom shows again, as in tmux, or they would see nothing. */
  function goToProcess(desktopId: string, processId: string): void {
    if (desktopId === ctx.getActiveDesktopId()) core.stay();
    agentProcesses.dropRestoredFront(desktopId);
    // The stored layout, also while a process outside it is in front: its zoom comes back with it.
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const layout = desktop ? panes.layoutOf(desktop) : null;
    const pane = foldHost(desktopId, processId) ?? processId;
    if (layout?.zoomed && layout.zoomed !== pane && hasPane(layout, pane)) panes.zoom(desktopId, layout.zoomed);
    proc.foregroundProcess(desktopId, processId);
  }

  /** The user goes to a terminal itself: its desktop, its process, and its own tab when its pane shows another one. */
  function goToTerminal(desktopId: string, processId: string): void {
    core.setActiveDesktop(desktopId);
    if (!foldHost(desktopId, processId)) paneTabs.select(desktopId, processId, CLI_TAB);
    goToProcess(desktopId, processId);
  }

  /**
   * Shows a running terminal no desktop shows as a tile on `desktopId` (tmux, `bctl desktop
   * place`). One a block already holds — a terminal put back into a main panel — is brought to the
   * front where it is: a tile for it as well would attach twice and take the block's stream.
   */
  function adoptTerminal(desktopId: string, pane: Parameters<typeof tmuxPanes.adopt>[1], source?: DesktopProcess['source']) {
    const held = pane?.processId ? openBlocksHolding(pane.processId)[0] : undefined;
    const owner = held ? membership.ownerOf(held.ownerId) : undefined;
    if (owner) {
      proc.foregroundProcess(owner.desktopId, held!.ownerId);
      return true;
    }
    return tmuxPanes.adopt(desktopId, pane, source);
  }

  /**
   * Shows a running terminal no desktop shows in `desktopId`'s main panel — an inline block in the
   * transcript of a shell on the terminal's own session manager (the dock's Unplaced "Show"). False
   * when the desktop has no such shell; the caller then shows it as a tile.
   */
  function showTerminalInline(desktopId: string, t: { processId: string; sessionManagerId: string; command: string; args: string[] }): boolean {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const shells = desktop?.processes.filter((p) => p.type === 'powershell' && p.sessionManagerId === t.sessionManagerId) ?? [];
    const shell = shells.find((p) => p.id === desktop?.foregroundProcessId) ?? shells[0];
    if (!desktop || !shell) return false;
    if (openBlocksHolding(t.processId).length > 0) return false;
    const executionId = exec.createPtyExecutionForProcess(shell.id, [t.command, ...t.args].join(' ').trim() || 'terminal', {
      command: t.command, args: t.args, attachSessionId: t.processId, sessionManagerId: t.sessionManagerId
    });
    if (!executionId) return false;
    proc.foregroundProcess(desktopId, shell.id);
    flushSync();
    return true;
  }

  /** A browser panel is a `browser` process: this layout is where panels are. */
  function hostBrowserPanels(): () => void {
    return browserPanelStore.start({
      activeDesktop: () => ctx.getActiveDesktopId(),
      desktopOf: (panelId) => ctx.getDesktops().find((d) => d.processes.some((p) => p.id === panelId))?.id ?? null,
      panelIdsOn: (desktopId) =>
        ctx.getDesktops().find((d) => d.id === desktopId)?.processes.filter((p) => p.type === 'browser').map((p) => p.id) ?? [],
      add: (desktopId, panel, opts) =>
        void proc.addBrowserProcess(desktopId, { id: panel.id, url: panel.url, name: panelLabel(panel.url, panel.title) }, opts),
      update: (panelId, change) => proc.updateBrowserProcess(panelId, change),
      remove: (panelId) => {
        const d = ctx.getDesktops().find((x) => x.processes.some((p) => p.id === panelId));
        if (d) proc.killProcess(d.id, panelId);
      },
      focus: (panelId) => {
        const d = ctx.getDesktops().find((x) => x.processes.some((p) => p.id === panelId));
        // Off the dock too, if it was there (foregroundProcess).
        if (d) proc.foregroundProcess(d.id, panelId);
      },
      tile: (panelId) => {
        const d = ctx.getDesktops().find((x) => x.processes.some((p) => p.id === panelId));
        if (d) tileProcess(d.id, panelId);
      },
      dock: (panelId) => {
        const d = ctx.getDesktops().find((x) => x.processes.some((p) => p.id === panelId));
        // A script's dock (bctl browser): the panel goes to the drawer, which stays as the user left it.
        if (d) proc.dockProcess(d.id, panelId, { reveal: false });
      }
    });
  }

  return {
    onPlacement, keepFrontOffDock, tileProcess, dropProcessOnPane, focusSplitPane, dockedOn, foldHost, joinTabGroup,
    focusNotificationTarget, goToProcess, goToTerminal, adoptTerminal, showTerminalInline, hostBrowserPanels
  };
}
