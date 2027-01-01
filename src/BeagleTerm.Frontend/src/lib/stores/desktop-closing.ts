/**
 * A desktop that stops being a tab: detached with its work running, or shut down with everything the page held for it.
 */
import type { DesktopContext, DesktopCloseSummary } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { DesktopRestore } from './desktop-restore';
import type { DesktopCore } from './desktop-core.svelte';
import { attentionStore } from '$lib/stores/attention.svelte';
import type { Desktop } from '$lib/types/desktop';
import { widgetPanelStore } from './widget-panels.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { restoreStatus } from './restore-status.svelte';
import { tryRequest } from './rpc';
import { noteDesktopEdit } from './desktop-edits';
import type { ShutdownFailure, ShutdownOptions, ShutdownResult } from '$lib/utils/desktop-shutdown';
import { ownEditId } from './layout-commands';
import { dockStore } from './dock.svelte';
import { taskOrderStore } from './task-order.svelte';
import { taskStore } from './tasks.svelte';
import { railSources } from './rail-sources';

export interface DesktopClosingDeps {
  ctx: DesktopContext;
  membership: DesktopMembership;
  core: DesktopCore;
  restore: Pick<DesktopRestore, 'rememberDetached' | 'forgetDesktop' | 'shutdownBindings'>;
  /** Forgets everything the page holds for a process that is gone. */
  retireProcessRuntime(processId: string): void;
}

export function createDesktopClosing(deps: DesktopClosingDeps) {
  const { ctx, membership, core, restore, retireProcessRuntime } = deps;
  const { clearDesktopUnread } = ctx;

  /**
   * Detaches a desktop: the tab goes, the work stays (see `core.closeDesktop`). What this page
   * still holds for it — process state, session managers, inline PTY bindings — is remembered
   * so a reattach in this page rebinds to it instead of bootstrapping a second copy on top.
   *
   * Its attention bookkeeping goes with the tab: a pending prompt on a desktop that is not a tab
   * could light nothing but the OS, and clearing is keyed on activating the tab it no longer has.
   * The chat raises it again the moment the desktop is back and still blocked.
   */
  function closeDesktop(id: string, closeSummary?: DesktopCloseSummary) {
    const desktop = ctx.getDesktops().find((d) => d.id === id);
    // What was running there, from the rail's children (B6a), whichever path closed it: the row,
    // a key, the menu or a window command. Computed before the desktop leaves the graph.
    const summary = closeSummary ?? (desktop ? railSources.closeSummaryOf(id) ?? undefined : undefined);
    rememberClosed(id, desktop);
    core.closeDesktop(id, summary);
    if (desktop) railSources.noteClosed({ id, name: desktop.name, summary: summary ?? null });
  }

  /** What a tab leaves behind when its desktop is detached, by this window or another one. */
  function rememberClosed(id: string, desktop: Desktop | undefined) {
    if (desktop) {
      // A reattach checks its tiles again; until then a report's Retry would find none of them.
      for (const p of desktop.processes) restoreStatus.clearVerifyFailureOf(p.id);
      restore.rememberDetached(desktop);
      membership.rememberDetached(desktop);
    }
    attentionStore.forgetDesktop(id);
    // Unread is a TAB badge, and the tab is gone; output while detached never counts (see
    // appendOutputToExecution). The dock and the split stay: they are how the desktop is shown,
    // and a reattach brings back the same processes under the same ids.
    clearDesktopUnread(id);
  }

  /** Forgets a desktop's split preference, in this page and in the browser profile. */
  function forgetSplitPref(desktopId: string) {
    try { localStorage.removeItem('beagle.split.' + desktopId); } catch { /* best effort */ }
  }

  /** What this page holds for a desktop that is gone, whichever window ended it. The tab itself is the caller's. */
  function forgetEndedDesktop(id: string, desktop: Desktop | undefined) {
    widgetPanelStore.closeDesktop(id);
    // A detached one's too: a page nobody can reach would stay open and watched.
    // Not one that was moved to another desktop since this one was closed: it runs on there.
    const elsewhere = new Set(ctx.getDesktops().filter((d) => d.id !== id).flatMap((d) => d.processes.map((p) => p.id)));
    const processIds = (desktop ? desktop.processes.map((p) => p.id) : membership.detachedProcessIds(id))
      .filter((pid) => !elsewhere.has(pid));
    browserPanelStore.closeDesktop(processIds);
    // Nothing on this desktop can wait on the user any more, so its attention bookkeeping goes
    // too — otherwise a pending prompt on a forgotten desktop keeps the taskbar flashing.
    attentionStore.forgetDesktop(id);
    // Everything else the page keyed by this desktop: its dock rail (persisted, so it used to be
    // written back on every save for a desktop that no longer exists), its tab badge, its split.
    dockStore.forgetDesktop(id);
    taskOrderStore.forgetDesktop(id);
    clearDesktopUnread(id);
    forgetSplitPref(id);
    // Its processes are gone, tab or detached: so is everything the page held for them. A shut
    // down desktop used to leave every process's transcript, routes and terminal bindings behind.
    for (const processId of processIds) retireProcessRuntime(processId);
    restore.forgetDesktop(id);
    taskStore.forgetDesktop(id);
    membership.forgetDetached(id);
  }

  /**
   * Ends everything a desktop is running, then forgets it. The irreversible counterpart to
   * detaching.
   *
   * The backend resolves persisted owners even after a reload. Keep both lists unchanged until
   * it confirms the stops and the layout deletion; a timeout is not proof that work has ended.
   *
   * `forget` is the user-confirmed escape from that safety, for exactly the records it names: an
   * unreachable host fails every retry after the full connect deadline. Asking, and saying why a
   * desktop was kept, are the caller's (`desktop-shutdowns.svelte.ts`).
   */
  async function shutdownDesktop(id: string, options: ShutdownOptions = {}): Promise<ShutdownResult> {
    const desktop = ctx.getDesktops().find((d) => d.id === id);
    const bindings = desktop
      ? desktop.processes.map((p) => ({ id: p.id, sessionId: p.sessionId, sessionManagerId: p.sessionManagerId }))
      : restore.shutdownBindings(id);
    const outcome = await tryRequest('desktop:shutdown', { id, bindings, ...options, originRequestId: ownEditId() });
    if (!outcome.ok) {
      const said = (outcome.error.payload ?? {}) as { code?: string; failures?: ShutdownFailure[] };
      return { ok: false, code: said.code ?? 'failed', message: outcome.error.message, failures: said.failures ?? [] };
    }
    forgetEndedDesktop(id, desktop);
    core.forgetDesktop(id);
    noteDesktopEdit({ kind: 'gone', id });
    return { ok: true };
  }

  return { closeDesktop, rememberClosed, forgetEndedDesktop, shutdownDesktop };
}
