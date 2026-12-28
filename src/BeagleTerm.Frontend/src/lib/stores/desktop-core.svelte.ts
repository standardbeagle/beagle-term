/**
 * Desktop core store — desktop CRUD, persistence, and desktop-level derived state.
 *
 * This is a sub-store of the desktop facade. It receives shared state accessors
 * via the context object and must not own any $state signals directly.
 */
import { centerFocus } from './center-focus.svelte';
import { userOpened } from './user-open';
import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { noteDesktopEdit } from './desktop-edits';
import { ownEditId, sendLayoutCommand } from './layout-commands';
import { given } from './given.svelte';
import { isUnconfirmed, mintGivenId } from './given-list.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { paneTabs } from '$lib/stores/pane-tabs.svelte';
import { reattachFailures } from '$lib/stores/reattach-failures.svelte';
import { getConnectionKind } from '$lib/utils/source';
import type { Desktop } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import type { DesktopContext, DesktopCloseSummary } from './desktop-shared';
import { outcomeAlerts } from '../utils/run-outcome';

// --- Desktop construction ---

function nextDesktopName(desktops: { name: string }[]): string {
  const existingNames = new Set(desktops.map((d) => d.name));
  let n = desktops.length + 1;
  while (existingNames.has(`Desktop ${n}`)) n++;
  return `Desktop ${n}`;
}

export function makeDesktop(name: string): Desktop {
  return {
    id: crypto.randomUUID(),
    name,
    processes: [],
    foregroundProcessId: null,
    outputStream: [],
    createdAt: new Date().toISOString()
  };
}

export function createDesktopCore(ctx: DesktopContext) {
  /**
   * Thin renderer: the backend LayoutService owns desktop existence, ordering,
   * names, and the active desktop. The desktop CRUD functions below issue intent
   * COMMANDS and do not mutate `desktops`/`activeDesktopId` locally — the
   * authoritative `desktop:layout` broadcast (applied by applyBackendLayout) is
   * the single writer of that structural state. This eliminates the old
   * snapshot-push (which clobbered restore on reload) and the frontend/backend
   * desktop-id divergence.
   *
   * persistDesktops() is retained as a no-op so legacy call sites keep compiling.
   */
  function persistDesktops() {
    /* no-op — layout is owned by the backend and pushed via desktop:layout */
  }

  function getDesktopSessionId(desktopId: string): string | null {
    const d = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!d?.foregroundProcessId) return null;
    return d.processes.find((p) => p.id === d.foregroundProcessId)?.sessionId ?? null;
  }

  // Mutations apply optimistically to the local render copy (synchronous, snappy)
  // and mirror a granular command to the authoritative backend LayoutService for
  // persistence. The backend's layout is rendered on load/restore; during a live
  // session the optimistic copy is the source of truth. Client-generated ids are
  // passed to the backend so the persisted layout matches exactly (no divergence).

  /**
   * @param host Connection URI of the host whose daemon should own the desktop; omitted = this
   * computer's. The backend remembers the owner, so no later command names it.
   * @param opts `byUser`: the user asked for it on that host (user-open.ts); not for one a host made itself.
   */
  function createDesktop(name?: string, host?: string, opts: { id?: string; activate?: boolean; byUser?: boolean } = {}): string {
    // A desktop a host made itself (tmux new-window) arrives with the host's id; it is already a tab
    // when a second notification for it arrives.
    if (opts.id && ctx.getDesktops().some((d) => d.id === opts.id)) return opts.id;
    const desktop = makeDesktop(name ?? nextDesktopName(ctx.getDesktops()));
    if (opts.id) desktop.id = opts.id;
    if (opts.activate !== false) wanted = null;
    flushSync(() => {
      ctx.setDesktops([...ctx.getDesktops(), desktop]);
      if (opts.activate !== false) ctx.setActiveDesktopId(desktop.id);
    });
    sendLayoutCommand('desktop:create', host
      ? { id: desktop.id, name: desktop.name, host, ...(opts.byUser ? userOpened() : {}) }
      : { id: desktop.id, name: desktop.name });
    return desktop.id;
  }

  /**
   * Closing a desktop DETACHES it: the tab goes away, everything else stays. Its processes,
   * attachments and layout are kept, its sessions go on running in the daemon, and it moves to
   * the reconnect list so it can be brought back.
   *
   * This used to delete the desktop, which left its sessions running with nothing pointing at
   * them — work you could neither see nor stop. Ending work is `shutdownDesktop`.
   */
  function closeDesktop(id: string, closeSummary?: DesktopCloseSummary) {
    const desktops = ctx.getDesktops();
    const idx = desktops.findIndex((d) => d.id === id);
    if (idx === -1) return;
    const detaching = desktops[idx];

    // The window always has a tab. Closing the last one stands up its replacement HERE and names
    // it to the backend, which would otherwise mint a replacement of its own — and nothing
    // consumes the desktop:layout broadcast that announces it, so the GUI was left with no
    // desktops and a stale active id (or, if it tolerated that, with an id the backend never
    // heard of).
    const replacement = desktops.length === 1
      ? makeDesktop(nextDesktopName([...desktops, ...ctx.getDetachedDesktops()]))
      : null;

    flushSync(() => {
      const updated = replacement ? [replacement] : desktops.filter((d) => d.id !== id);
      if (replacement) {
        ctx.setActiveDesktopId(replacement.id);
      } else if (ctx.getActiveDesktopId() === id && updated.length > 0) {
        const newIdx = Math.min(idx, updated.length - 1);
        ctx.setActiveDesktopId(updated[newIdx].id);
        send('desktop:setActive', { id: updated[newIdx].id });
      }
      ctx.setDesktops(updated);
      // Optimistic, like every other layout mutation here: the desktop:layout broadcast
      // reconciles it. Without this the tab vanishes and nothing appears to have become of it.
      ctx.setDetachedDesktops([
        ...(ctx.getDetachedDesktops().some((d) => d.id === id) ? ctx.getDetachedDesktops() : [
          ...ctx.getDetachedDesktops(),
          {
            id,
            name: detaching.name,
            detachedAt: new Date().toISOString(),
            processCount: detaching.processes.length,
            closeSummary: closeSummary ?? null
          }
        ])
      ]);
    });

    noteDesktopEdit({ kind: 'closed', id, at: new Date().toISOString() });
    sendLayoutCommand('desktop:close', {
      id,
      ...(replacement ? { replacementId: replacement.id, replacementName: replacement.name } : {}),
      ...(closeSummary ? { closeSummary } : {})
    });
  }

  /** The reopening desktop the user asked for last, and what was in front then. Going anywhere else ends the wish. */
  let wanted: { id: string; from: string | null; front: string | null; onShown?: () => void; keepKeyboard?: boolean } | null = null;
  /** The process in front of a desktop, the tab its pane shows, and how often the user picked a tab (away and back counts). */
  const frontOf = (id: string | null) => {
    const front = ctx.getDesktops().find((d) => d.id === id)?.foregroundProcessId;
    return id && front ? `${front}\n${paneTabs.active(id, front, paneTabs.tabsOf(id, front))}\n${paneTabs.picks()}` : null;
  };
  /** The user went to something on the desktop in front: one still reopening does not come forward. */
  const stay = () => { wanted = null; };

  /**
   * Brings a detached desktop back as a tab. The `desktop:reattached` reply supplies its contents
   * and is rendered by `renderRestoredLayout(..., { only })`, which is also what removes it from
   * the Detached list.
   *
   * The entry is NOT removed here. Until the reply arrives the desktop would otherwise be in
   * neither list, and the OverlayManager reads "in neither list" as "shut down" — it closed the
   * desktop's editor, viewer and backgrounded chats in the gap. So the entry is only marked
   * pending, which is also the "reattaching…" affordance the sidebar shows.
   *
   * `onShown` runs once its contents are on the page (to bring one of its terminals to the front); never on a failure, nor
   * when the user went elsewhere meanwhile. Asked again while it reopens, the last call's counts.
   * `keepKeyboard`: it comes to the front, and the keyboard stays where it is.
   */
  function reattachDesktop(id: string, onShown?: () => void, { keepKeyboard = false }: { keepKeyboard?: boolean } = {}) {
    const entry = ctx.getDetachedDesktops().find((d) => d.id === id);
    if (!entry) return;
    const from = ctx.getActiveDesktopId();
    wanted = { id, from, front: frontOf(from), onShown, keepKeyboard };
    if (entry.reattaching) return;
    flushSync(() => {
      reattachFailures.clear(id);
      setReattaching(id, true);
    });

    void tryRequest<{ id?: string; desktops?: unknown[] }>('desktop:reattach', { id, ...userOpened(), originRequestId: ownEditId() }, {
      resultTypes: ['desktop:reattached'],
      errorTypes: ['desktop:reattach:error']
    }).then((outcome) => {
      if (outcome.ok) {
        // OUR reply, by correlation id — every window on the shared instance receives the
        // `desktop:reattached` broadcast, and rendering it in each of them ran the reattach
        // bootstrap once per window. Only the window that asked renders it.
        // It comes to the front unless the user went to a desktop or a process, or asked for another desktop, meanwhile.
        // Closing the one in front brings another forward too, which is no visit.
        // Nor over a process or a tab that took the front since (a split, a new terminal, a file): the user may be typing in it.
        const activate = wanted?.id === id && wanted.from === ctx.getActiveDesktopId() && wanted.front === frontOf(wanted.from);
        const shown = wanted?.onShown;
        const keepKeyboard = wanted?.keepKeyboard;
        ctx.renderReattachedDesktop(id, outcome.value.desktops ?? [], { activate });
        // Back as a tab: its foreground takes the keyboard once it is on screen. The reply can still say it is closed.
        if (activate && ctx.getActiveDesktopId() === id) {
          if (!keepKeyboard) centerFocus.request(id);
          shown?.();
        }
        return;
      }
      // A silence timeout is not a failure REPORT, so nothing is deleted — but it is still a
      // failure the user is waiting on. It used to put the flag down and say nothing: the entry
      // reverted from "reattaching…" after ten seconds with no toast and no log line, and
      // clicking again just repeated it. The desktop may well still be detached, so the entry
      // stays and the message says as much.
      if (outcome.error.code !== 'backend') {
        flushSync(() => {
          setReattaching(id, false);
          reattachFailures.set(id, outcome.error.message);
        });
        notificationStore.showToast(
          'Could not confirm the reattach',
          `${entry.name}: ${outcome.error.message}. The desktop may still be detached — try again.`,
          'warning'
        );
        return;
      }
      flushSync(() => {
        // The backend refused: the id is unknown, or the desktop is already a tab. If it is a
        // tab here too the entry is stale and goes; otherwise it stays, so the user can retry
        // or shut it down, and the failure is shown rather than swallowed.
        if (ctx.getDesktops().some((d) => d.id === id)) {
          ctx.setDetachedDesktops(ctx.getDetachedDesktops().filter((d) => d.id !== id));
        } else {
          setReattaching(id, false);
          reattachFailures.set(id, outcome.error.message);
        }
      });
      notificationStore.showToast(
        'Could not reattach desktop',
        `${entry.name}: ${outcome.error.message}`,
        'error'
      );
    });
  }

  function setReattaching(id: string, reattaching: boolean) {
    ctx.setDetachedDesktops(
      ctx.getDetachedDesktops().map((d) => (d.id === id ? { ...d, reattaching } : d))
    );
  }

  /**
   * Removes a desktop locally after the backend confirms shutdown. This sends no shutdown
   * command: the caller already awaited that request. See `desktopStore.shutdownDesktop`.
   */
  function forgetDesktop(id: string) {
    // The window always has a tab, and only the window can keep that promise: a host's daemon
    // sees its own desktops alone, so it no longer makes one when its last goes (it brought a
    // "Desktop N" back on the host the user had just emptied, however many tabs other hosts had).
    if (ctx.getDesktops().length === 1 && ctx.getDesktops()[0].id === id) createDesktop();
    const desktops = ctx.getDesktops();
    const idx = desktops.findIndex((d) => d.id === id);

    flushSync(() => {
      if (idx !== -1) {
        const updated = desktops.filter((d) => d.id !== id);
        if (ctx.getActiveDesktopId() === id && updated.length > 0) {
          const newIdx = Math.min(idx, updated.length - 1);
          ctx.setActiveDesktopId(updated[newIdx].id);
          send('desktop:setActive', { id: updated[newIdx].id });
        }
        ctx.setDesktops(updated);
      }
      ctx.setDetachedDesktops(ctx.getDetachedDesktops().filter((d) => d.id !== id));
    });

  }

  function setActiveDesktop(id: string) {
    if (!ctx.getDesktops().some((d) => d.id === id)) return;
    wanted = null;
    if (ctx.getActiveDesktopId() === id) return;
    flushSync(() => {
      ctx.setActiveDesktopId(id);
    });
    ctx.clearDesktopUnread(id);
    environmentStore.refresh(getDesktopSessionId(id));
    send('desktop:setActive', { id });
  }

  function cycleDesktop(direction: 1 | -1) {
    const desktops = ctx.getDesktops();
    const activeDesktopId = ctx.getActiveDesktopId();
    if (desktops.length <= 1 || !activeDesktopId) return;
    const idx = desktops.findIndex((d) => d.id === activeDesktopId);
    const next = (idx + direction + desktops.length) % desktops.length;
    const nextId = desktops[next].id;
    wanted = null;
    flushSync(() => {
      ctx.setActiveDesktopId(nextId);
    });
    ctx.clearDesktopUnread(nextId);
    environmentStore.refresh(getDesktopSessionId(nextId));
    send('desktop:setActive', { id: nextId });
  }

  function setActiveDesktopByIndex(index: number) {
    const desktops = ctx.getDesktops();
    if (index >= 0 && index < desktops.length) {
      const id = desktops[index].id;
      wanted = null;
      flushSync(() => {
        ctx.setActiveDesktopId(id);
      });
      ctx.clearDesktopUnread(id);
      environmentStore.refresh(getDesktopSessionId(id));
      send('desktop:setActive', { id });
    }
  }

  function reorderDesktops(fromIndex: number, toIndex: number) {
    const desktops = ctx.getDesktops();
    if (fromIndex === toIndex) return;
    if (fromIndex < 0 || fromIndex >= desktops.length) return;
    if (toIndex < 0 || toIndex >= desktops.length) return;

    const updated = [...desktops];
    const [moved] = updated.splice(fromIndex, 1);
    updated.splice(toIndex, 0, moved);
    // Mirror what LayoutService.ReorderDesktop does to sortOrder: the tabs keep the set of slots
    // they occupied and are written back into those slots in the new order (detached desktops
    // keep theirs). Without this the tabs' recorded orders went stale after a drag, and a later
    // reattach — placed by sortOrder among them — landed where the tab USED to be.
    const slots = desktops.map((d) => d.sortOrder);
    ctx.setDesktops(updated.map((d, i) => (d.sortOrder === slots[i] ? d : { ...d, sortOrder: slots[i] })));
    sendLayoutCommand('desktop:reorder', { fromIndex, toIndex });
  }

  /** Its host is away: the name is kept here, and given when the host is back if the desktop still has the name the user saw. */
  async function keepRename(id: string, host: string, was: string, name: string, show: (name: string) => void) {
    // A later rename of the same desktop is the one to keep.
    if (ctx.getDesktops().find((d) => d.id === id)?.name !== name) return;
    const refused = await given.give(
      { id: mintGivenId(), host, kind: 'setting.desktop-name', to: id, title: was, data: { seen: [was], value: name } },
      () => show(was));
    if (!refused) return;
    show(was);
    notificationStore.showToast(isUnconfirmed(refused) ? 'Rename not confirmed' : 'Desktop not renamed', refused, 'warning', { groupKey: 'layout:not-saved' });
  }

  function renameDesktop(id: string, name: string) {
    const was = ctx.getDesktops().find((d) => d.id === id)?.name;
    const show = (as: string) => {
      ctx.updateDesktop(id, (d) => ({ ...d, name: as }));
      noteDesktopEdit({ kind: 'renamed', id, name: as });
    };
    show(name);
    sendLayoutCommand('desktop:rename', { id, name }, was === undefined ? undefined : (host) => void keepRename(id, host, was, name, show));
  }

  /** The user's choice of the desktop's home machine (Decision 3): the only act that changes it. */
  function setHomeHost(id: string, homeHostKey: string) {
    ctx.updateDesktop(id, (d) => ({ ...d, homeHostKey }));
    sendLayoutCommand('desktop:setHomeHost', { id, homeHostKey });
  }

  function isDesktopExecuting(desktopId: string): boolean {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return false;
    for (const proc of desktop.processes) {
      const state = ctx.getProcessState(proc.id);
      if (state && state.activeExecutionIds.length > 0) return true;
    }
    return false;
  }

  /**
   * Is THIS process running something right now? The desktop-level answer
   * ({@link isDesktopExecuting}) is the OR across every process on the desktop, which is the
   * right signal for a desktop tab and the wrong one for a per-process card in the dock —
   * there, every card on a busy desktop would light up at once.
   */
  function isProcessExecuting(processId: string): boolean {
    const state = ctx.getProcessState(processId);
    return !!state && state.activeExecutionIds.length > 0;
  }

  /**
   * Did this process's most recent execution fail in a way that is the machinery's fault? Per-process twin of
   * {@link hasDesktopError}. The daemon decides (`outcome.alerts`): a command that ran and exited non-zero —
   * failing tests, a lint finding — delivered its result and is never shown as the terminal's error.
   */
  function hasProcessError(processId: string): boolean {
    const state = ctx.getProcessState(processId);
    if (!state) return false;
    const lastExec = state.executions[state.executions.length - 1];
    return !!lastExec && outcomeAlerts(lastExec.outcome);
  }

  function hasDesktopError(desktopId: string): boolean {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return false;
    for (const proc of desktop.processes) {
      const state = ctx.getProcessState(proc.id);
      if (!state) continue;
      const lastExec = state.executions[state.executions.length - 1];
      if (lastExec && outcomeAlerts(lastExec.outcome)) return true;
    }
    return false;
  }

  function getDesktopSourceKind(desktopId: string): ConnectionKind {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return 'local';
    for (const proc of desktop.processes) {
      const kind = getConnectionKind(proc.sessionManagerId);
      if (kind !== 'local') return kind;
    }
    return 'local';
  }

  function getDesktopUnreadCount(desktopId: string): number {
    return ctx.getDesktopUnreadCount(desktopId);
  }

  return {
    persistDesktops,
    createDesktop,
    closeDesktop,
    reattachDesktop,
    forgetDesktop,
    setActiveDesktop,
    stay,
    cycleDesktop,
    setActiveDesktopByIndex,
    reorderDesktops,
    renameDesktop,
    setHomeHost,
    isDesktopExecuting,
    isProcessExecuting,
    hasProcessError,
    hasDesktopError,
    getDesktopSourceKind,
    getDesktopUnreadCount
  };
}
