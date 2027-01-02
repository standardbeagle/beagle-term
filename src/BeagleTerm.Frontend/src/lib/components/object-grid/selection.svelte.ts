import { flushSync } from 'svelte';
import type { ObjectData } from '$lib/types';
import { prefillInput, selectRows } from './grid-client';

/** The rows ticked in a grid, kept as `$sel` in the session that made them. */
export function createGridSelection(grid: {
  /** The rows in the order and subset the grid shows. */
  readonly viewObjects: ObjectData[];
  producingSessionManagerId(): string | undefined;
}) {
  let selectedIds = $state<Set<string>>(new Set());
  let selectionNote = $state<string | null>(null);
  let selectionTimer: ReturnType<typeof setTimeout> | null = null;

  function toggleSelected(obj: ObjectData) {
    const next = new Set(selectedIds);
    if (next.has(obj.id)) next.delete(obj.id);
    else next.add(obj.id);
    selectedIds = next;
    scheduleSelectionSync();
  }

  function toggleAllSelected() {
    const visible = grid.viewObjects.map(o => o.id);
    const all = visible.length > 0 && visible.every(id => selectedIds.has(id));
    selectedIds = all ? new Set() : new Set(visible);
    scheduleSelectionSync();
  }

  function clearSelection() {
    selectedIds = new Set();
    scheduleSelectionSync();
  }

  function scheduleSelectionSync() {
    if (selectionTimer !== null) clearTimeout(selectionTimer);
    selectionNote = null;
    selectionTimer = setTimeout(() => { selectionTimer = null; void syncSelection(); }, 150);
  }

  /** The daemon makes the selection's live objects `$sel`, in the order the grid shows them. */
  async function syncSelection() {
    const ids = grid.viewObjects.filter(o => selectedIds.has(o.id)).map(o => o.id);
    const outcome = await selectRows(grid.producingSessionManagerId(), ids);
    if (ids.length === 0) { selectionNote = null; flushSync(); return; }
    if (!outcome.ok) selectionNote = `$sel not set: ${outcome.error}`;
    else if (outcome.value.missing.length > 0) {
      selectionNote = `${outcome.value.count} in $${outcome.value.variable}; ${outcome.value.missing.length} no longer held (run the command again)`;
    } else selectionNote = `${outcome.value.count} in $${outcome.value.variable}`;
    flushSync();
  }

  async function pipeSelection() {
    if (await prefillInput(grid.producingSessionManagerId(), '$sel | ')) return;
    selectionNote = 'The session these rows came from is not connected';
    flushSync();
  }

  /** Drops a sync that has not gone out yet: the table is gone. */
  function stop() {
    if (selectionTimer !== null) clearTimeout(selectionTimer);
    selectionTimer = null;
  }

  return {
    get selectedIds() { return selectedIds; },
    get selectionNote() { return selectionNote; },
    toggleSelected, toggleAllSelected, clearSelection, pipeSelection, stop
  };
}
