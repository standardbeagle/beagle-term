/**
 * Desktop core store — desktop CRUD, persistence, and desktop-level derived state.
 *
 * This is a sub-store of the desktop facade. It receives shared state accessors
 * via the context object and must not own any $state signals directly.
 */
import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import { environmentStore } from '$lib/stores/environment.svelte';
import { getConnectionKind } from '$lib/utils/source';
import type { Desktop } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import type { DesktopContext } from './desktop-shared';

// --- Desktop construction ---

function nextDesktopName(desktops: Desktop[]): string {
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

  function createDesktop(name?: string): string {
    const desktop = makeDesktop(name ?? nextDesktopName(ctx.getDesktops()));
    flushSync(() => {
      ctx.setDesktops([...ctx.getDesktops(), desktop]);
      ctx.setActiveDesktopId(desktop.id);
    });
    send('desktop:create', { id: desktop.id, name: desktop.name });
    return desktop.id;
  }

  function closeDesktop(id: string) {
    const desktops = ctx.getDesktops();
    const idx = desktops.findIndex((d) => d.id === id);
    if (idx === -1) return;

    flushSync(() => {
      let updated = desktops.filter((d) => d.id !== id);
      if (ctx.getActiveDesktopId() === id && updated.length > 0) {
        const newIdx = Math.min(idx, updated.length - 1);
        ctx.setActiveDesktopId(updated[newIdx].id);
        send('desktop:setActive', { id: updated[newIdx].id });
      }
      ctx.setDesktops(updated);
    });

    send('desktop:close', { id });
  }

  function setActiveDesktop(id: string) {
    if (ctx.getActiveDesktopId() === id) return;
    if (!ctx.getDesktops().some((d) => d.id === id)) return;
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
    ctx.setDesktops(updated);
    send('desktop:reorder', { fromIndex, toIndex });
  }

  function renameDesktop(id: string, name: string) {
    ctx.updateDesktop(id, (d) => ({ ...d, name }));
    send('desktop:rename', { id, name });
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

  function hasDesktopError(desktopId: string): boolean {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return false;
    for (const proc of desktop.processes) {
      const state = ctx.getProcessState(proc.id);
      if (!state) continue;
      const lastExec = state.executions[state.executions.length - 1];
      if (lastExec && lastExec.exitCode !== undefined && lastExec.exitCode !== 0) return true;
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
    setActiveDesktop,
    cycleDesktop,
    setActiveDesktopByIndex,
    reorderDesktops,
    renameDesktop,
    isDesktopExecuting,
    hasDesktopError,
    getDesktopSourceKind,
    getDesktopUnreadCount
  };
}
