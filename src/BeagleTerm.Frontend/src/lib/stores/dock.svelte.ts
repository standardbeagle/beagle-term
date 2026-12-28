/**
 * Which of a desktop's started processes are DOCKED — reduced out of the main area to a card
 * on the right rail, still running.
 *
 * Docking is a display decision, not a lifetime one. This is the same split the rest of the app
 * already draws: closing a desktop detaches it while its work continues, Disconnect freezes a
 * widget panel while Close disposes it, and a client disconnect releases an agent session rather
 * than killing it. A docked process keeps its session, its output and its place in the taskbar;
 * the only thing that changes is that the desktop stops giving it room. Undocking gives it back, at
 * the END of the desktop's process list — a click on its card does it, and so does bringing it to
 * the front any other way (process-state.svelte.ts foregroundProcess). There is no "look without
 * undocking": a docked process shown in front while it stayed docked was a second view of it behind
 * the dock, and a stale one of those outlived the reconnect that replaced its session.
 * Nothing here ever stops a process — killing stays an explicit, separate act.
 *
 * Scoped per desktop, because "which processes am I not looking at right now" is a fact about
 * one workspace. A process id is only ever docked under the desktop that owns it.
 *
 * The dock is the app's ONE place for work running out of the way. There used to be a second
 * right-hand panel, "Background Tasks", beside it: a backgrounded terminal was listed there while
 * a docked one was a card here, so the same idea had two rails, two toggles and two vocabularies.
 * Backgrounding a process now docks it, and what runs in the background without a tile — commands,
 * PowerShell jobs, terminals no desktop shows — is drawn among the docked terminals (dock-work.svelte.ts).
 *
 * WHERE a process sits (docked or a pane) is the owning daemon's now: each dock and undock is
 * written as the process's placement (`desktop:setPlacement`), so `bctl desktop dock` works
 * from any host and every window agrees. Rows that carry a placement (restore, desktop.changed)
 * are applied with `applyPlacement`; a row placed before this existed carries none and leaves the
 * window's own record alone. That record (`dock.docked`) is moved to the daemon ONCE
 * (`migratePending`, guarded by `dock.migrated`) and is never deleted — a migration that fails
 * half way keeps everything it had. The move is driven by the rows the owners LIST (`desktopsListed`),
 * never by the record alone: the record outlives the processes in it (a desktop shut down from another
 * window leaves its ids behind), and writing those blind was a refused `desktop:setPlacement` per stale
 * id on EVERY start, because a refusal keeps `dock.migrated` unset. A desktop no owner has listed proves
 * nothing, so its ids wait, unsent, for a listing that shows them.
 *
 * Width, collapse and hidden stay window preferences: they are how this window draws the rail.
 *
 * Hidden is the user's, and only the user's: the drawer's × (or the status bar's ⋯ menu, or a key)
 * puts it away, and it stays away — across a reload, new work arriving, a restore, another window's
 * dock and an agent's — until the user asks for it again: the toggle, the bell, Ctrl+Shift+F, or
 * docking something themselves. It used to come back on any of those, so it could not be closed.
 *
 * WHAT of it is drawn is the window's too (dock-columns.ts DockView): the view — minis and icons, icons only, minis
 * only — is one choice for every desktop; a column closed with its × is closed on its desktop. Neither moves, undocks or
 * ends anything: `hiddenDocked` counts what is not drawn, and the status bar brings it back.
 *
 * Persisted through `ui:pref` so a reload brings the rail back the way it was left. It is
 * deliberately NOT a desktop attachment: an attachment records that a desktop DISPLAYS
 * something, and every process here is already recorded that way. This records how it is being
 * displayed, which is exactly the kind of per-kind state `payload_json` exists to avoid
 * spreading into columns.
 */
import { paneTabs } from './pane-tabs.svelte';
import type { WorkItem, WorkView } from '$lib/utils/work-items';
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { sendLayoutCommand } from './layout-commands';
import { flushSync } from 'svelte';
import {
  DEFAULT_DOCK_COLUMNS,
  DOCK_COLUMN_WIDTH,
  clampColumnWidth,
  drawnColumns,
  isDockView,
  isViewColumn,
  parseDockColumns,
  resolveColumnId,
  withColumnAdded,
  withColumnMoved,
  withColumnRemoved,
  withColumnType,
  type DockColumn,
  type DockColumnType,
  type DockView,
  type DrawnColumn
} from '$lib/utils/dock-columns';

const KEY_DOCKED = 'dock.docked';
const KEY_MIGRATED = 'dock.migrated';
const KEY_WIDTH = 'dock.width';
const KEY_COLLAPSED = 'dock.collapsed';
const KEY_HIDDEN = 'dock.hidden';
/** Per column id: the width this window draws it at, and whether it is collapsed. How, not what. */
const KEY_COLUMN_WIDTHS = 'dock.columnWidths';
const KEY_COLLAPSED_COLUMNS = 'dock.collapsedColumns';
/** What this window shows of every dock (both, icons, minis), and the columns closed on each desktop. */
const KEY_VIEW = 'dock.view';
const KEY_HIDDEN_COLUMNS = 'dock.hiddenColumns';
/** The Tasks column. Its name is from when background work was listed in it too: what was stored still applies. */
const KEY_TASKS_COLUMN = 'dock.backgroundColumn';
/** Whether background work is drawn in the dock. */
const KEY_WORK = 'dock.backgroundWork';
/** Per command (work-items.ts commandKey): drawn as a mini or an icon, where the user chose against the default. */
const KEY_ITEM_VIEWS = 'dock.itemViews';

/** The Tasks column: in full, a strip with a count badge, or not drawn. */
export type TasksColumnMode = 'shown' | 'collapsed' | 'hidden';
function isTasksColumnMode(v: string): v is TasksColumnMode {
  return v === 'shown' || v === 'collapsed' || v === 'hidden';
}

// Wide enough for the job and background-command cards, which used to live in a 350px panel.
export const DOCK_DEFAULT_WIDTH = 300;
export const DOCK_MIN_WIDTH = 180;
export const DOCK_MAX_WIDTH = 500;
export const DOCK_COLLAPSED_WIDTH = 40;

/**
 * A process moved between the dock and the panes. `local` is this window's own act (a click on a
 * dock card, a block's Dock); `applied` came from the daemon (restore rows, another window).
 */
export type PlacementListener = (desktopId: string, processId: string, kind: 'drawer' | 'pane',
  origin: 'local' | 'applied') => void;

/** A process as its desktop's owner lists it: only what the migration reads. */
export interface ListedProcess {
  id: string;
  placement?: { kind?: string | null } | null;
}

/** A desktop row as its owner lists it, with all of its processes. */
export interface ListedDesktop {
  id: string;
  processes?: readonly ListedProcess[] | null;
}

function createDockStore() {
  /** desktopId -> ordered process ids. Order is the order they were docked. */
  let byDesktop = $state<Map<string, string[]>>(new Map());
  /**
   * desktopId -> its dock columns, as the owning daemon holds them (dock-columns.ts). A desktop the
   * daemon has not described has the default single preview column.
   */
  let columnsByDesktop = $state<Map<string, DockColumn[]>>(new Map());
  /** processId -> the dock column its placement names. Absent: the first column. */
  let columnByProcess = $state<Map<string, string>>(new Map());
  /** columnId -> width this window draws it at (a window preference, like the rail's width). */
  let columnWidths = $state<Record<string, number>>({});
  /** Column ids this window draws collapsed. */
  let collapsedColumns = $state<string[]>([]);
  let view = $state<DockView>('both');
  /** desktopId -> the drawn columns closed there. */
  let hiddenColumns = $state<Record<string, string[]>>({});
  /** Docked processes on the active desktop that no column draws, and how many of them need the user (DockSidebar). */
  let hiddenDocked = $state({ count: 0, needsUser: 0 });
  /** The desktop the dock shows now. Plain: read when the user acts. */
  let scope: string | null = null;
  let width = $state(DOCK_DEFAULT_WIDTH);
  let collapsed = $state(false);

  /*
   * Whether the rail is on screen. It is the one place for everything running out of the way —
   * docked processes, tasks, background commands, PowerShell jobs, unplaced terminals. It shows
   * itself only for what the USER put there (a docked process, a task), unless they put it away.
   * Background work and unplaced terminals come and go with process state; they are
   * counted (`contentCount`: the status bar's ⋯ dot) and never move
   * the layout — a dock that appeared whenever a terminal went back into the CLI flow, and went
   * again a moment later, reflowed every tile on the desktop. Put away, it stays away until the user
   * asks for it (see the header). With nothing in it, it shows only when asked.
   */
  /** How many things the rail holds right now, reported by the rail (DockSidebar). */
  let contentCount = $state(0);
  /** How many of those run in the background: commands, jobs, unplaced terminals. */
  let backgroundItems = $state(0);
  /** The user put background work out of sight. Counted with the hidden docked terminals; nothing ends. */
  let workHidden = $state(false);
  /** The stored choice was read, so the older column's setting no longer speaks for it. */
  let workStored = false;
  let itemViews = $state<Record<string, WorkView>>({});
  /** How the Tasks column is drawn. A window preference, changed only by the user; with no tasks it takes no room. */
  let tasksColumn = $state<TasksColumnMode>('collapsed');
  /** The user put the rail away. Only the user brings it back (`open`, `reveal`, an explicit dock). */
  let hidden = $state(false);
  /** The user asked to see the rail while it was empty. */
  let openedEmpty = $state(false);
  /** The rail has room on screen now: neither put away nor empty, and a desktop is open. */
  let drawn = $state(false);
  /** What the user put in the rail on the active desktop: docked processes and tasks (it shows while there are any, unless hidden). */
  let dockedCount = $state(0);
  const placementListeners = new Set<PlacementListener>();
  /**
   * desktopId -> the process most recently docked there: the card Ctrl+Shift+F selects
   * (dock-nav.ts entrySelection). Plain: only read when the key is pressed, never rendered.
   */
  const lastDocked = new Map<string, string>();
  /**
   * The keyboard was sent into the dock (Ctrl+Shift+F): DockSidebar focuses this card. `seq`
   * makes a second press on the same card a new request.
   */
  let focusRequest = $state<{ desktopId: string; processId: string; seq: number } | null>(null);
  let focusSeq = 0;
  /** Where the keyboard was before it went into the dock, for Esc (like the rail's railStore). */
  let returnTo: HTMLElement | null = null;

  function notifyPlacement(desktopId: string, processId: string, kind: 'drawer' | 'pane', origin: 'local' | 'applied') {
    for (const listener of placementListeners) {
      try { listener(desktopId, processId, kind, origin); } catch (e) { console.warn('[dock] placement listener failed', e); }
    }
  }

  /**
   * The window's pre-placement dock record still to be moved to the daemons, by the desktop each id was docked on.
   * Null while the prefs are not read, and once there is nothing to move (`migrationOver`).
   */
  let migration: Map<string, string[]> | null = null;
  let migrationOver = false;
  /** Migration writes not yet answered, and whether any of this start's was refused. */
  let migrationWrites = 0;
  let migrationRefused = false;
  /** The latest row each owner listed, by desktop id (plain: never rendered). */
  const listedRows = new Map<string, readonly ListedProcess[]>();

  /** Aborts the in-flight pref reads on cleanup, so a late reply cannot land in a reset store. */
  let lifetime: AbortController | null = null;
  /** Suppress persistence until the stored values have arrived, so we never write defaults over them. */
  let loaded = false;

  function persistDocked(): void {
    if (!loaded) return;
    send('ui:pref:set', {
      key: KEY_DOCKED,
      value: JSON.stringify(Object.fromEntries(byDesktop))
    });
  }

  function setDocked(next: Map<string, string[]>): void {
    flushSync(() => {
      byDesktop = next;
    });
    persistDocked();
  }

  /** Process ids docked on a desktop, in dock order. */
  function dockedFor(desktopId: string | null | undefined): string[] {
    if (!desktopId) return [];
    return byDesktop.get(desktopId) ?? [];
  }

  function isDocked(desktopId: string, processId: string): boolean {
    return dockedFor(desktopId).includes(processId);
  }

  /**
   * `reveal: false` is for a dock nobody at this window asked for (an agent's tmux swap, a script's
   * browser panel): the process goes to the drawer, and the drawer stays as the user left it.
   */
  function dock(desktopId: string, processId: string, opts?: { reveal?: boolean; column?: string }): void {
    if (!desktopId || !processId) return;
    // A process folded into a pane as a tab leaves the tabs: it is on the dock, in one place (model pane-tabs).
    paneTabs.unfold(desktopId, processId);
    // Docking something yourself is asking to see it on the rail, even after the rail was put away.
    if (opts?.reveal !== false) reveal();
    const current = dockedFor(desktopId);
    if (current.includes(processId)) {
      if (opts?.column) moveToColumn(desktopId, processId, opts.column);
      if (opts?.reveal !== false) showProcess(desktopId, processId);
      return;
    }
    const asked = opts?.column && columnsFor(desktopId).some((c) => c.id === opts.column) ? opts.column : undefined;
    const column = asked ?? landing(desktopId, processId);
    if (column) setProcessColumn(processId, column);
    setDocked(new Map(byDesktop).set(desktopId, [...current, processId]));
    lastDocked.set(desktopId, processId);
    if (opts?.reveal !== false) showProcess(desktopId, processId);
    sendLayoutCommand('desktop:setPlacement', { processId, placement: 'drawer', ...(column ? { column } : {}) });
    notifyPlacement(desktopId, processId, 'drawer', 'local');
  }

  // --- Columns (dock-columns.ts): the owning daemon's, drawn the same in every window ---------

  /** A desktop's dock columns, in order (never empty). */
  function columnsFor(desktopId: string | null | undefined): readonly DockColumn[] {
    return (desktopId ? columnsByDesktop.get(desktopId) : undefined) ?? DEFAULT_DOCK_COLUMNS;
  }

  /** The column a process sits in on its desktop (the first when its placement names none). */
  function columnOf(desktopId: string, processId: string): string {
    return resolveColumnId(columnsFor(desktopId), columnByProcess.get(processId));
  }

  // --- What is drawn (the window's: dock-columns.ts DockView) --------------------------------------

  /** The columns this window draws for a desktop, in order. */
  function drawnFor(desktopId: string): DrawnColumn[] {
    return drawnColumns(columnsFor(desktopId), view, hiddenColumns[desktopId] ?? []);
  }

  /** The processes one drawn column shows, in dock order. */
  function dockedInDrawn(desktopId: string, d: DrawnColumn): string[] {
    return dockedFor(desktopId).filter((id) => d.from.includes(columnOf(desktopId, id)));
  }

  function setHiddenColumns(desktopId: string, ids: string[]): void {
    const { [desktopId]: _was, ...rest } = hiddenColumns;
    hiddenColumns = ids.length ? { ...rest, [desktopId]: ids } : rest;
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY_HIDDEN_COLUMNS, value: JSON.stringify(hiddenColumns) });
  }

  /** A column's ×: it is not drawn here any more. What is in it stays docked there, and running. */
  function hideColumn(desktopId: string, columnId: string): void {
    const now = hiddenColumns[desktopId] ?? [];
    if (!now.includes(columnId)) setHiddenColumns(desktopId, [...now, columnId]);
  }

  /** Every column of a desktop's dock drawn again. */
  function showColumns(desktopId: string): void {
    if (hiddenColumns[desktopId]?.length) setHiddenColumns(desktopId, []);
  }

  /** The status bar's way back: everything hidden on this desktop's dock, background work and tasks included. */
  function showHidden(desktopId: string): void {
    showColumns(desktopId);
    if (workHidden) setWorkHidden(false);
    if (tasksColumn === 'hidden') setTasksColumn('collapsed');
  }

  /** Makes a docked process's card one that is drawn, opening the one column it is in when that was closed. */
  function showProcess(desktopId: string, processId: string): void {
    const own = columnOf(desktopId, processId);
    if (drawnFor(desktopId).some((d) => d.from.includes(own))) return;
    const holder = drawnColumns(columnsFor(desktopId), view, []).find((d) => d.from.includes(own));
    if (holder) setHiddenColumns(desktopId, (hiddenColumns[desktopId] ?? []).filter((id) => id !== holder.column.id));
  }

  /** Where a dock that names no column goes: its own column, or the first one drawn when that is closed. */
  function landing(desktopId: string, processId: string): string | undefined {
    if (view !== 'both') return undefined;
    const drawn = drawnFor(desktopId);
    if (drawn.length === 0 || drawn.some((d) => d.column.id === columnOf(desktopId, processId))) return undefined;
    return drawn[0].column.id;
  }

  /** Chooses what every dock shows. The dock in front shows everything in it again: a view leaves nothing out. */
  function setView(next: DockView): void {
    view = next;
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY_VIEW, value: next });
    if (scope) showColumns(scope);
    if (hidden || collapsed) open();
  }

  /** The processes docked in one column of a desktop, in dock order. */
  function dockedInColumn(desktopId: string, columnId: string): string[] {
    return dockedFor(desktopId).filter((id) => columnOf(desktopId, id) === columnId);
  }

  function setProcessColumn(processId: string, column: string | null): void {
    if ((columnByProcess.get(processId) ?? null) === column) return;
    const next = new Map(columnByProcess);
    if (column) next.set(processId, column);
    else next.delete(processId);
    columnByProcess = next;
    flushSync();
  }

  /** The daemon's rule, mirrored for what this window shows at once: a removed column's processes go to the first. */
  function rehome(columns: readonly DockColumn[]): void {
    const ids = new Set(columns.map((c) => c.id));
    let next: Map<string, string> | null = null;
    for (const [pid, col] of columnByProcess) {
      if (ids.has(col)) continue;
      next ??= new Map(columnByProcess);
      next.delete(pid);
    }
    if (next) columnByProcess = next;
  }

  /** Columns from the daemon (restore rows, desktop.changed). A row without them changes nothing. */
  function applyDockColumns(desktopId: string, raw: unknown): void {
    const columns = parseDockColumns(raw);
    if (!desktopId || !columns) return;
    const current = columnsByDesktop.get(desktopId);
    if (current && current.length === columns.length && current.every((c, i) => c.id === columns[i].id && c.type === columns[i].type)) return;
    columnsByDesktop = new Map(columnsByDesktop).set(desktopId, columns);
    flushSync();
  }

  /** The width a column is drawn at: the user's, else its type's default. */
  function columnWidth(column: DockColumn): number {
    const w = columnWidths[column.id];
    return typeof w === 'number' ? clampColumnWidth(column.type, w) : DOCK_COLUMN_WIDTH[column.type].default;
  }

  function setColumnWidth(column: DockColumn, width: number): void {
    const next = clampColumnWidth(column.type, width);
    if (columnWidths[column.id] === next) return;
    columnWidths = { ...columnWidths, [column.id]: next };
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY_COLUMN_WIDTHS, value: JSON.stringify(columnWidths) });
  }

  function resetColumnWidth(column: DockColumn): void {
    if (!(column.id in columnWidths)) return;
    const { [column.id]: _gone, ...rest } = columnWidths;
    columnWidths = rest;
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY_COLUMN_WIDTHS, value: JSON.stringify(columnWidths) });
  }

  function isColumnCollapsed(columnId: string): boolean {
    return collapsedColumns.includes(columnId);
  }

  function setColumnCollapsed(columnId: string, next: boolean): void {
    if (isColumnCollapsed(columnId) === next) return;
    collapsedColumns = next ? [...collapsedColumns, columnId] : collapsedColumns.filter((id) => id !== columnId);
    flushSync();
    if (loaded) send('ui:pref:set', { key: KEY_COLLAPSED_COLUMNS, value: JSON.stringify(collapsedColumns) });
  }

  /** This window's edit of a desktop's columns: shown now, written to the daemon that owns the desktop. */
  function setColumns(desktopId: string, columns: DockColumn[] | null): boolean {
    if (!desktopId || !columns) return false;
    columnsByDesktop = new Map(columnsByDesktop).set(desktopId, columns);
    rehome(columns);
    flushSync();
    sendLayoutCommand('desktop:setDockColumns', { desktopId, columns: columns.map((c) => ({ id: c.id, type: c.type })) });
    return true;
  }

  function addColumn(desktopId: string, type: DockColumnType): string | null {
    const next = withColumnAdded(columnsFor(desktopId), type);
    if (!next || !setColumns(desktopId, next)) return null;
    return next[next.length - 1].id;
  }

  function removeColumn(desktopId: string, columnId: string): boolean {
    return setColumns(desktopId, withColumnRemoved(columnsFor(desktopId), columnId));
  }

  function setColumnType(desktopId: string, columnId: string, type: DockColumnType): boolean {
    return setColumns(desktopId, withColumnType(columnsFor(desktopId), columnId, type));
  }

  function moveColumn(desktopId: string, columnId: string, delta: number): boolean {
    return setColumns(desktopId, withColumnMoved(columnsFor(desktopId), columnId, delta));
  }

  /**
   * Put a process in a column — a drag between columns, or the card's "Move to" menu. Docks it
   * there if it was not docked. `before` places it ahead of that docked process (the drop point).
   */
  function moveToColumn(desktopId: string, processId: string, columnId: string, before?: string | null): void {
    if (!desktopId || !processId) return;
    // Dropped on a view's column: it stands for all of them, so the process keeps (or gets) its own.
    if (isViewColumn(columnId)) {
      if (!isDocked(desktopId, processId)) dock(desktopId, processId);
      if (before !== undefined) placeBefore(desktopId, processId, before);
      return;
    }
    if (!columnsFor(desktopId).some((c) => c.id === columnId)) return;
    if (!isDocked(desktopId, processId)) {
      dock(desktopId, processId, { column: columnId });
    } else if (columnOf(desktopId, processId) !== columnId) {
      setProcessColumn(processId, columnId);
      sendLayoutCommand('desktop:setPlacement', { processId, column: columnId });
    }
    if (before !== undefined) placeBefore(desktopId, processId, before);
  }

  function placeBefore(desktopId: string, processId: string, before: string | null): void {
    const rest = dockedFor(desktopId).filter((id) => id !== processId);
    const at = before ? rest.indexOf(before) : -1;
    reorder(desktopId, at < 0 ? [...rest, processId] : [...rest.slice(0, at), processId, ...rest.slice(at)]);
  }

  /**
   * A placement the daemon holds (from a restore row or desktop.changed), applied without being
   * sent back. `kind` null/undefined means "never placed": nothing to apply. True when it took the
   * process off the dock.
   */
  function applyPlacement(desktopId: string, processId: string, kind: string | null | undefined,
    column?: string | null): boolean {
    if (!desktopId || !processId || (kind !== 'drawer' && kind !== 'pane')) return false;
    // The column is kept while it is a pane too: docking it again puts it back where it was.
    if (column !== undefined) setProcessColumn(processId, column);
    const current = dockedFor(desktopId);
    const docked = current.includes(processId);
    // Docked by another window: out of any tabs here too, so it is never in two places.
    if (kind === 'drawer') paneTabs.unfold(desktopId, processId);
    if ((kind === 'drawer') === docked) return false;
    const next = new Map(byDesktop);
    // A process docked under another desktop moved: it is only ever docked where it lives.
    for (const [d, ids] of next) {
      if (d !== desktopId && ids.includes(processId)) {
        const rest = ids.filter((id) => id !== processId);
        if (rest.length > 0) next.set(d, rest);
        else next.delete(d);
      }
    }
    if (kind === 'drawer') {
      // Not a reveal: a restore row or another window's dock is nothing this user asked to see.
      next.set(desktopId, [...current, processId]);
      lastDocked.set(desktopId, processId);
    } else {
      const remaining = current.filter((id) => id !== processId);
      if (remaining.length > 0) next.set(desktopId, remaining);
      else next.delete(desktopId);
    }
    setDocked(next);
    notifyPlacement(desktopId, processId, kind, 'applied');
    return kind === 'pane';
  }

  /**
   * Desktops as their owner listed them (restore, a host's listing, a desktop.changed row), each row with ALL of its
   * processes. Feeds the one-time migration; rows that arrive before the prefs are kept for it.
   */
  function desktopsListed(rows: readonly ListedDesktop[]): void {
    if (migrationOver) return;
    for (const row of rows) listedRows.set(row.id, row.processes ?? []);
    migratePending();
  }

  /** Reads `dock.migrated` once the record has loaded; an unmigrated record becomes `migration`. */
  async function loadMigration(signal: AbortSignal): Promise<void> {
    const migrated = await tryRequest<{ key: string; value: string | null }>(
      'ui:pref:get', { key: KEY_MIGRATED },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    if (signal.aborted) return;
    if (!migrated.ok || migrated.value.value === '1') { endMigration(); return; }
    migration = new Map([...byDesktop].map(([d, ids]) => [d, [...ids]]));
    migratePending();
  }

  /**
   * Moves the record's docked processes to the daemons that own them: each becomes a `drawer` placement, written only
   * for a process its desktop's listed row holds with no placement yet. `dock.migrated` is set when every recorded
   * desktop has been listed and every write accepted; a refusal leaves it unset, so the next start retries.
   */
  function migratePending(): void {
    const signal = lifetime?.signal;
    if (!migration || !signal) return;
    for (const [desktopId, ids] of [...migration]) {
      const listed = listedRows.get(desktopId);
      if (!listed) continue;
      migration.delete(desktopId);
      for (const processId of ids) {
        // Moved to another desktop while this window was closed: it is in that one's row, still with no placement.
        const row = listed.find((p) => p.id === processId) ?? listedElsewhere(processId);
        // Absent: its owner has no such process. Placed: the daemon already holds where it sits. Not docked here any
        // more: the user took it out while the listing was on its way.
        if (!row || row.placement?.kind || !isDocked(desktopId, processId)) continue;
        migrationWrites += 1;
        void tryRequest('desktop:setPlacement', { processId, placement: 'drawer' }, { signal }).then((o) => {
          if (signal.aborted) return;
          migrationWrites -= 1;
          if (!o.ok) migrationRefused = true;
          finishMigration();
        });
      }
    }
    finishMigration();
  }

  function listedElsewhere(processId: string): ListedProcess | undefined {
    for (const processes of listedRows.values()) {
      const row = processes.find((p) => p.id === processId);
      if (row) return row;
    }
    return undefined;
  }

  function finishMigration(): void {
    if (!migration || migration.size > 0 || migrationWrites > 0) return;
    if (migrationRefused) console.warn('[dock] some docked processes could not be moved to their desktops; will retry next start');
    else send('ui:pref:set', { key: KEY_MIGRATED, value: '1' });
    endMigration();
  }

  /** Nothing more to move in this window's life: the rows are not kept. */
  function endMigration(): void {
    migration = null;
    migrationOver = true;
    listedRows.clear();
  }

  /** The rail is on screen: it holds something (or was opened empty), and the user has not hidden it. */
  function isVisible(): boolean {
    return !hidden && (openedEmpty || dockedCount > 0);
  }

  function setHidden(next: boolean): void {
    if (hidden !== next) {
      hidden = next;
      flushSync();
    }
    if (loaded) send('ui:pref:set', { key: KEY_HIDDEN, value: String(next) });
  }

  /**
   * Called from the rail's own effect, which is already inside a flush — so no flushSync here.
   * A rail the user put away stays away however much arrives: new work is counted (the status
   * bar's DOCK lights up), never shown.
   */
  function setContentCount(next: number, desktopId?: string, held = 0, background = 0): void {
    if (desktopId) scope = desktopId;
    dockedCount = held;
    backgroundItems = background;
    if (next === contentCount) return;
    contentCount = next;
  }

  /** The user docked something: take the rail out of hiding. Collapse is left as the user set it. */
  function reveal(): void {
    if (!hidden) return;
    setHidden(false);
  }

  /** Show the rail at full width — an explicit ask, such as the notification bell. */
  function open(): void {
    openedEmpty = true;
    setHidden(false);
    // "Show the dock" with every column closed would show nothing.
    if (scope && drawnFor(scope).length === 0) showColumns(scope);
    if (collapsed) setCollapsed(false);
  }

  /** Put the rail away — the drawer's ×, the status bar's ⋯ menu, a key. It stays away (see the header). */
  function hide(): void {
    openedEmpty = false;
    setHidden(true);
  }

  /** The status bar's toggle: put the rail away if it is showing, otherwise open it. */
  function toggleVisible(): void {
    if (isVisible()) hide();
    else open();
  }

  /**
   * Out of the drawer. It drops in at the END of its desktop's process list (the daemon's
   * SetPlacement moves its row there; desktop.svelte.ts onPlacement mirrors it) and adds no pane:
   * whoever undocked it decides where it shows — a click on its card brings it to the front, a
   * tmux split lays it out beside its own new pane (tmux-panes.ts).
   */
  function undock(desktopId: string, processId: string): void {
    const current = dockedFor(desktopId);
    if (!current.includes(processId)) return;
    if (dockingOnly) {
      console.warn(`[dock] a dock key tried to take ${processId} off the dock; it stays`);
      return;
    }
    const remaining = current.filter((id) => id !== processId);
    const next = new Map(byDesktop);
    if (remaining.length > 0) next.set(desktopId, remaining);
    else next.delete(desktopId);
    setDocked(next);
    sendLayoutCommand('desktop:setPlacement', { processId, placement: 'pane' });
    notifyPlacement(desktopId, processId, 'pane', 'local');
  }

  let dockingOnly = false;
  /**
   * Runs `act` with undocking refused: the dock chords (dock-chord.ts) send something TO the dock, and
   * nothing that follows from them — a new front, a merge — may take another process off it.
   */
  function onlyDocking<T>(act: () => T): T {
    const before = dockingOnly;
    dockingOnly = true;
    try { return act(); } finally { dockingOnly = before; }
  }

  /**
   * The user's own order for a desktop's docked processes (drag-to-sort, Alt+arrows). Only ids
   * already docked there are taken, in the order given; any docked id the caller left out keeps
   * its place after them, so a reorder racing a dock never drops a card. Placement (drawer/pane) is
   * the daemon's and is unchanged; the order is this window's preference, kept with the dock record.
   */
  function reorder(desktopId: string, order: readonly string[]): void {
    const current = dockedFor(desktopId);
    const named = order.filter((id, i) => current.includes(id) && order.indexOf(id) === i);
    const next = [...named, ...current.filter((id) => !named.includes(id))];
    if (next.join('\u001f') === current.join('\u001f')) return;
    setDocked(new Map(byDesktop).set(desktopId, next));
  }

  /**
   * Ctrl+Shift+F: put the keyboard on `processId`'s card in this desktop's dock, bringing the rail
   * out (expanded) if it was put away or collapsed. False when it is not docked there — the caller
   * says so instead.
   */
  function requestFocus(desktopId: string, processId: string | null): boolean {
    if (!desktopId || !processId || !isDocked(desktopId, processId)) return false;
    if (hidden || collapsed || !isVisible()) open();
    showProcess(desktopId, processId);
    focusRequest = { desktopId, processId, seq: ++focusSeq };
    flushSync();
    return true;
  }

  /** The most recently docked process on a desktop, if any (see `lastDocked`). */
  function lastDockedFor(desktopId: string | null | undefined): string | null {
    return desktopId ? (lastDocked.get(desktopId) ?? null) : null;
  }

  /** Remember where the keyboard was before going into the dock; null forgets. */
  function rememberReturn(el: HTMLElement | null): void {
    returnTo = el;
  }

  /** Where Esc goes back to (once). */
  function takeReturn(): HTMLElement | null {
    const el = returnTo;
    returnTo = null;
    return el;
  }

  function toggle(desktopId: string, processId: string): void {
    if (isDocked(desktopId, processId)) undock(desktopId, processId);
    else dock(desktopId, processId);
  }

  /**
   * Drop entries for processes that no longer exist. Called with the desktop's live process
   * ids, so an exited-and-reaped process cannot leave a card behind pointing at nothing.
   * A process that is merely detached or exited still EXISTS and keeps its card — the rail is
   * where you go to notice that, and silently removing it would hide the outcome.
   */
  function reconcile(desktopId: string, liveProcessIds: readonly string[]): void {
    const current = dockedFor(desktopId);
    if (current.length === 0) return;
    const live = new Set(liveProcessIds);
    const kept = current.filter((id) => live.has(id));
    if (kept.length === current.length) return;
    const next = new Map(byDesktop);
    if (kept.length > 0) next.set(desktopId, kept);
    else next.delete(desktopId);
    setDocked(next);
  }

  /** Forget a whole desktop's rail — used when the desktop itself is gone. */
  function forgetDesktop(desktopId: string): void {
    lastDocked.delete(desktopId);
    showColumns(desktopId);
    if (columnsByDesktop.has(desktopId)) {
      const next = new Map(columnsByDesktop);
      next.delete(desktopId);
      columnsByDesktop = next;
    }
    if (!byDesktop.has(desktopId)) return;
    const next = new Map(byDesktop);
    next.delete(desktopId);
    setDocked(next);
  }

  function setWidth(next: number): void {
    const clamped = Math.min(DOCK_MAX_WIDTH, Math.max(DOCK_MIN_WIDTH, Math.round(next)));
    flushSync(() => {
      width = clamped;
    });
    if (loaded) send('ui:pref:set', { key: KEY_WIDTH, value: String(clamped) });
  }

  function resetWidth(): void {
    setWidth(DOCK_DEFAULT_WIDTH);
  }

  function setCollapsed(next: boolean): void {
    flushSync(() => {
      collapsed = next;
    });
    if (loaded) send('ui:pref:set', { key: KEY_COLLAPSED, value: String(next) });
  }

  function toggleCollapsed(): void {
    setCollapsed(!collapsed);
  }

  function setTasksColumn(next: TasksColumnMode): void {
    flushSync(() => { tasksColumn = next; });
    if (loaded) send('ui:pref:set', { key: KEY_TASKS_COLUMN, value: next });
  }

  function setWorkHidden(next: boolean): void {
    flushSync(() => { workHidden = next; });
    if (loaded) send('ui:pref:set', { key: KEY_WORK, value: next ? 'hidden' : 'shown' });
  }

  /** How an item of background work is drawn: as the user chose for its command, else as the session server says. */
  function itemView(item: Pick<WorkItem, 'commandKey' | 'view'>): WorkView {
    return (item.commandKey !== null ? itemViews[item.commandKey] : undefined) ?? item.view;
  }

  function setItemView(commandKey: string, next: WorkView): void {
    flushSync(() => { itemViews = { ...itemViews, [commandKey]: next }; });
    if (loaded) send('ui:pref:set', { key: KEY_ITEM_VIEWS, value: JSON.stringify(itemViews) });
  }

  /** Applies one stored value. Absent, corrupt or out-of-range values leave the default. */
  function applyStored(key: string, value: string | null): void {
    if (value == null) return;
    if (key === KEY_DOCKED) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const next = new Map<string, string[]>();
          for (const [desktopId, ids] of Object.entries(parsed as Record<string, unknown>)) {
            if (Array.isArray(ids)) {
              const clean = ids.filter((id): id is string => typeof id === 'string');
              if (clean.length > 0) next.set(desktopId, clean);
            }
          }
          flushSync(() => {
            byDesktop = next;
          });
        }
      } catch {
        // A corrupt entry reads as "nothing docked", never as a crash on startup.
      }
    } else if (key === KEY_WIDTH) {
      const w = parseInt(value, 10);
      if (Number.isFinite(w) && w >= DOCK_MIN_WIDTH && w <= DOCK_MAX_WIDTH) {
        flushSync(() => {
          width = w;
        });
      }
    } else if (key === KEY_COLLAPSED) {
      flushSync(() => {
        collapsed = value === 'true';
      });
    } else if (key === KEY_COLUMN_WIDTHS) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const next: Record<string, number> = {};
          for (const [id, w] of Object.entries(parsed as Record<string, unknown>)) {
            if (typeof w === 'number' && Number.isFinite(w)) next[id] = w;
          }
          columnWidths = next;
          flushSync();
        }
      } catch { /* a corrupt entry keeps the defaults */ }
    } else if (key === KEY_COLLAPSED_COLUMNS) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (Array.isArray(parsed)) {
          collapsedColumns = parsed.filter((id): id is string => typeof id === 'string');
          flushSync();
        }
      } catch { /* a corrupt entry keeps the defaults */ }
    } else if (key === KEY_VIEW) {
      if (isDockView(value)) {
        view = value;
        flushSync();
      }
    } else if (key === KEY_HIDDEN_COLUMNS) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          hiddenColumns = Object.fromEntries(Object.entries(parsed as Record<string, unknown>)
            .filter((e): e is [string, string[]] => Array.isArray(e[1]) && e[1].every((id) => typeof id === 'string')));
          flushSync();
        }
      } catch { /* a corrupt entry keeps the default: everything drawn */ }
    } else if (key === KEY_HIDDEN) {
      hidden = value === 'true';
      flushSync();
    } else if (key === KEY_TASKS_COLUMN) {
      if (isTasksColumnMode(value)) {
        tasksColumn = value;
        // It listed the background work too: put away, that stays put away.
        if (!workStored) workHidden = value === 'hidden';
        flushSync();
      }
    } else if (key === KEY_WORK) {
      if (value === 'hidden' || value === 'shown') {
        workStored = true;
        workHidden = value === 'hidden';
        flushSync();
      }
    } else if (key === KEY_ITEM_VIEWS) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          itemViews = Object.fromEntries(Object.entries(parsed as Record<string, unknown>)
            .filter((e): e is [string, WorkView] => e[1] === 'mini' || e[1] === 'icon'));
          flushSync();
        }
      } catch { /* a corrupt entry keeps the defaults */ }
    }
  }

  function initialize(): void {
    cleanup();
    const controller = new AbortController();
    lifetime = controller;

    // Only flip `loaded` once every key has SETTLED. Persisting after the first reply would write
    // this store's defaults over the keys whose values are still in flight — the same trap the
    // sidebar's width/collapsed pair documents. Settled, not replied: a key whose reply is lost or
    // fails keeps its default once rpc.ts's silence deadline ends it. Gating on replies alone
    // meant one dropped `ui:pref:value` left `loaded` false, and the rail was never saved again.
    const keys = [KEY_DOCKED, KEY_WIDTH, KEY_COLLAPSED, KEY_HIDDEN, KEY_COLUMN_WIDTHS, KEY_COLLAPSED_COLUMNS, KEY_VIEW, KEY_HIDDEN_COLUMNS, KEY_TASKS_COLUMN, KEY_WORK, KEY_ITEM_VIEWS];
    let settled = 0;
    let recordRead = false;
    for (const key of keys) {
      void tryRequest<{ key: string; value: string | null }>(
        'ui:pref:get', { key },
        { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal: controller.signal }
      ).then((outcome) => {
        if (controller.signal.aborted) return;
        if (key === KEY_DOCKED) recordRead = outcome.ok;
        if (outcome.ok) applyStored(key, outcome.value.value ?? null);
        else console.warn(`[dock] could not load ${key}, using the default: ${outcome.error.message}`);
        settled += 1;
        if (settled >= keys.length) {
          loaded = true;
          // A record that could not be read is not an empty one: the move waits for the next start.
          if (recordRead) void loadMigration(controller.signal);
          else endMigration();
        }
      });
    }
  }

  function cleanup(): void {
    lifetime?.abort();
    lifetime = null;
    loaded = false;
    endMigration();
    migrationOver = false;
    migrationWrites = 0;
    migrationRefused = false;
    byDesktop = new Map();
    columnsByDesktop = new Map();
    columnByProcess = new Map();
    columnWidths = {};
    collapsedColumns = [];
    view = 'both';
    hiddenColumns = {};
    hiddenDocked = { count: 0, needsUser: 0 };
    scope = null;
    width = DOCK_DEFAULT_WIDTH;
    collapsed = false;
    contentCount = 0;
    backgroundItems = 0;
    workHidden = false;
    workStored = false;
    itemViews = {};
    tasksColumn = 'collapsed';
    dockedCount = 0;
    hidden = false;
    openedEmpty = false;
    drawn = false;
    lastDocked.clear();
    focusRequest = null;
    returnTo = null;
  }

  return {
    get width() {
      return width;
    },
    /** Drawn collapsed: the strip of its cards' rings, by the user's choice. */
    get collapsed() {
      return collapsed;
    },
    get visible() {
      return isVisible();
    },
    /** Said by the rail: what it cannot show now has its place in the status bar. */
    get drawn() {
      return drawn;
    },
    setDrawn(next: boolean) {
      drawn = next;
    },
    /** The user put the rail away (persisted; only the user's own asks bring it back). */
    get hidden() {
      return hidden;
    },
    get contentCount() {
      return contentCount;
    },
    /** How the Tasks column is drawn (shown, a strip, hidden): the user's, persisted per window. */
    get tasksColumn() {
      return tasksColumn;
    },
    setTasksColumn,
    /** Whether the user put background work out of the dock. */
    get workHidden() {
      return workHidden;
    },
    setWorkHidden,
    /** Background work right now, drawn or not (the ⋯ dot when it is hidden). */
    get backgroundItems() {
      return backgroundItems;
    },
    itemView,
    setItemView,
    isColumnHidden(desktopId: string, columnId: string): boolean {
      return (hiddenColumns[desktopId] ?? []).includes(columnId);
    },
    setContentCount,
    /** Listen for processes moving between the dock and the panes; returns the unsubscribe. */
    onPlacement(listener: PlacementListener): () => void {
      placementListeners.add(listener);
      return () => placementListeners.delete(listener);
    },
    /** The pending "keyboard into the dock" request (DockSidebar acts on it). */
    get focusRequest() {
      return focusRequest;
    },
    requestFocus,
    lastDockedFor,
    rememberReturn,
    takeReturn,
    reveal,
    open,
    hide,
    toggleVisible,
    dockedFor,
    isDocked,
    dock,
    undock,
    onlyDocking,
    reorder,
    toggle,
    applyPlacement,
    desktopsListed,
    columnsFor,
    columnOf,
    dockedInColumn,
    applyDockColumns,
    setColumns,
    addColumn,
    removeColumn,
    setColumnType,
    moveColumn,
    moveToColumn,
    /** What this window shows of a dock: minis and icons, or every terminal as one of them. */
    get view() {
      return view;
    },
    setView,
    drawnFor,
    dockedInDrawn,
    hideColumn,
    showColumns,
    showHidden,
    /** What is docked on the desktop in front and in no drawn column (the status bar's way back). */
    get hiddenDocked() {
      return hiddenDocked;
    },
    setHiddenDocked(count: number, needsUser: number): void {
      if (hiddenDocked.count !== count || hiddenDocked.needsUser !== needsUser) hiddenDocked = { count, needsUser };
    },
    columnWidth,
    setColumnWidth,
    resetColumnWidth,
    isColumnCollapsed,
    setColumnCollapsed,
    reconcile,
    forgetDesktop,
    setWidth,
    resetWidth,
    setCollapsed,
    toggleCollapsed,
    initialize,
    cleanup
  };
}

export const dockStore = createDockStore();
