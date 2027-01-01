/**
 * The two-way grid's requests. The daemon decides everything (SmRuntimeRpcHandler.Grid): which live objects a
 * selection's row ids are (`$sel`), which cells have a `Set-*` command, and the exact command an edit runs. The
 * page only shows those answers and runs the confirmed command like anything typed (`sm:exec`), so it is in the
 * history and the transcript.
 */
import { tryRequest } from '$lib/stores/rpc';

export interface EditableCell {
  property: string;
  /** `string` | `bool` | `enum` | `int` | `datetime`. */
  kind: string;
  values?: string[] | null;
}

export interface SelectionResult {
  count: number;
  missing: string[];
  variable: string;
}

export interface EditPlan {
  editable: boolean;
  command?: string | null;
  reason?: string | null;
}

export type GridOutcome<T> = { ok: true; value: T } | { ok: false; error: string };

export async function selectRows(sessionManagerId: string | undefined, rowIds: string[]): Promise<GridOutcome<SelectionResult>> {
  const outcome = await tryRequest<SelectionResult>('sm:grid-select', { sessionManagerId, rowIds });
  return outcome.ok
    ? { ok: true, value: { count: outcome.value?.count ?? 0, missing: outcome.value?.missing ?? [], variable: outcome.value?.variable ?? 'sel' } }
    : { ok: false, error: outcome.error.message };
}

export async function editableCells(sessionManagerId: string | undefined, rowIds: string[]): Promise<Record<string, EditableCell[]>> {
  if (rowIds.length === 0) return {};
  const outcome = await tryRequest<{ cells?: Record<string, EditableCell[]> }>('sm:grid-editable', { sessionManagerId, rowIds });
  return outcome.ok ? outcome.value?.cells ?? {} : {};
}

/** Every member of a row whose `properties` are `partial`; `path` names the file again when the host let go of the row. */
export async function rowDetails(
  sessionManagerId: string | undefined, rowId: string, path: string | undefined, signal: AbortSignal
): Promise<GridOutcome<Record<string, unknown>>> {
  const outcome = await tryRequest<{ properties?: Record<string, unknown> }>('sm:grid-details', { sessionManagerId, rowId, path }, { signal });
  if (!outcome.ok) return { ok: false, error: outcome.error.message };
  return outcome.value?.properties ? { ok: true, value: outcome.value.properties } : { ok: false, error: 'No answer' };
}

export async function planEdit(
  sessionManagerId: string | undefined, rowId: string, property: string, value: string
): Promise<EditPlan> {
  const outcome = await tryRequest<EditPlan>('sm:grid-edit-plan', { sessionManagerId, rowId, property, value });
  if (!outcome.ok) return { editable: false, reason: outcome.error.message };
  return outcome.value ?? { editable: false, reason: 'No answer' };
}

/** Where rows of `sessionManagerId` came from, on the active desktop first: a process, or another machine of a console. */
async function producer(sessionManagerId: string | undefined) {
  const [{ desktopStore }, { consoleStore }] = await Promise.all([import('$lib/stores/desktop.svelte'), import('$lib/stores/console.svelte')]);
  const active = desktopStore.activeDesktop;
  const ordered = active ? [active, ...desktopStore.desktops.filter(d => d.id !== active.id)] : desktopStore.desktops;
  for (const desktop of sessionManagerId ? ordered : []) {
    for (const proc of desktop.processes) {
      if (proc.sessionManagerId === sessionManagerId) return { desktopStore, consoleStore, from: { desktopId: desktop.id, proc } };
      const shell = consoleStore.machineShellsOf(proc.id).find(s => s.sessionManagerId === sessionManagerId);
      if (shell) return { desktopStore, consoleStore, from: { desktopId: desktop.id, proc, shell } };
    }
  }
  return { desktopStore, consoleStore, from: null };
}

/**
 * Runs a confirmed command on the session that produced the rows (as typed: history, transcript, its own block).
 * False when that session is on no desktop any more: the line was made for that machine, and the tab in front may be
 * another one. Only a line that names no session goes to the tab in front.
 */
export async function runOnProducer(sessionManagerId: string | undefined, command: string): Promise<boolean> {
  const { desktopStore, from } = await producer(sessionManagerId);
  if (!from) {
    if (sessionManagerId) return false;
    desktopStore.execute(command, false);
    return true;
  }
  const { desktopId, proc, shell } = from;
  return desktopStore.executeOn({
    desktopId, processId: proc.id, ...(shell ? { shell: { sessionManagerId: shell.sessionManagerId, hostKey: shell.hostKey } } : {})
  }, command, false);
}

/**
 * Puts `text` in the producing session's command input and gives it focus ("pipe to…"), with a console pointed at the
 * machine the rows came from. False, with nothing written, when that session is gone or the console could not be pointed.
 */
export async function prefillInput(sessionManagerId: string | undefined, text: string): Promise<boolean> {
  const { desktopStore, consoleStore, from } = await producer(sessionManagerId);
  if (!from) {
    if (sessionManagerId) return false;
    desktopStore.setInput(text);
  } else {
    const hostKey = from.shell?.hostKey ?? consoleStore.machinesOf(from.proc).find(m => m.home)?.hostKey;
    if (hostKey && consoleStore.targetOf(from.proc)?.hostKey !== hostKey && await consoleStore.setTarget(from.proc, hostKey, null)) return false;
    desktopStore.setInputOf(from.proc.id, text);
  }
  const { centerFocus } = await import('$lib/stores/center-focus.svelte');
  centerFocus.request(from?.desktopId ?? desktopStore.activeDesktop?.id ?? null);
  return true;
}
