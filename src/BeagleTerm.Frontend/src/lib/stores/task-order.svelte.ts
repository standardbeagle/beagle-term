/**
 * The user's own order for a desktop's tasks on the dock (drag-to-sort, Alt+Up/Down).
 *
 * WHICH tasks a desktop has is the daemon's: each is a desktop attachment row (tasks.svelte.ts),
 * and attachments carry no order. So this records only how THIS window draws them — a list of
 * task ids per desktop, kept as the window pref `dock.taskOrder`, the same way the dock keeps the
 * order of its docked cards (`dock.docked`). It never adds or removes a task: an id here whose task
 * is gone is skipped, and a task it does not name keeps its own place after the named ones, so a
 * task started while this order was stale still shows (last, where a new task always lands).
 */
import { send } from '$lib/stores/messages';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import { flushSync } from 'svelte';

export const KEY_TASK_ORDER = 'dock.taskOrder';

/** `items` in the order `order` names; the ones it does not name follow, in their own order. */
export function applyOrder<T extends { id: string }>(items: readonly T[], order: readonly string[] | undefined): T[] {
  if (!order || order.length === 0) return items.slice();
  const rank = new Map(order.map((id, i) => [id, i] as const));
  const named = items.filter((t) => rank.has(t.id)).sort((a, b) => rank.get(a.id)! - rank.get(b.id)!);
  return [...named, ...items.filter((t) => !rank.has(t.id))];
}

function createTaskOrderStore() {
  let byDesktop = $state<Record<string, string[]>>({});
  /** Persist only once the stored value has arrived, so a default never overwrites it. */
  let loaded = false;
  let lifetime: AbortController | null = null;
  let loading = false;
  /** Desktops ordered or forgotten before the stored value arrived: these stand, the stored ones join them. */
  const touched = new Set<string>();

  function persist(): void {
    if (loaded) send('ui:pref:set', { key: KEY_TASK_ORDER, value: JSON.stringify(byDesktop) });
  }

  function set(desktopId: string, next: Record<string, string[]>): void {
    byDesktop = next;
    if (!loaded) {
      touched.add(desktopId);
      load();
    }
    flushSync();
    persist();
  }

  /** A desktop's tasks in this window's order. */
  function ordered<T extends { id: string }>(desktopId: string, tasks: readonly T[]): T[] {
    return applyOrder(tasks, byDesktop[desktopId]);
  }

  /** The new order of a desktop's tasks, as the list hands it back (ids, each once). */
  function reorder(desktopId: string, ids: readonly string[]): void {
    const clean = ids.filter((id, i) => typeof id === 'string' && ids.indexOf(id) === i);
    if ((byDesktop[desktopId] ?? []).join('\u001f') === clean.join('\u001f')) return;
    set(desktopId, { ...byDesktop, [desktopId]: clean });
  }

  /** The desktop is gone (shut down): its order goes with it. */
  function forgetDesktop(desktopId: string): void {
    if (!(desktopId in byDesktop) && loaded) return;
    const next = { ...byDesktop };
    delete next[desktopId];
    set(desktopId, next);
  }

  function applyStored(value: string | null): void {
    if (value == null) return;
    try {
      const parsed: unknown = JSON.parse(value);
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return;
      const next: Record<string, string[]> = {};
      for (const [desktopId, ids] of Object.entries(parsed as Record<string, unknown>)) {
        if (!Array.isArray(ids) || touched.has(desktopId)) continue;
        const clean = ids.filter((id): id is string => typeof id === 'string');
        if (clean.length > 0) next[desktopId] = clean;
      }
      byDesktop = { ...next, ...byDesktop };
      flushSync();
    } catch {
      // A corrupt entry reads as "no order", never as a crash on startup.
    }
  }

  function initialize(): void {
    cleanup();
    lifetime = new AbortController();
    load();
  }

  /** Asks for the stored value; again at the next change when it did not answer. */
  function load(): void {
    const controller = lifetime;
    if (!controller || loading) return;
    loading = true;
    void loadUiPrefs([KEY_TASK_ORDER], (_key, value) => applyStored(value), {
      signal: controller.signal, label: 'task-order'
    }).then((complete) => {
      if (controller.signal.aborted) return;
      loading = false;
      if (!complete) return;
      loaded = true;
      if (touched.size > 0) persist();
      touched.clear();
    });
  }

  function cleanup(): void {
    lifetime?.abort();
    lifetime = null;
    loaded = false;
    loading = false;
    touched.clear();
    byDesktop = {};
  }

  return { ordered, reorder, forgetDesktop, initialize, cleanup };
}

export const taskOrderStore = createTaskOrderStore();
