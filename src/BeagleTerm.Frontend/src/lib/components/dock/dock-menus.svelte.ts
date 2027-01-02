import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { dockStore } from '$lib/stores/dock.svelte';
import { processTitle } from '$lib/stores/process-title';
import { messagesMenuItem, terminalIdsOf } from '$lib/stores/terminal-marks';
import type { ContextMenuItem } from '../ContextMenu.svelte';
import {
  DOCK_COLUMN_LABEL,
  DOCK_VIEWS,
  DOCK_VIEW_LABEL,
  MAX_DOCK_COLUMNS,
  isViewColumn,
  type DockColumn,
  type DockColumnType
} from '$lib/utils/dock-columns';
import { clearActionFor } from '$lib/stores/process-clear';
import type { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
import type { WorkEntry } from '$lib/stores/work-items.svelte';
import { dockWork } from '$lib/stores/dock-work.svelte';
import { removeWork, routeTo, showTerminal, stopWork } from '$lib/stores/work-actions';
import { itemLines, itemState, type WorkView } from '$lib/utils/work-items';
import { isWorkColumn } from '$lib/utils/work-columns';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { openTerminalAsChat } from '$lib/stores/claude-handover';
import { notificationStore } from '$lib/stores/notifications.svelte';

/** What the dock's menus offer: its own, a column's, a docked process's and that of work in the background. */
export function createDockMenus(dock: {
  readonly desktop: Desktop;
  readonly columns: readonly DockColumn[];
  /** All background work, and what of it the dock has to draw. */
  readonly work: readonly WorkEntry[];
  readonly workNow: readonly WorkEntry[];
  readonly taskCount: number;
  readonly tasksDrawn: boolean;
  /** Docked processes in no drawn column, and everything hidden. */
  readonly undrawnCount: number;
  readonly hiddenCount: number;
  openOutput: (workId: string) => void;
  undockToFront: (proc: DesktopProcess) => void;
  shutDown: (proc: DesktopProcess) => void;
}, overlayManager: ReturnType<typeof getOverlayManager>) {
  /** "Open as chat panel": the daemon moves the terminal's Claude conversation into a /claude chat beside it. */
  async function openAsChat(proc: DesktopProcess, terminalId: string) {
    await openTerminalAsChat({ processId: terminalId, sessionManagerId: proc.sessionManagerId }, {
      confirm: (question) => confirm(question),
      open: (chatProcessId, sessionManagerId) => {
        overlayManager?.getOrCreateOverlay(dock.desktop.id).openChat('claude',
          { attachProcessId: chatProcessId, ...(sessionManagerId ? { sessionManagerId } : {}) },
          { ownerProcessId: proc.id });
      },
      notify: (message) => notificationStore.showToast('Could not open Claude as a chat', message, 'error')
    });
  }

  function workMenu(e: WorkEntry): ContextMenuItem[] {
    const { commandKey, running } = e.item;
    const why = e.source === 'terminal' && !routeTo(e) ? { disabled: true, title: 'This window is not connected to its host' } : {};
    const now = dockStore.itemView(e.item);
    const other: WorkView = now === 'mini' ? 'icon' : 'mini';
    return [
      ...(e.source !== 'terminal' ? [{ label: 'Open its output', testId: 'dock-work-open', action: () => { dock.openOutput(e.item.id); } }]
        : e.process.usePty ? [{ label: 'Show on this desktop', testId: 'dock-work-show', action: () => showTerminal(dock.desktop.id, e) }] : []),
      ...(commandKey ? [{ label: `Always show ${commandKey} as ${other === 'mini' ? 'a mini' : 'an icon'}`, testId: 'dock-work-view',
        action: () => dockStore.setItemView(commandKey, other) }] : []),
      running ? { label: e.source === 'terminal' ? 'End…' : 'Stop', testId: 'dock-work-stop', action: () => stopWork(e), ...why }
        : { label: 'Remove', testId: 'dock-work-remove', action: () => removeWork(e) }
    ];
  }

  const finishedWork = $derived(dockWork.finished(dock.work));
  /** Finished work the dock's menu lists; the rest is cleared with it. */
  const FINISHED_LISTED = 8;

  function backgroundMenu(): ContextMenuItem[] {
    const running = dock.work.filter((e) => e.source !== 'terminal' && e.item.running);
    const items: ContextMenuItem[] = [
      ...(dock.workNow.length > 0 || dockStore.workHidden ? [{
        label: dockStore.workHidden ? 'Show background work' : 'Hide background work', testId: 'dock-menu-work',
        action: () => dockStore.setWorkHidden(!dockStore.workHidden)
      }] : []),
      ...(dock.taskCount > 0 ? [{ label: dock.tasksDrawn ? 'Hide the Tasks column' : 'Show the Tasks column', testId: 'dock-menu-tasks',
        action: () => dockStore.setTasksColumn(dock.tasksDrawn ? 'hidden' : 'shown') }] : []),
      ...(running.length > 1 ? [{ label: `Stop all ${running.length} background jobs`, testId: 'dock-menu-stop-all',
        action: () => running.forEach(stopWork) }] : []),
      ...finishedWork.slice(0, FINISHED_LISTED).map((e) => {
        const line = itemLines(e.item, 'mini');
        return { label: `${line.about ? `${line.lead}: ${line.about}` : line.lead} (${itemState(e.item, 0)})`, title: e.item.commandLine,
          testId: 'dock-menu-finished', action: () => { dock.openOutput(e.item.id); } };
      }),
      ...(finishedWork.length > 0 ? [{ label: `Clear finished (${finishedWork.length})`, testId: 'dock-menu-clear-finished',
        action: () => finishedWork.forEach(removeWork) }] : [])
    ];
    return items.map((item, i) => (i === 0 ? { ...item, separatorBefore: true } : item));
  }

  function columnName(c: DockColumn, i: number): string {
    if (isViewColumn(c.id)) return isWorkColumn(c.id) ? 'Background' : c.type === 'compact' ? 'Icons' : 'Minis';
    // Its place among the desktop's columns, the same while another is closed.
    const at = dock.columns.findIndex((x) => x.id === c.id);
    return dock.columns.length > 1 ? `${DOCK_COLUMN_LABEL[c.type]} ${(at < 0 ? i : at) + 1}` : DOCK_COLUMN_LABEL[c.type];
  }

  /** A tile's menu: move it to another column (the keyboard and touch way), bring it back, end it. */
  function tileMenu(proc: DesktopProcess): ContextMenuItem[] {
    const here = dockStore.columnOf(dock.desktop.id, proc.id);
    // A view draws every column as one: moving between them would show nothing.
    const movable = dockStore.view === 'both';
    const items: ContextMenuItem[] = dock.columns
      .map((c, i) => ({ c, i }))
      .filter(({ c }) => movable && c.id !== here)
      .map(({ c, i }) => ({
        label: `Move to ${columnName(c, i)}`,
        testId: `dock-move-to-${c.id}`,
        action: () => dockStore.moveToColumn(dock.desktop.id, proc.id, c.id)
      }));
    if (movable && dock.columns.length < MAX_DOCK_COLUMNS) {
      for (const type of ['preview', 'compact'] as DockColumnType[]) {
        items.push({
          label: `Move to a new ${DOCK_COLUMN_LABEL[type]} column`,
          testId: `dock-move-to-new-${type}`,
          action: () => {
            const id = dockStore.addColumn(dock.desktop.id, type);
            if (id) dockStore.moveToColumn(dock.desktop.id, proc.id, id);
          }
        });
      }
    }
    items.push({ label: 'Bring to front', testId: 'dock-tile-restore', action: () => dock.undockToFront(proc) });
    // A terminal the daemon says runs Claude Code: continue its conversation as a /claude chat. The daemon decides
    // whether it may (not mid-turn; background work only once the user saw what stops) and ends the CLI itself.
    for (const terminalId of terminalIdsOf(proc)) {
      if (processActivity.get(terminalId)?.agent !== 'claude') continue;
      items.push({ label: 'Open as chat panel', testId: 'dock-open-as-chat', action: () => { void openAsChat(proc, terminalId); } });
    }
    const clear = clearActionFor(dock.desktop.id, proc.id);
    if (clear) items.push({ label: clear.label, testId: 'dock-clear', action: clear.run });
    else items.push({ label: 'Shut down…', testId: 'dock-shutdown', action: () => dock.shutDown(proc) });
    const card = () => document.querySelector<HTMLElement>(`[data-testid="dock-card"][data-process-id="${CSS.escape(proc.id)}"] > .dock-open`);
    return [...messagesMenuItem(terminalIdsOf(proc), processTitle(proc), card), ...items];
  }

  /** A column's menu: its type, its place, a new column, collapse, and removing it. */
  function columnMenu(c: DockColumn, at: number): ContextMenuItem[] {
    const items: ContextMenuItem[] = [];
    const hide = { label: 'Hide this column', testId: 'dock-column-menu-hide', action: () => dockStore.hideColumn(dock.desktop.id, c.id) };
    if (isViewColumn(c.id)) return [hide];
    const i = Math.max(at, dock.columns.findIndex((x) => x.id === c.id));
    for (const type of ['preview', 'compact'] as DockColumnType[]) {
      if (type !== c.type) {
        items.push({ label: `Show as ${DOCK_COLUMN_LABEL[type]}`, testId: `dock-column-type-${type}`,
          action: () => dockStore.setColumnType(dock.desktop.id, c.id, type) });
      }
    }
    if (i > 0) items.push({ label: 'Move column left', testId: 'dock-column-left', action: () => dockStore.moveColumn(dock.desktop.id, c.id, -1) });
    if (i < dock.columns.length - 1) items.push({ label: 'Move column right', testId: 'dock-column-right', action: () => dockStore.moveColumn(dock.desktop.id, c.id, 1) });
    if (dock.columns.length < MAX_DOCK_COLUMNS) {
      items.push({ label: 'Add a Preview column', testId: 'dock-column-add-preview', action: () => dockStore.addColumn(dock.desktop.id, 'preview') });
      items.push({ label: 'Add a Compact column', testId: 'dock-column-add-compact', action: () => dockStore.addColumn(dock.desktop.id, 'compact') });
    }
    items.push(hide);
    items.push({
      label: dockStore.isColumnCollapsed(c.id) ? 'Expand column' : 'Collapse column to a strip',
      action: () => dockStore.setColumnCollapsed(c.id, !dockStore.isColumnCollapsed(c.id))
    });
    if (dock.columns.length > 1) {
      items.push({
        label: i === 0 ? 'Remove column (its terminals move to the next)' : 'Remove column (its terminals move to the first)',
        testId: 'dock-column-remove',
        action: () => dockStore.removeColumn(dock.desktop.id, c.id)
      });
    }
    return items;
  }

  /** The dock's own menu: what it shows, and putting it away. The column heads speak only for their column. */
  function dockMenu(): ContextMenuItem[] {
    return [
      ...DOCK_VIEWS.map((v) => ({
        label: `${dockStore.view === v && dock.undrawnCount === 0 ? '✓ ' : ''}${DOCK_VIEW_LABEL[v]}`,
        testId: `dock-view-${v}`,
        action: () => dockStore.setView(v)
      })),
      ...(dock.hiddenCount > 0 ? [{ label: `Show the ${dock.hiddenCount} hidden`, testId: 'dock-show-hidden', action: () => dockStore.showHidden(dock.desktop.id) }] : []),
      ...backgroundMenu()
    ];
  }

  return { workMenu, tileMenu, columnMenu, dockMenu, columnName };
}
