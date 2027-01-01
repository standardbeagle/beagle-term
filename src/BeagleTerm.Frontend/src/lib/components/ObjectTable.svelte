<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { flushSync, onMount } from 'svelte';
  import type { ObjectData, ChildrenResultPayload, ColumnDef } from '$lib/types';
  import { send, on } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { formatBytes } from '$lib/stores/transfer.svelte';
  import { processIdOf } from '$lib/utils/object-actions';
  import { ObjectRowActions } from './object-row-actions.svelte';
  import FileListing from './file-listing/FileListing.svelte';
  import FileTransferStatus from './file-listing/FileTransferStatus.svelte';
  import { isFileKind } from './file-listing/file-entry';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { VIRTUAL_MIN_ROWS, covers, keepInPlace, scrollParentOf, windowAround, windowFor, type RowWindow } from './file-listing/row-window';
  import {
    EMPTY_VIEW, MAX_GROUPED_ROWS, applyView, cellText as gridCellText, cellTitle, detailValue, groupRows, isDefaultView, tableColumns,
    nextSort, type GridView
  } from './object-grid/grid-view';
  import { editableCells, planEdit, prefillInput, runOnProducer, selectRows, type EditableCell } from './object-grid/grid-client';
  import RowDetails from './object-grid/RowDetails.svelte';
  import GridToolbar from './object-grid/GridToolbar.svelte';
  import EditConfirmCard from './object-grid/EditConfirmCard.svelte';
  import { gridEditing } from '$lib/stores/object-preferences.svelte';

  interface Props {
    objects: ObjectData[];
    /** Session-manager id of the process that produced these objects. Everything a row can
     *  do — expand, run a command, download, open, watch — MUST happen on the producing
     *  session, so a WSL/SSH listing acts on its own host and not on whichever session is in
     *  front by the time the user clicks. Falls back to the active foreground process only
     *  for callers that don't (yet) thread it. */
    sessionManagerId?: string;
    /** Stable identity of this output (execution + group), for state that must outlive the
     *  component — a file listing's own view mode survives a desktop switch by it. */
    viewKey?: string;
    /** Rows that are a record, not live results (an X-ray stage's samples): no selection, no edits. */
    readOnly?: boolean;
    /** Rows drawn struck through, with `markedLabel` as their tooltip (an X-ray stage's dropped samples). */
    markedIds?: ReadonlySet<string>;
    markedLabel?: string;
  }

  let { objects, sessionManagerId, viewKey, readOnly = false, markedIds, markedLabel }: Props = $props();

  // Row actions (run, open, download) — shared with the file listing, so the two never route an
  // action differently. Everything happens on the session that PRODUCED the rows.
  const rowActions = new ObjectRowActions(() => sessionManagerId);
  const producingSessionManagerId = () => rowActions.producingSessionManagerId();
  const isRemoteSession = $derived(rowActions.isRemote);

  // Track expanded states
  let treeExpandedRows = $state<Set<string>>(new Set());
  let infoExpandedRows = $state<Set<string>>(new Set());
  let loadingRows = $state<Set<string>>(new Set());
  let childrenCache = $state<Map<string, ObjectData[]>>(new Map());

  // Keyboard tree navigation (roving tabindex over the flattened visible rows).
  let focusedId = $state<string | null>(null);
  // @ts-ignore bound via bind:this in template
  let gridEl = $state<HTMLDivElement>(undefined!);

  // Live process updates. The watch is THIS table's: its id is on every message, so two tables
  // watching at once neither read each other's numbers nor end each other's watch.
  const watchId = crypto.randomUUID();
  let processUpdates = $state<Map<number, ProcessUpdateData>>(new Map());
  // One poll's `process:updated` messages, applied together (see the handler). Plain: not rendered.
  const pendingProcessUpdates = new Map<number, ProcessUpdateData>();
  let processUpdateTimer: ReturnType<typeof setTimeout> | null = null;
  const PROCESS_UPDATE_BATCH_MS = 50;
  let watchedPids = $state<Set<number>>(new Set());
  let isWatching = $state(false);
  let watchError = $state<string | null>(null);
  // Plain, not $state: read in the unmount teardown, where signals show pre-batch values.
  let watchRequested = false;

  interface ProcessUpdateData {
    /** Null when the host will not disclose the process's CPU time. */
    cpuPercent: number | null;
    workingSet: number;
    threadCount: number;
    handleCount: number;
    lastUpdate: number;
  }

  function isProcessKind(kind: string): boolean {
    return kind === 'process' || kind === 'processEntry';
  }

  // Check if we have process objects
  const hasProcesses = $derived(objects.some(obj => isProcessKind(obj.kind)));

  // Get PIDs from process objects
  function getProcessPids(): number[] {
    return objects
      .filter(obj => isProcessKind(obj.kind))
      .map(processIdOf)
      .filter((pid): pid is number => pid !== null);
  }

  /** A directory listing — every row a file-system entry — renders as a FileListing. */
  const isFileListing = $derived(objects.length > 0 && objects.every((o) => isFileKind(o.kind)));

  const columns = $derived(tableColumns(objects));
  const hasColumns = $derived(columns.length > 0);

  // --- Two-way grid: filter / sort / group inline; selection as $sel; cell edits through Set-* --------------
  let view = $state<GridView>({ ...EMPTY_VIEW });
  /** The rows in the order and subset the view shows (the command's own rows when the view is the default). */
  const viewObjects = $derived(isDefaultView(view) ? objects : applyView(objects, columns, view));
  const groupTooLarge = $derived(view.groupBy !== null && viewObjects.length > MAX_GROUPED_ROWS);
  const grouped = $derived(view.groupBy !== null && !groupTooLarge ? groupRows(viewObjects, view.groupBy) : null);
  /** Selection and edits: live results of a session, with the preference on. */
  const interactive = $derived(!readOnly && gridEditing.value && !!sessionManagerId);
  let collapsedGroups = $state<Set<string>>(new Set());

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
    const visible = viewObjects.map(o => o.id);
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
    const ids = viewObjects.filter(o => selectedIds.has(o.id)).map(o => o.id);
    const outcome = await selectRows(producingSessionManagerId(), ids);
    if (ids.length === 0) { selectionNote = null; flushSync(); return; }
    if (!outcome.ok) selectionNote = `$sel not set: ${outcome.error}`;
    else if (outcome.value.missing.length > 0) {
      selectionNote = `${outcome.value.count} in $${outcome.value.variable}; ${outcome.value.missing.length} no longer held (run the command again)`;
    } else selectionNote = `${outcome.value.count} in $${outcome.value.variable}`;
    flushSync();
  }

  async function pipeSelection() {
    if (await prefillInput(producingSessionManagerId(), '$sel | ')) return;
    selectionNote = 'The session these rows came from is not connected';
    flushSync();
  }

  // Which cells can be edited, by row type: the daemon is asked once per type, with a row of that type — and
  // only once the user reaches for the grid (pointer or focus), so a listing nobody touches costs no request.
  let editableByType = $state<Record<string, EditableCell[]>>({});
  const askedTypes = new Set<string>();

  async function ensureEditableKnown(): Promise<void> {
    if (!interactive || !hasColumns) return;
    const ask: string[] = [];
    const typeOfRow = new Map<string, string>();
    for (const o of objects) {
      if (askedTypes.has(o.typeName)) continue;
      askedTypes.add(o.typeName);
      ask.push(o.id);
      typeOfRow.set(o.id, o.typeName);
      if (ask.length >= 8) break;
    }
    if (ask.length === 0) return;
    const cells = await editableCells(producingSessionManagerId(), ask);
    const next = { ...editableByType };
    let changed = false;
    for (const [rowId, list] of Object.entries(cells)) {
      const typeName = typeOfRow.get(rowId);
      if (typeName && list.length > 0) { next[typeName] = list; changed = true; }
    }
    if (changed) { editableByType = next; flushSync(); }
  }

  function editableFor(obj: ObjectData, col: ColumnDef): EditableCell | undefined {
    if (!interactive) return undefined;
    return editableByType[obj.typeName]?.find(c => c.property === col.name);
  }

  let editing = $state<{ rowId: string; column: string; value: string; cell: EditableCell } | null>(null);
  let confirmEdit = $state<{ command: string; running: boolean; error: string | null } | null>(null);
  let editError = $state<string | null>(null);

  function rawValue(obj: ObjectData, col: ColumnDef): string {
    const prop = obj.properties?.[col.name];
    if (prop === null || prop === undefined) return cellValue(obj, col);
    if (typeof prop === 'object') return cellValue(obj, col);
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
    const plan = await planEdit(producingSessionManagerId(), e.rowId, e.cell.property, e.value);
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
    const sent = await runOnProducer(producingSessionManagerId(), c.command);
    confirmEdit = sent ? null : { ...c, running: false, error: 'The command could not be sent: its session is not connected' };
    flushSync();
  }

  function editKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter') { event.preventDefault(); event.stopPropagation(); void commitEdit(); }
    else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); editing = null; }
  }

  function sortBy(column: string) {
    view = { ...view, ...nextSort(view, column) };
  }

  function toggleGroup(key: string) {
    const next = new Set(collapsedGroups);
    if (next.has(key)) next.delete(key);
    else next.add(key);
    collapsedGroups = next;
  }

  onMount(() => {
    const unsubs: (() => void)[] = [];
    // Delayed work (the process-update batch); cleared on unmount.
    const cleanupTimers = new Set<ReturnType<typeof setTimeout>>();
    const stopRowActions = rowActions.start();

    // `children:result` is awaited by toggleTreeExpand through the shared RPC layer — no
    // broadcast subscription needed, and a request that never answers now clears its spinner
    // instead of leaving the row loading forever.

    // Process metrics for THIS table's watch. Anything without our watchId is another table's,
    // or a PTY's `process:exited` (same message name, keyed by processId) — not ours.
    unsubs.push(on<{
      watchId?: string;
      pid: number;
      processName: string;
      cpuPercent: number | null;
      workingSet: number;
      threadCount: number;
      handleCount: number;
    }>('process:updated', (payload) => {
      if (payload.watchId !== watchId) return;
      // The host sends one message per watched pid per poll. Copying the whole map and flushing
      // the table for each was O(n) per message — O(n²) work every second for a listing of n
      // processes, for as long as Live was on. One poll's updates are applied together.
      pendingProcessUpdates.set(payload.pid, {
        cpuPercent: payload.cpuPercent,
        workingSet: payload.workingSet,
        threadCount: payload.threadCount,
        handleCount: payload.handleCount,
        lastUpdate: Date.now()
      });
      if (processUpdateTimer !== null) return;
      processUpdateTimer = setTimeout(() => {
        if (processUpdateTimer !== null) cleanupTimers.delete(processUpdateTimer);
        processUpdateTimer = null;
        if (pendingProcessUpdates.size === 0) return;
        const next = new Map(processUpdates);
        for (const [pid, update] of pendingProcessUpdates) next.set(pid, update);
        pendingProcessUpdates.clear();
        processUpdates = next;
        flushSync();
      }, PROCESS_UPDATE_BATCH_MS);
      cleanupTimers.add(processUpdateTimer);
    }));

    unsubs.push(on<{ watchId?: string; pid: number }>('process:exited', (payload) => {
      if (payload.watchId !== watchId) return;
      pendingProcessUpdates.delete(payload.pid);
      processUpdates = new Map([...processUpdates].filter(([pid]) => pid !== payload.pid));
      watchedPids = new Set([...watchedPids].filter(p => p !== payload.pid));
      if (watchedPids.size === 0) isWatching = false; // the backend ends a watch with nothing left
      flushSync();
    }));

    // The host stopped answering, or cannot sample at all: say so instead of a frozen "Live".
    unsubs.push(on<{ watchId?: string; error: string }>('process:watchError', (payload) => {
      if (payload.watchId !== watchId) return;
      stopWatchingLocally();
      watchError = payload.error;
      flushSync();
    }));

    return () => {
      unsubs.forEach(u => u());
      stopRowActions();
      cleanupTimers.forEach(id => clearTimeout(id));
      cleanupTimers.clear();
      processUpdateTimer = null;
      pendingProcessUpdates.clear();
      if (selectionTimer !== null) clearTimeout(selectionTimer);
      selectionTimer = null;
      // End this table's watch — and only this table's.
      if (watchRequested) send('process:unwatch', { watchId });
    };
  });

  async function toggleTreeExpand(obj: ObjectData) {
    if (!obj.isExpandable || !obj.path) return;

    if (treeExpandedRows.has(obj.id)) {
      treeExpandedRows = new Set([...treeExpandedRows].filter(r => r !== obj.id));
      return;
    }

    treeExpandedRows = new Set([...treeExpandedRows, obj.id]);
    if (childrenCache.has(obj.path)) return;

    const path = obj.path;
    loadingRows = new Set([...loadingRows, obj.id]);
    // Route children to the session that PRODUCED these objects, not the current
    // foreground process. They diverge when the listing is in scrollback while a
    // different (often local) session is foreground — which made a WSL/SSH listing's
    // children get listed on the local host (wrong schema + wrong data). The backend
    // defaults a missing sessionManagerId to the LOCAL session, so always send the
    // producing id; fall back to the foreground only when it wasn't threaded through.
    const smId = producingSessionManagerId();

    const outcome = await tryRequest<ChildrenResultPayload>(
      'sm:children',
      { path, ...(smId ? { sessionManagerId: smId } : {}) },
      { resultTypes: ['children:result'] }
    );

    // The spinner clears on every route, including failure — a row that cannot be expanded
    // must stop claiming it is loading.
    loadingRows = new Set([...loadingRows].filter(id => id !== obj.id));
    if (!outcome.ok) {
      // On the row, not the console: an expand that failed used to look like an empty folder.
      // Collapsed again, so the next click on the arrow is the retry.
      childErrors = new Map(childErrors).set(obj.id, outcome.error.message);
      treeExpandedRows = new Set([...treeExpandedRows].filter(r => r !== obj.id));
      flushSync();
      return;
    }
    if (childErrors.has(obj.id)) {
      const next = new Map(childErrors);
      next.delete(obj.id);
      childErrors = next;
    }
    childrenCache = new Map(childrenCache).set(outcome.value.path, outcome.value.children);
  }

  /** The last failed `sm:children` per row, shown under it until an expand succeeds. */
  let childErrors = $state<Map<string, string>>(new Map());

  function toggleInfoExpand(obj: ObjectData) {
    if (infoExpandedRows.has(obj.id)) {
      infoExpandedRows = new Set([...infoExpandedRows].filter(r => r !== obj.id));
    } else {
      infoExpandedRows = new Set([...infoExpandedRows, obj.id]);
    }
  }

  function getAlignClass(align?: string): string {
    if (align === 'right') return 'align-right';
    if (align === 'center') return 'align-center';
    return '';
  }

  /**
   * Resolve the value for a header column on a given row by COLUMN IDENTITY, not
   * grid position. Children fetched via sm:children can carry a different column
   * schema (count/order) than the root listing whose columns define the grid +
   * header; rendering their `columnValues` positionally made cells land under the
   * wrong headers and shifted the icons/actions cells out of alignment. Looking the
   * value up by the row's own column name (then its property bag, then displayName)
   * keeps every row aligned to the shared header regardless of its native shape.
   */
  function cellValue(obj: ObjectData, col: ColumnDef): string {
    return gridCellText(obj, col);
  }

  function getKindIcon(kind: string, obj?: ObjectData): string {
    if (kind === 'fileEntry') {
      return obj?.properties?.IsDirectory ? '📁' : '📄';
    }
    const icons: Record<string, string> = {
      fileInfo: '📄',
      directoryInfo: '📁',
      process: '⚙️',
      generic: '📋',
      gitCommit: '●',
      gitBranch: '⑂',
      gitRemote: '☁',
      gitStatus: '◎',
      gitDiff: '±',
      gitStash: '⊟',
      gitReflog: '↺',
      gitBlame: '⊜',
      gitTag: '⚑',
      gitDag: '◆'
    };
    return icons[kind] || '📋';
  }

  function getChildren(obj: ObjectData): ObjectData[] {
    if (!obj.path) return [];
    return childrenCache.get(obj.path) ?? [];
  }

  // --- Keyboard tree navigation ------------------------------------------

  interface VisibleRow { obj: ObjectData; depth: number; parentId: string | null; }

  // Depth-first flattening of every currently-rendered row, in display order.
  // Mirrors the objectRow snippet's recursion so arrow-key indices line up
  // exactly with what's on screen.
  const visibleRows = $derived.by<VisibleRow[]>(() => {
    const acc: VisibleRow[] = [];
    const walk = (list: ObjectData[], depth: number, parentId: string | null) => {
      for (const obj of list) {
        acc.push({ obj, depth, parentId });
        if (treeExpandedRows.has(obj.id)) {
          const kids = getChildren(obj);
          if (kids.length) walk(kids, depth + 1, obj.id);
        }
      }
    };
    walk(grouped ? grouped.flatMap(g => collapsedGroups.has(g.key) ? [] : g.rows) : viewObjects, 0, null);
    return acc;
  });

  // A big table keeps only the rows near the viewport in the DOM, between two spacers sized at the measured row
  // height (row-window.ts, as the file listing does). 5,000 generic objects were 5,000 live subgrid rows that Svelte
  // walked on every streamed flush: seconds of long tasks before the prompt came back.
  // Grouped rows are drawn whole (MAX_GROUPED_ROWS bounds them): a group header is not a row the window counts.
  const virtual = $derived(!grouped && visibleRows.length > VIRTUAL_MIN_ROWS);
  let win = $state<RowWindow>({ start: 0, end: 160 });
  let rowH = $state(0);
  /** The input mode `rowH` was measured in: rows are taller for a finger. */
  let rowTouch = false;
  // @ts-ignore bound via bind:this in template
  let topSpacer = $state<HTMLDivElement>(undefined!);
  const winStart = $derived(virtual ? Math.min(win.start, visibleRows.length) : 0);
  const winEnd = $derived(virtual ? Math.min(win.end, visibleRows.length) : visibleRows.length);
  const windowRows = $derived(virtual ? visibleRows.slice(winStart, winEnd) : []);

  /** Moves the window to what the scroller shows, when it has scrolled past the rendered part. */
  function placeWindow() {
    if (!virtual || !topSpacer || !gridEl) return;
    if (!rowH || rowTouch !== inputMode.touch) {
      const r = gridEl.querySelector<HTMLElement>('.row[data-tree-row], .fallback-row');
      const h = r?.getBoundingClientRect().height ?? 0;
      if (r && h > 0) {
        rowTouch = inputMode.touch;
        // The spacer above is sized with it: without the scroll the view would land hundreds of rows away.
        if (rowH && h !== rowH) keepInPlace(r, () => flushSync(() => { rowH = h; }));
        else rowH = h;
      }
    }
    const scroller = scrollParentOf(gridEl);
    const view = scroller ? scroller.getBoundingClientRect() : { top: 0, bottom: window.innerHeight };
    const total = visibleRows.length;
    const wanted = windowFor(total, rowH, topSpacer.getBoundingClientRect().top, view.top, view.bottom);
    if (!covers(win, wanted, total)) win = wanted;
  }

  let placeQueued = false;
  function queuePlace() {
    if (placeQueued) return;
    placeQueued = true;
    requestAnimationFrame(() => { placeQueued = false; placeWindow(); });
  }

  $effect(() => {
    if (!virtual || !gridEl) return;
    const scroller = scrollParentOf(gridEl);
    const target: HTMLElement | Window = scroller ?? window;
    target.addEventListener('scroll', queuePlace, { passive: true });
    window.addEventListener('resize', queuePlace);
    queuePlace();
    return () => {
      target.removeEventListener('scroll', queuePlace);
      window.removeEventListener('resize', queuePlace);
    };
  });
  // The table grew (it streams) or a row expanded: the terminal may have followed it without a scroll event here.
  $effect(() => { if (virtual) { void visibleRows; void inputMode.touch; queuePlace(); } });

  // Row that owns the single tab stop (roving tabindex). Falls back to the
  // first row so the tree is reachable via Tab before anything is focused.
  const effectiveFocusId = $derived(focusedId ?? visibleRows[0]?.obj.id ?? null);

  // A fresh command replaces `objects` — drop stale focus so we don't point at
  // a row that no longer exists.
  $effect(() => {
    objects;
    focusedId = null;
  });

  function focusRow(id: string | null) {
    focusedId = id;
    if (!id || !gridEl) return;
    if (virtual) {
      const idx = visibleRows.findIndex((r) => r.obj.id === id);
      if (idx >= 0 && (idx < winStart || idx >= winEnd)) {
        win = windowAround(idx, visibleRows.length);
        flushSync();
      }
    }
    requestAnimationFrame(() => {
      const el = gridEl?.querySelector<HTMLElement>(`[data-tree-row="${CSS.escape(id)}"]`);
      el?.focus();
      el?.scrollIntoView({ block: 'nearest' });
    });
  }

  function handleTreeKeydown(event: KeyboardEvent) {
    const action = keybindingsStore.matchTreeAction(event);
    if (!action) return;

    // Inner interactive controls own their own keys — typing in an input, activating
    // a button, arrow-stepping within a field. Never hijack ANY tree key (arrows,
    // Home/End, Enter/Space, the `i` info toggle) when focus is on one; previously
    // only tree:activate was exempted, so e.g. pressing `i` with a download button
    // focused toggled the info panel and inline inputs would lose keystrokes.
    const target = event.target as HTMLElement;
    const innerControl = target.closest('button, input, a, textarea, select');
    if (innerControl && innerControl !== gridEl) return;

    const rows = visibleRows;
    if (rows.length === 0) return;

    // First navigation key just selects the first row.
    if (focusedId === null) {
      event.preventDefault();
      focusRow(rows[0].obj.id);
      return;
    }

    let idx = rows.findIndex((r) => r.obj.id === focusedId);
    if (idx < 0) idx = 0;
    const row = rows[idx];

    event.preventDefault();
    event.stopPropagation();

    switch (action) {
      case 'tree:next':
        focusRow(rows[Math.min(idx + 1, rows.length - 1)].obj.id);
        break;
      case 'tree:prev':
        focusRow(rows[Math.max(idx - 1, 0)].obj.id);
        break;
      case 'tree:first':
        focusRow(rows[0].obj.id);
        break;
      case 'tree:last':
        focusRow(rows[rows.length - 1].obj.id);
        break;
      case 'tree:expand':
        if (row.obj.isExpandable && row.obj.path) {
          if (!treeExpandedRows.has(row.obj.id)) {
            toggleTreeExpand(row.obj); // open (loads children if needed)
          } else {
            const next = rows[idx + 1];
            if (next && next.parentId === row.obj.id) focusRow(next.obj.id);
          }
        }
        break;
      case 'tree:collapse':
        if (row.obj.isExpandable && treeExpandedRows.has(row.obj.id)) {
          toggleTreeExpand(row.obj); // close
        } else if (row.parentId) {
          focusRow(row.parentId); // step out to parent
        }
        break;
      case 'tree:activate':
        if (row.obj.isExpandable && row.obj.path) {
          toggleTreeExpand(row.obj);
        } else {
          toggleInfoExpand(row.obj);
        }
        break;
      case 'tree:info':
        toggleInfoExpand(row.obj);
        break;
    }
  }

  function stopWatchingLocally() {
    watchRequested = false;
    isWatching = false;
    watchedPids = new Set();
    processUpdates = new Map();
  }

  // Toggle live process watching
  function toggleWatching() {
    watchError = null;
    if (isWatching) {
      send('process:unwatch', { watchId });
      stopWatchingLocally();
    } else {
      const pids = getProcessPids();
      if (pids.length > 0) {
        // Sampled on the host that listed these pids: the same number names a different
        // process — or none — on any other machine, this one included.
        send('process:watch', { watchId, pids, sessionManagerId: producingSessionManagerId() });
        watchRequested = true;
        isWatching = true;
        watchedPids = new Set(pids);
      }
    }
  }

  function liveUpdate(obj: ObjectData): ProcessUpdateData | undefined {
    if (!isProcessKind(obj.kind)) return undefined;
    const pid = processIdOf(obj);
    return pid === null ? undefined : processUpdates.get(pid);
  }

  // Get live CPU value for a process
  function getLiveCpu(obj: ObjectData): string | null {
    const cpu = liveUpdate(obj)?.cpuPercent;
    return cpu == null ? null : count(cpu, 1);
  }

  function getLiveMemory(obj: ObjectData): string | null {
    const update = liveUpdate(obj);
    return update ? formatBytes(update.workingSet) : null;
  }

  // Check if a value was recently updated (within last 2 seconds)
  function isRecentlyUpdated(obj: ObjectData): boolean {
    const update = liveUpdate(obj);
    return update ? Date.now() - update.lastUpdate < 2000 : false;
  }

</script>

{#snippet objectRow(obj: ObjectData, depth: number, nest = true)}
  {@const isTreeExpanded = treeExpandedRows.has(obj.id)}
  {@const isInfoExpanded = infoExpandedRows.has(obj.id)}
  {@const isLoading = loadingRows.has(obj.id)}
  {@const children = getChildren(obj)}
  {@const actions = rowActions.actionsFor(obj, isRemoteSession)}
  {@const hasProperties = obj.properties && Object.keys(obj.properties).length > 0}
  {@const liveCpu = getLiveCpu(obj)}
  {@const liveMemory = getLiveMemory(obj)}
  {@const recentlyUpdated = isRecentlyUpdated(obj)}

  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div
    class="row"
    class:expanded={isTreeExpanded || isInfoExpanded}
    class:nested={depth > 0}
    class:live-updated={recentlyUpdated}
    class:focused={focusedId === obj.id}
    class:selected={selectedIds.has(obj.id)}
    class:marked={markedIds?.has(obj.id) ?? false}
    title={markedIds?.has(obj.id) ? markedLabel : undefined}
    role="treeitem"
    data-tree-row={obj.id}
    aria-level={depth + 1}
    aria-selected={focusedId === obj.id}
    aria-expanded={obj.isExpandable ? isTreeExpanded : undefined}
    tabindex={effectiveFocusId === obj.id ? 0 : -1}
    onfocus={() => { focusedId = obj.id; }}
    onblur={(e) => {
      // Focus leaving the tree (the next command, Ctrl+/, a click elsewhere) drops the
      // highlight; moving between rows or into a row's own buttons and inputs keeps it.
      // This used to happen only as a side effect of every process update re-copying
      // `objects`, which reset focusedId in every table on the page.
      const next = e.relatedTarget as Node | null;
      if (!next || !gridEl?.contains(next)) focusedId = null;
    }}
  >
    <div class="cell icons" style="padding-left: {depth * 16}px">
      {#if interactive && depth === 0}
        <input
          type="checkbox"
          class="row-select"
          checked={selectedIds.has(obj.id)}
          onchange={() => toggleSelected(obj)}
          aria-label="Select row for $sel"
        />
      {/if}
      {#if obj.isExpandable}
        <button
          type="button"
          class="icon-btn tree-btn"
          class:loading={isLoading}
          onclick={() => toggleTreeExpand(obj)}
          title="Expand contents"
        >
          {#if isLoading}
            <span class="spinner">↻</span>
          {:else}
            <span class="expand-icon">{isTreeExpanded ? '▼' : '▶'}</span>
          {/if}
        </button>
      {:else}
        <span class="icon-placeholder"></span>
      {/if}
      <span class="kind-icon">{getKindIcon(obj.kind, obj)}</span>
      {#if hasProperties}
        <button
          type="button"
          class="icon-btn info-btn"
          class:active={isInfoExpanded}
          onclick={() => toggleInfoExpand(obj)}
          title="Show properties"
        >
          ⓘ
        </button>
      {/if}
    </div>
    {#each columns as col (col.name)}
      {#if (col.name === 'CPU' || col.name === 'CpuPercent') && liveCpu !== null}
        <div class="cell {getAlignClass(col.align)} live-value">{liveCpu}</div>
      {:else if col.name === 'MemoryResident' && liveMemory !== null}
        <div class="cell {getAlignClass(col.align)} live-value">{liveMemory}</div>
      {:else if editing && editing.rowId === obj.id && editing.column === col.name}
        {@const edit = editing}
        <div class="cell editing">
          {#if edit.cell.kind === 'enum' || edit.cell.kind === 'bool'}
            <!-- svelte-ignore a11y_autofocus -->
            <select
              class="cell-editor"
              aria-label={`New ${col.label}`}
              autofocus
              value={edit.value}
              onchange={(e) => { edit.value = (e.currentTarget as HTMLSelectElement).value; }}
              onkeydown={editKeydown}
              onblur={() => { if (editing === edit) void commitEdit(); }}
            >
              {#each (edit.cell.kind === 'bool' ? ['true', 'false'] : (edit.cell.values ?? [])) as choice (choice)}
                <option value={choice}>{choice}</option>
              {/each}
            </select>
          {:else}
            <!-- svelte-ignore a11y_autofocus -->
            <input
              class="cell-editor"
              aria-label={`New ${col.label}`}
              autofocus
              value={edit.value}
              oninput={(e) => { edit.value = (e.currentTarget as HTMLInputElement).value; }}
              onkeydown={editKeydown}
              onblur={() => { editing = null; }}
            />
          {/if}
        </div>
      {:else}
        {@const editCell = editableFor(obj, col)}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <div
          class="cell {getAlignClass(col.align)}"
          class:editable={!!editCell}
          title={editCell ? 'Double-click to edit' : cellTitle(obj, col)}
          ondblclick={editCell ? () => startEdit(obj, col, editCell) : undefined}
        >{cellValue(obj, col)}</div>
      {/if}
    {/each}
    <div class="cell actions-cell">
      {#each actions as action}
        <button
          type="button"
          class="action-btn"
          onclick={() => rowActions.dispatch(action, obj)}
          title={action.title}
        >
          {action.icon}
        </button>
      {/each}
    </div>
  </div>

  {#if rowActions.rowTransfers.size > 0 && isFileKind(obj.kind)}
    <FileTransferStatus transfer={rowActions.transferFor(obj)} pending={rowActions.isTransferPending(obj)} />
  {/if}

  {#if isInfoExpanded && hasProperties}
    <div class="info-panel" style="margin-left: {depth * 16 + 32}px">
      <div class="info-header">
        <span class="info-type">{obj.typeName}</span>
      </div>
      {#if actions.length > 0}
        <div class="info-actions">
          {#each actions as action}
            <button
              type="button"
              class="info-action-btn"
              onclick={() => rowActions.dispatch(action, obj)}
              title={action.title}
            >
              <span class="info-action-icon">{action.icon}</span>
              <span class="info-action-label">{action.label}</span>
            </button>
          {/each}
        </div>
      {/if}
      <RowDetails {obj} sessionManagerId={producingSessionManagerId()}>
        {#snippet children(properties)}
          <div class="info-properties">
            {#each Object.entries(properties) as [key, value]}
              <div class="property-row">
                <span class="property-key">{key}</span>
                <span class="property-value">{detailValue(value)}</span>
              </div>
            {/each}
          </div>
        {/snippet}
      </RowDetails>
    </div>
  {/if}

  {#if childErrors.has(obj.id) && !isLoading}
    <div class="children-error" role="alert" data-testid="children-error" style="margin-left: {depth * 16 + 32}px">
      Could not list contents: {childErrors.get(obj.id)}
    </div>
  {/if}

  {#if nest && isTreeExpanded && children.length > 0}
    {#each children as child (child.id)}
      {@render objectRow(child, depth + 1)}
    {/each}
  {/if}
{/snippet}

{#snippet fallbackRow(obj: ObjectData)}
  {@const actions = rowActions.actionsFor(obj, isRemoteSession)}
  {@const isInfoExpanded = infoExpandedRows.has(obj.id)}
  {@const hasProperties = obj.properties && Object.keys(obj.properties).length > 0}
  <div
    class="fallback-row"
    class:marked={markedIds?.has(obj.id) ?? false}
    title={markedIds?.has(obj.id) ? markedLabel : undefined}
  >
    <span class="kind-icon">{getKindIcon(obj.kind, obj)}</span>
    {#if hasProperties}
      <button
        type="button"
        class="icon-btn info-btn"
        class:active={isInfoExpanded}
        onclick={() => toggleInfoExpand(obj)}
        title="Show properties"
      >
        ⓘ
      </button>
    {/if}
    <span class="fallback-name">{obj.displayName}</span>
    <span class="fallback-actions">
      {#each actions as action}
        <button
          type="button"
          class="action-btn"
          onclick={() => rowActions.dispatch(action, obj)}
          title={action.title}
        >
          {action.icon}
        </button>
      {/each}
    </span>
  </div>
  {#if isInfoExpanded && hasProperties}
    <div class="info-panel" style="margin-left: 32px">
      <div class="info-header">
        <span class="info-type">{obj.typeName}</span>
      </div>
      {#if actions.length > 0}
        <div class="info-actions">
          {#each actions as action}
            <button
              type="button"
              class="info-action-btn"
              onclick={() => rowActions.dispatch(action, obj)}
              title={action.title}
            >
              <span class="info-action-icon">{action.icon}</span>
              <span class="info-action-label">{action.label}</span>
            </button>
          {/each}
        </div>
      {/if}
      <RowDetails {obj} sessionManagerId={producingSessionManagerId()}>
        {#snippet children(properties)}
          <div class="info-properties">
            {#each Object.entries(properties) as [key, value]}
              <div class="property-row">
                <span class="property-key">{key}</span>
                <span class="property-value">{detailValue(value)}</span>
              </div>
            {/each}
          </div>
        {/snippet}
      </RowDetails>
    </div>
  {/if}
{/snippet}

{#if isFileListing}
  <FileListing {objects} {sessionManagerId} {viewKey} {markedIds} {markedLabel} />
{:else if hasColumns}
  <div class="object-table-wrapper">
    {#if hasProcesses}
      <div class="live-controls">
        <button
          type="button"
          class="live-toggle"
          class:active={isWatching}
          onclick={toggleWatching}
          title={isWatching ? 'Stop live updates' : 'Start live updates'}
        >
          <span class="live-dot" class:pulsing={isWatching}></span>
          {isWatching ? 'Live' : 'Fixed'}
        </button>
        {#if isWatching}
          <span class="watching-count">{watchedPids.size} processes</span>
        {:else if watchError}
          <span class="watching-count watch-error" role="status">Live updates stopped: {watchError}</span>
        {/if}
      </div>
    {/if}
    {#if objects.length > 1 || interactive}
      <GridToolbar
        {columns}
        {view}
        onViewChange={(next) => { view = next; }}
        shown={viewObjects.length}
        total={objects.length}
        selectable={interactive}
        selectedCount={selectedIds.size}
        {selectionNote}
        onPipe={pipeSelection}
        onClearSelection={clearSelection}
        {groupTooLarge}
      />
    {/if}
    {#if editError}
      <div class="edit-error" role="alert" data-testid="edit-error">
        {editError}
        <button type="button" class="icon-btn" onclick={() => { editError = null; }} title="Dismiss">✕</button>
      </div>
    {/if}
    {#if confirmEdit}
      <EditConfirmCard
        command={confirmEdit.command}
        running={confirmEdit.running}
        error={confirmEdit.error}
        onRun={runConfirmedEdit}
        onCancel={() => { confirmEdit = null; }}
      />
    {/if}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      onpointerenter={() => { void ensureEditableKnown(); }}
      onfocusin={() => { void ensureEditableKnown(); }}
      class="object-grid"
      style="--cols: {columns.length + 2}"
      bind:this={gridEl}
      role="tree"
      aria-label="Object navigator"
      tabindex="-1"
      onkeydown={handleTreeKeydown}
    >
      <!-- Header -->
      <div class="row header">
        <div class="cell icons">
          {#if interactive}
            <input
              type="checkbox"
              class="row-select"
              checked={viewObjects.length > 0 && viewObjects.every(o => selectedIds.has(o.id))}
              onchange={toggleAllSelected}
              aria-label="Select every shown row for $sel"
            />
          {/if}
        </div>
        {#each columns as col}
          <div
            class="cell {getAlignClass(col.align)}"
            style={col.width ? `width: ${col.width}ch` : ''}
            aria-sort={view.sortBy === col.name ? (view.sortDir === 'asc' ? 'ascending' : 'descending') : undefined}
          >
            <button type="button" class="sort-btn" onclick={() => sortBy(col.name)} title="Sort by {col.label}">
              {col.label}{#if view.sortBy === col.name}<span class="sort-mark">{view.sortDir === 'asc' ? ' ▲' : ' ▼'}</span>{/if}
            </button>
          </div>
        {/each}
        <div class="cell actions-cell"></div>
      </div>

      <!-- Data rows: a big table renders the flattened rows near the viewport, a small one the tree. -->
      {#if virtual}
        <div class="grid-spacer" bind:this={topSpacer} style:height="{winStart * (rowH || 22)}px" aria-hidden="true"></div>
        {#each windowRows as r (r.obj.id)}
          {@render objectRow(r.obj, r.depth, false)}
        {/each}
        <div class="grid-spacer" style:height="{(visibleRows.length - winEnd) * (rowH || 22)}px" aria-hidden="true"></div>
      {:else if grouped}
        {#each grouped as group (group.key)}
          <div class="row group-header" data-testid="grid-group">
            <button type="button" class="group-toggle" onclick={() => toggleGroup(group.key)}>
              <span class="expand-icon">{collapsedGroups.has(group.key) ? '▶' : '▼'}</span>
              <span class="group-key">{group.key || '(empty)'}</span>
              <span class="group-count">{group.rows.length}</span>
            </button>
          </div>
          {#if !collapsedGroups.has(group.key)}
            {#each group.rows as obj (obj.id)}
              {@render objectRow(obj, 0)}
            {/each}
          {/if}
        {/each}
      {:else}
        {#each viewObjects as obj (obj.id)}
          {@render objectRow(obj, 0)}
        {/each}
      {/if}
    </div>
  </div>
{:else}
  <!-- Rows with no columns: one line each. A big list renders the rows near the viewport, like the grid. -->
  <div class="fallback-list" bind:this={gridEl}>
    {#if virtual}
      <div class="grid-spacer" bind:this={topSpacer} style:height="{winStart * (rowH || 22)}px" aria-hidden="true"></div>
      {#each windowRows as r (r.obj.id)}
        {@render fallbackRow(r.obj)}
      {/each}
      <div class="grid-spacer" style:height="{(visibleRows.length - winEnd) * (rowH || 22)}px" aria-hidden="true"></div>
    {:else}
      {#each objects as obj (obj.id)}
        {@render fallbackRow(obj)}
      {/each}
    {/if}
  </div>
{/if}

<style>
  /* A result is a card: the docs site's rounded, raised panel. `clip`, not `hidden`: it rounds the
     corners without making a scroll container, so the sticky header still sticks to the output's scroller. */
  .object-table-wrapper {
    display: flex;
    flex-direction: column;
    border: 1px solid var(--border);
    border-radius: 8px;
    background: var(--surface-raised);
    overflow: clip;
  }

  .live-controls {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .live-toggle {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .live-toggle:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }

  .live-toggle.active {
    background: color-mix(in srgb, var(--accent-green) 15%, var(--bg-secondary));
    border-color: var(--accent-green);
    color: var(--accent-green);
  }

  .live-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--fg-muted);
    transition: background-color 0.15s;
  }

  .live-toggle.active .live-dot {
    background: var(--accent-green);
  }

  .live-dot.pulsing {
    animation: pulse-dot 1.5s ease-in-out infinite;
  }

  @keyframes pulse-dot {
    0%, 100% { opacity: 1; transform: scale(1); }
    50% { opacity: 0.6; transform: scale(0.85); }
  }

  .watching-count {
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .watch-error {
    color: var(--intent-error);
  }

  .object-grid {
    display: grid;
    grid-template-columns: auto repeat(calc(var(--cols) - 2), minmax(0, 1fr)) auto;
    margin: var(--spacing-xs) 0;
    font-size: var(--font-size);
    font-family: var(--font-mono);
  }

  /* A spacer is never a scroll anchor (see FileLongView). */
  .grid-spacer {
    grid-column: 1 / -1;
    overflow-anchor: none;
  }

  .row {
    display: grid;
    grid-template-columns: subgrid;
    grid-column: 1 / -1;
    transition: background-color 0.1s;
  }

  .row:hover:not(.header) {
    background-color: var(--bg-hover);
  }

  .row.header {
    position: sticky;
    top: 0;
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    color: var(--fg-secondary);
    font-weight: 500;
  }

  .row.expanded {
    background-color: var(--bg-secondary);
  }

  .row:focus {
    outline: none;
  }

  .row.focused {
    background-color: color-mix(in srgb, var(--accent-blue) 18%, var(--bg-secondary));
    box-shadow: inset 2px 0 0 var(--accent-blue);
  }

  .row.selected {
    background-color: color-mix(in srgb, var(--accent-blue) 10%, transparent);
  }

  .row.marked .cell:not(.icons):not(.actions-cell),
  .fallback-row.marked .fallback-name {
    text-decoration: line-through;
    opacity: 0.6;
  }

  .row-select {
    margin: 0 2px 0 0;
    cursor: pointer;
  }

  .sort-btn {
    padding: 0;
    background: transparent;
    border: none;
    color: inherit;
    font: inherit;
    cursor: pointer;
    text-align: inherit;
    width: 100%;
  }

  .sort-mark {
    color: var(--accent-blue);
  }

  .cell.editable {
    cursor: text;
    text-decoration: underline dotted var(--fg-secondary);
    text-underline-offset: 3px;
  }

  .cell.editing {
    padding: 0 var(--spacing-xs);
  }

  .cell-editor {
    width: 100%;
    background: var(--bg-primary);
    color: var(--fg-primary);
    border: 1px solid var(--accent-blue);
    border-radius: 2px;
    font: inherit;
  }

  .edit-error {
    margin: 2px var(--spacing-sm);
    color: var(--intent-error);
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
  }

  .row.group-header {
    background-color: var(--bg-tertiary);
  }

  .group-toggle {
    grid-column: 1 / -1;
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: 2px var(--spacing-sm);
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font: inherit;
    cursor: pointer;
    text-align: left;
  }

  .group-count {
    color: var(--fg-secondary);
  }

  .row.nested {
    background-color: color-mix(in srgb, var(--bg-secondary) 50%, transparent);
  }

  .row.live-updated {
    animation: flash-update 0.5s ease-out;
  }

  @keyframes flash-update {
    0% { background-color: color-mix(in srgb, var(--accent-green) 20%, transparent); }
    100% { background-color: transparent; }
  }

  .live-value {
    color: var(--accent-green);
    font-weight: 500;
  }

  .cell {
    padding: var(--spacing-xs) var(--spacing-sm);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .cell.icons {
    display: flex;
    align-items: center;
    gap: 2px;
    padding-right: 4px;
  }

  .cell.actions-cell {
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 2px;
    opacity: 0;
    transition: opacity 0.15s;
  }

  .row:hover .actions-cell {
    opacity: 1;
  }

  .icon-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 1.2em;
    height: 1.2em;
    padding: 0;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: color 0.1s;
  }

  .icon-btn:hover {
    color: var(--fg-primary);
  }

  .tree-btn .expand-icon {
    font-size: 0.7em;
  }

  .tree-btn.loading .spinner {
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    from { transform: rotate(0deg); }
    to { transform: rotate(360deg); }
  }

  .icon-placeholder {
    width: 1.2em;
    display: inline-block;
  }

  .kind-icon {
    font-size: 0.9em;
  }

  .action-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    padding: 2px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .action-btn:hover {
    background-color: var(--bg-hover);
    border-color: var(--accent-blue);
    color: var(--fg-primary);
  }

  .info-btn {
    font-size: 0.85em;
    opacity: 0.6;
    transition: opacity 0.1s;
  }

  .info-btn:hover,
  .info-btn.active {
    opacity: 1;
    color: var(--accent-blue);
  }

  .children-error {
    grid-column: 1 / -1;
    color: var(--intent-error);
    font-size: 0.85em;
    padding: 2px var(--spacing-sm);
  }

  .info-panel {
    grid-column: 1 / -1;
    background-color: var(--bg-secondary);
    border-left: 2px solid var(--accent-blue);
    padding: var(--spacing-sm);
    margin: var(--spacing-xs) 0;
  }

  .info-header {
    margin-bottom: var(--spacing-xs);
    padding-bottom: var(--spacing-xs);
    border-bottom: 1px solid var(--border-color);
  }

  .info-type {
    font-size: 0.85em;
    color: var(--fg-secondary);
    font-style: italic;
  }

  .info-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-xs);
    margin-bottom: var(--spacing-sm);
    padding-bottom: var(--spacing-sm);
    border-bottom: 1px solid var(--border-color);
  }

  .info-action-btn {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .info-action-btn:hover {
    background: var(--bg-hover);
    border-color: var(--accent-blue);
  }

  .info-action-icon {
    font-size: 1em;
  }

  .info-action-label {
    color: var(--fg-secondary);
  }

  .info-action-btn:hover .info-action-label {
    color: var(--fg-primary);
  }

  .info-properties {
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 2px var(--spacing-md);
    font-size: 0.9em;
  }

  .property-row {
    display: contents;
  }

  .property-key {
    color: var(--accent-cyan);
    white-space: nowrap;
  }

  .property-value {
    color: var(--fg-primary);
    word-break: break-word;
  }

  .align-right {
    text-align: right;
  }

  .align-center {
    text-align: center;
  }

  .fallback-row {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) 0;
  }

  .fallback-row:hover {
    background-color: var(--bg-hover);
  }

  .fallback-name {
    flex: 1;
  }

  .fallback-actions {
    display: flex;
    gap: 2px;
    opacity: 0;
    transition: opacity 0.15s;
  }

  .fallback-row:hover .fallback-actions {
    opacity: 1;
  }
</style>
