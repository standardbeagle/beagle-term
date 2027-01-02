import { flushSync } from 'svelte';
import type { ColumnDef, ObjectData } from '$lib/types';
import { editableCells, planEdit, runOnProducer, type EditableCell } from './grid-client';
import { cellText } from './grid-view';

export interface CellEdit { rowId: string; column: string; value: string; cell: EditableCell }

/** Editing a cell in place: which cells can be, the value being typed, and the command that is confirmed before it runs. */
export function createCellEdits(grid: {
  readonly objects: ObjectData[];
  readonly interactive: boolean;
  readonly hasColumns: boolean;
  producingSessionManagerId(): string | undefined;
}) {
  // Which cells can be edited, by row type: the daemon is asked once per type, with a row of that type — and
  // only once the user reaches for the grid (pointer or focus), so a listing nobody touches costs no request.
  let editableByType = $state<Record<string, EditableCell[]>>({});
  const askedTypes = new Set<string>();

  async function ensureEditableKnown(): Promise<void> {
    if (!grid.interactive || !grid.hasColumns) return;
    const ask: string[] = [];
    const typeOfRow = new Map<string, string>();
    for (const o of grid.objects) {
      if (askedTypes.has(o.typeName)) continue;
      askedTypes.add(o.typeName);
      ask.push(o.id);
      typeOfRow.set(o.id, o.typeName);
      if (ask.length >= 8) break;
    }
    if (ask.length === 0) return;
    const cells = await editableCells(grid.producingSessionManagerId(), ask);
    const next = { ...editableByType };
    let changed = false;
    for (const [rowId, list] of Object.entries(cells)) {
      const typeName = typeOfRow.get(rowId);
      if (typeName && list.length > 0) { next[typeName] = list; changed = true; }
    }
    if (changed) { editableByType = next; flushSync(); }
  }

  function editableFor(obj: ObjectData, col: ColumnDef): EditableCell | undefined {
    if (!grid.interactive) return undefined;
    return editableByType[obj.typeName]?.find(c => c.property === col.name);
  }

  let editing = $state<CellEdit | null>(null);
  let confirmEdit = $state<{ command: string; running: boolean; error: string | null } | null>(null);
  let editError = $state<string | null>(null);

  function rawValue(obj: ObjectData, col: ColumnDef): string {
    const prop = obj.properties?.[col.name];
    if (prop === null || prop === undefined) return cellText(obj, col);
    if (typeof prop === 'object') return cellText(obj, col);
    return String(prop);
  }

  function startEdit(obj: ObjectData, col: ColumnDef, cell: EditableCell) {
    editError = null;
    const value = rawValue(obj, col);
    editing = { rowId: obj.id, column: col.name, value: cell.kind === 'bool' ? value.toLowerCase() : value, cell };
  }

  async function commitEdit() {
    const e = editing;
    editing = null;
    if (!e) return;
    const plan = await planEdit(grid.producingSessionManagerId(), e.rowId, e.cell.property, e.value);
    if (!plan.editable || !plan.command) {
      editError = plan.reason ?? 'That cell cannot be edited';
      flushSync();
      return;
    }
    confirmEdit = { command: plan.command, running: false, error: null };
    flushSync();
  }

  async function runConfirmedEdit() {
    const c = confirmEdit;
    if (!c) return;
    confirmEdit = { ...c, running: true };
    const sent = await runOnProducer(grid.producingSessionManagerId(), c.command);
    confirmEdit = sent ? null : { ...c, running: false, error: 'The command could not be sent: its session is not connected' };
    flushSync();
  }

  function editKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter') { event.preventDefault(); event.stopPropagation(); void commitEdit(); }
    else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); editing = null; }
  }

  return {
    get editing() { return editing; },
    get confirmEdit() { return confirmEdit; },
    get editError() { return editError; },
    ensureEditableKnown, editableFor, startEdit, commitEdit, runConfirmedEdit, editKeydown,
    setValue(edit: CellEdit, value: string) { edit.value = value; },
    dropEdit() { editing = null; },
    dismissError() { editError = null; },
    cancelConfirm() { confirmEdit = null; }
  };
}

export type CellEdits = ReturnType<typeof createCellEdits>;
