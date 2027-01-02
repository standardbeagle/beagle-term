<script lang="ts">
  import { flushSync, onMount } from 'svelte';
  import type { ObjectData, ChildrenResultPayload, ColumnDef } from '$lib/types';
  import { tryRequest } from '$lib/stores/rpc';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { ObjectRowActions } from './object-row-actions.svelte';
  import FileListing from './file-listing/FileListing.svelte';
  import FileTransferStatus from './file-listing/FileTransferStatus.svelte';
  import { isFileKind } from './file-listing/file-entry';
  import {
    EMPTY_VIEW, MAX_GROUPED_ROWS, applyView, cellText as gridCellText, cellTitle, groupRows, isDefaultView, tableColumns,
    nextSort, type GridView
  } from './object-grid/grid-view';
  import RowInfo from './object-grid/RowInfo.svelte';
  import CellEditor from './object-grid/CellEditor.svelte';
  import LiveControls from './object-grid/LiveControls.svelte';
  import { createCellEdits } from './object-grid/cell-edits.svelte';
  import { createLiveProcesses } from './object-grid/live-processes.svelte';
  import { createRowWindow } from './object-grid/row-window.svelte';
  import { createGridSelection } from './object-grid/selection.svelte';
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

  const live = createLiveProcesses({ get objects() { return objects; }, producingSessionManagerId });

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

  const selection = createGridSelection({ get viewObjects() { return viewObjects; }, producingSessionManagerId });
  const edits = createCellEdits({
    get objects() { return objects; },
    get interactive() { return interactive; },
    get hasColumns() { return hasColumns; },
    producingSessionManagerId
  });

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
    const stopRowActions = rowActions.start();
    const stopLive = live.start();

    // `children:result` is awaited by toggleTreeExpand through the shared RPC layer — no
    // broadcast subscription needed, and a request that never answers now clears its spinner
    // instead of leaving the row loading forever.

    return () => {
      stopLive();
      stopRowActions();
      selection.stop();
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

  // Grouped rows are drawn whole (MAX_GROUPED_ROWS bounds them): a group header is not a row the window counts.
  const rowWindow = createRowWindow({
    get visibleRows() { return visibleRows; },
    get windowed() { return !grouped; },
    get gridEl() { return gridEl; }
  });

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
    if (rowWindow.virtual) {
      const idx = visibleRows.findIndex((r) => r.obj.id === id);
      rowWindow.reveal(idx);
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
</script>

{#snippet objectRow(obj: ObjectData, depth: number, nest = true)}
  {@const isTreeExpanded = treeExpandedRows.has(obj.id)}
  {@const isInfoExpanded = infoExpandedRows.has(obj.id)}
  {@const isLoading = loadingRows.has(obj.id)}
  {@const children = getChildren(obj)}
  {@const actions = rowActions.actionsFor(obj, isRemoteSession)}
  {@const hasProperties = obj.properties && Object.keys(obj.properties).length > 0}
  {@const liveCpu = live.getLiveCpu(obj)}
  {@const liveMemory = live.getLiveMemory(obj)}
  {@const recentlyUpdated = live.isRecentlyUpdated(obj)}

  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div
    class="row"
    class:expanded={isTreeExpanded || isInfoExpanded}
    class:nested={depth > 0}
    class:live-updated={recentlyUpdated}
    class:focused={focusedId === obj.id}
    class:selected={selection.selectedIds.has(obj.id)}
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
          checked={selection.selectedIds.has(obj.id)}
          onchange={() => selection.toggleSelected(obj)}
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
      {:else if edits.editing && edits.editing.rowId === obj.id && edits.editing.column === col.name}
        {@const edit = edits.editing}
        <div class="cell editing">
          <CellEditor {edit} {edits} label={col.label} />
        </div>
      {:else}
        {@const editCell = edits.editableFor(obj, col)}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <div
          class="cell {getAlignClass(col.align)}"
          class:editable={!!editCell}
          title={editCell ? 'Double-click to edit' : cellTitle(obj, col)}
          ondblclick={editCell ? () => edits.startEdit(obj, col, editCell) : undefined}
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
    <RowInfo {obj} {actions} {rowActions} indent={depth * 16 + 32} />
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
    <RowInfo {obj} {actions} {rowActions} indent={32} />
  {/if}
{/snippet}

{#if isFileListing}
  <FileListing {objects} {sessionManagerId} {viewKey} {markedIds} {markedLabel} />
{:else if hasColumns}
  <div class="object-table-wrapper">
    {#if live.hasProcesses}<LiveControls {live} />{/if}
    {#if objects.length > 1 || interactive}
      <GridToolbar
        {columns}
        {view}
        onViewChange={(next) => { view = next; }}
        shown={viewObjects.length}
        total={objects.length}
        selectable={interactive}
        selectedCount={selection.selectedIds.size}
        selectionNote={selection.selectionNote}
        onPipe={selection.pipeSelection}
        onClearSelection={selection.clearSelection}
        {groupTooLarge}
      />
    {/if}
    {#if edits.editError}
      <div class="edit-error" role="alert" data-testid="edit-error">
        {edits.editError}
        <button type="button" class="icon-btn" onclick={() => { edits.dismissError(); }} title="Dismiss">✕</button>
      </div>
    {/if}
    {#if edits.confirmEdit}
      <EditConfirmCard
        command={edits.confirmEdit.command}
        running={edits.confirmEdit.running}
        error={edits.confirmEdit.error}
        onRun={edits.runConfirmedEdit}
        onCancel={() => { edits.cancelConfirm(); }}
      />
    {/if}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      onpointerenter={() => { void edits.ensureEditableKnown(); }}
      onfocusin={() => { void edits.ensureEditableKnown(); }}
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
              checked={viewObjects.length > 0 && viewObjects.every(o => selection.selectedIds.has(o.id))}
              onchange={selection.toggleAllSelected}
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
      {#if rowWindow.virtual}
        <div class="grid-spacer" bind:this={rowWindow.topSpacer} style:height="{rowWindow.above}px" aria-hidden="true"></div>
        {#each rowWindow.windowRows as r (r.obj.id)}
          {@render objectRow(r.obj, r.depth, false)}
        {/each}
        <div class="grid-spacer" style:height="{rowWindow.below}px" aria-hidden="true"></div>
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
    {#if rowWindow.virtual}
      <div class="grid-spacer" bind:this={rowWindow.topSpacer} style:height="{rowWindow.above}px" aria-hidden="true"></div>
      {#each rowWindow.windowRows as r (r.obj.id)}
        {@render fallbackRow(r.obj)}
      {/each}
      <div class="grid-spacer" style:height="{rowWindow.below}px" aria-hidden="true"></div>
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
