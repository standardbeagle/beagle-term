/**
 * Changes ANOTHER client made (a CLI on some host, another window), announced by the daemon
 * as desktop.changed and applied here by desktop-sync.ts. None of these sends anything: the
 * daemon already holds the change, and sending it back would echo it.
 */
import { type DesktopContext, type DesktopCloseSummary, fallbackForegroundProcessId } from './desktop-shared';
import type { DesktopRestore } from './desktop-restore';
import type { DesktopPanes } from './desktop-panes';
import { withOneConsole } from './desktop-process-rows';
import type { DesktopCore } from './desktop-core.svelte';
import type { ProcessActions } from './process-state.svelte';
import type { Desktop } from '$lib/types/desktop';
import { flushSync } from 'svelte';
import { consoleStore, type ConsoleRow } from '$lib/stores/console.svelte';
import { paneTabs } from './pane-tabs.svelte';

const sameWords = (a: readonly string[], b: readonly string[]) => a.length === b.length && a.every((word, i) => word === b[i]);

export interface DesktopRemoteChangesDeps {
  ctx: DesktopContext;
  panes: Pick<DesktopPanes, 'forgetProcess'>;
  core: DesktopCore;
  proc: Pick<ProcessActions, 'foregroundProcess'>;
  restore: Pick<DesktopRestore, 'noteChangedElsewhere' | 'movedOffTabs' | 'bringBackDesktopPty'>;
  /** The tabs as another client left them. Unlike `ctx.setDesktops`, the rail's graph is not synced. */
  replaceDesktops(desktops: Desktop[]): void;
  dockedOn(desktopId: string): (processId: string) => boolean;
  keepFrontOffDock(desktopId: string): void;
  rememberClosed(id: string, desktop: Desktop | undefined): void;
  forgetEndedDesktop(id: string, desktop: Desktop | undefined): void;
}

export function createDesktopRemoteChanges(deps: DesktopRemoteChangesDeps) {
  const { ctx, panes, core, proc, restore, replaceDesktops, dockedOn, keepFrontOffDock, rememberClosed, forgetEndedDesktop } = deps;
  const { updateDesktop } = ctx;

  return {
    rename(id: string, name: string) {
      flushSync(() => updateDesktop(id, (d) => (d.name === name ? d : { ...d, name })));
    },
    /** The desktop's home machine as its daemon stored it (set by its first terminal, or by the user). */
    setHomeHost(id: string, homeHostKey: string) {
      updateDesktop(id, (d) => (d.homeHostKey === homeHostKey ? d : { ...d, homeHostKey }));
    },
    /**
     * The user pressed Start on a waiting terminal, here or in another window: each window that shows it runs its one start,
     * and the daemon gives them all the same process. Nothing when it is not waiting here (any more),
     * or when the command is another than the one the tile shows: the user has not seen that one.
     */
    startWaiting(processId: string, command: string, args: string[]) {
      const on = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId && p.waiting && sameWords(p.waiting, [command, ...args])));
      if (!on) return;
      flushSync(() => ctx.updateProcess(on.id, processId, ({ waiting: _, ...p }) => ({ ...p, command, args })));
      void restore.bringBackDesktopPty(on.id, processId);
    },
    /** Opens a daemon's desktop as a tab, without activating it. */
    open(id: string, records: unknown[]) {
      restore.noteChangedElsewhere(id);
      ctx.renderReattachedDesktop(id, records as any[], { activate: false });
    },
    /** A tab closed (or, with no `detached`, ended) elsewhere stops being a tab here; its sessions are not touched. */
    dropTab(id: string, detached: { name: string; detachedAt: string; processCount: number; closeSummary?: DesktopCloseSummary | null } | null) {
      // The window's last tab went elsewhere: the window makes its own replacement. No daemon
      // does any more — each sees only its own host's desktops (see core.forgetDesktop).
      if (ctx.getDesktops().length === 1 && ctx.getDesktops()[0].id === id) core.createDesktop();
      const idx = ctx.getDesktops().findIndex((d) => d.id === id);
      if (!detached) forgetEndedDesktop(id, ctx.getDesktops()[idx]);
      else if (idx !== -1) {
        rememberClosed(id, ctx.getDesktops()[idx]);
        restore.noteChangedElsewhere(id);
      }
      flushSync(() => {
        if (idx !== -1) {
          const updated = ctx.getDesktops().filter((d) => d.id !== id);
          if (ctx.getActiveDesktopId() === id) ctx.setActiveDesktopId(updated[Math.min(idx, updated.length - 1)].id);
          replaceDesktops(updated);
        }
        const others = ctx.getDetachedDesktops().filter((d) => d.id !== id);
        ctx.setDetachedDesktops(detached ? [...others, { id, ...detached, closeSummary: detached.closeSummary ?? null }] : others);
      });
    },
    /** A process moved to a desktop that is no tab here: off its tab. Nothing it runs is touched. */
    leaveProcess(processId: string) {
      const from = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId));
      if (!from) return;
      restore.movedOffTabs(processId);
      panes.forgetProcess(from.id, processId);
      paneTabs.processLeft(from.id, processId);
      flushSync(() => updateDesktop(from.id, (d) => {
        const processes = d.processes.filter((p) => p.id !== processId);
        const fg = d.foregroundProcessId === processId ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
        return { ...d, processes, foregroundProcessId: fg };
      }));
    },
    /**
     * What a daemon's rows say of a desktop's console. Taken only when this page holds all its shells already: a daemon
     * updated under the page made them the console's. A machine another window added is met at the next restore.
     */
    matchConsole(desktopId: string, rows: readonly ConsoleRow[]) {
      const cli = rows.find((r) => r.role === 'cli');
      const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
      if (!cli?.console || !desktop?.processes.some((p) => p.id === cli.id)) return;
      if (!rows.every((r) => r.role !== 'machine-shell' || consoleStore.shellInfo(r.id))) return;
      consoleStore.applyRow(cli.id, cli.console);
      flushSync();
    },
    /**
     * A panel another window peeled out of its pane's tabs: the same view tile here, so both windows show the
     * same tabs. The front and the keyboard stay as they are.
     */
    addPanel(desktopId: string, row: { id: string; name?: string | null; command?: string | null; sessionKey?: string | null }) {
      if (!row.command || ctx.getDesktops().some((d) => d.processes.some((p) => p.id === row.id))) return;
      flushSync(() => updateDesktop(desktopId, (d) => ({
        ...d,
        processes: [...d.processes, {
          id: row.id, sessionId: undefined, type: 'panel' as const, name: row.name ?? 'Panel', command: row.command!,
          state: 'running' as const, startedAt: new Date().toISOString(),
          ...(row.sessionKey ? { panelHostProcessId: row.sessionKey } : {})
        }]
      })));
    },
    /** A panel tile another window put back or closed: gone here too. Nothing it showed is touched. */
    removePanel(processId: string) {
      const at = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId && p.type === 'panel'));
      if (!at) return;
      panes.forgetProcess(at.id, processId);
      flushSync(() => updateDesktop(at.id, (d) => {
        const processes = d.processes.filter((p) => p.id !== processId);
        const foregroundProcessId = d.foregroundProcessId === processId
          ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
        return { ...d, processes, foregroundProcessId };
      }));
    },
    /** A process moved to another desktop: the same process (same session), another tab. */
    relocateProcess(processId: string, toDesktopId: string): boolean {
      const from = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId));
      const to = ctx.getDesktops().find((d) => d.id === toDesktopId);
      if (!from || !to || from.id === to.id) return false;
      // A console does not move; an older daemon that moved one is listed again.
      if (from.processes.some((p) => p.id === processId && p.type === 'powershell')) return false;
      const moving = from.processes.find((p) => p.id === processId)!;
      // It leaves the source desktop's pane layout (and any tabs) the way a closed process does.
      panes.forgetProcess(from.id, processId);
      paneTabs.processLeft(from.id, processId);
      flushSync(() => {
        replaceDesktops(ctx.getDesktops().map((d) => {
          if (d.id === from.id) {
            const processes = withOneConsole(d.processes.filter((p) => p.id !== processId));
            const fg = d.foregroundProcessId === processId ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
            return { ...d, processes, foregroundProcessId: fg };
          }
          if (d.id === to.id) {
            return { ...d, processes: withOneConsole([...d.processes, moving]), foregroundProcessId: d.foregroundProcessId ?? moving.id };
          }
          return d;
        }));
      });
      return true;
    },
    /** After all the placements of a change are applied: the front is not a docked process (keepFrontOffDock). */
    settlePlacements(desktopId: string) {
      flushSync(() => keepFrontOffDock(desktopId));
    },
    /** Brings a desktop (and one of its processes) forward. The caller decides whether it may. */
    focus(desktopId: string, processId?: string) {
      if (!ctx.getDesktops().some((d) => d.id === desktopId)) return;
      core.setActiveDesktop(desktopId);
      if (processId) proc.foregroundProcess(desktopId, processId);
    }
  };
}
