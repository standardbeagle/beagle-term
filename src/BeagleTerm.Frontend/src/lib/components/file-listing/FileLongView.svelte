<!--
  Long listing (`ls -l` / `eza -l`) and tree (`tree` / `eza -T`): one row per entry, folders expand
  in place. The name comes first with the row's actions right beside it — what you came for and what
  you can do with it, in one glance — and the metadata sits at the far edge, dimmer, right-aligned.

  This is the keyboard tree the object navigator always was (role=tree, roving tabindex, the
  `tree:*` bindings), so every key that worked on a listing still does.
-->
<script lang="ts">
  import { flushSync } from 'svelte';
  import type { ObjectActionDef } from '$lib/types';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import { actionLabel, actionsWidth, cycleSort, measureColumns, widthCh, type FileEntry, type SortKey } from './file-entry';
  import type { FileListingState } from './file-listing-state.svelte';
  import { fileName, fileSize, fileDate, filePerms } from './FileSnippets.svelte';
  import FileTransferStatus from './FileTransferStatus.svelte';
  import FileInfoPanel from './FileInfoPanel.svelte';
  import type { FilePopovers } from './file-popovers.svelte';
  import { INITIAL_ROWS } from './file-listing-state.svelte';
  import { VIRTUAL_MIN_ROWS, covers, keepInPlace, scrollParentOf, windowAround, windowFor, type RowWindow } from './row-window';
  import { planColumns, planTokens, shortDate, touchGutterExtraCh, MORE_ONLY_CH, type ColumnNeeds } from './column-plan';

  interface Props {
    ls: FileListingState;
    rowActions: ObjectRowActions;
    pop: FilePopovers;
    isRemote: boolean;
    variant: 'long' | 'tree';
    /** The listed directory, shown as the tree's root. */
    rootLabel: string;
    /** A file's primary action (Enter / double-click). Returns false when it has none. */
    onActivate: (entry: FileEntry) => boolean;
    /** Set while the listing is too narrow for a sortable column (size, modified): the toolbar then offers its sort menu. */
    hidesSortable?: boolean;
  }

  let { ls, rowActions, pop, isRemote, variant, rootLabel, onActivate, hidesSortable = $bindable(false) }: Props = $props();

  // @ts-ignore bound via bind:this in template
  let treeEl = $state<HTMLDivElement>(undefined!);

  const isTree = $derived(variant === 'tree');
  const allRows = $derived(ls.visibleRows);

  // A big listing keeps only the rows near the viewport in the DOM (row-window.ts); a small one renders them
  // all, grown in chunks after the first paint.
  const virtual = $derived(allRows.length > VIRTUAL_MIN_ROWS);
  let win = $state<RowWindow>({ start: 0, end: INITIAL_ROWS });
  /** One row's height in px, measured from a rendered row; the spacers are sized with it. */
  let rowH = $state(0);
  /** The input mode `rowH` was measured in: rows are taller for a finger. */
  let rowTouch = inputMode.touch;
  // @ts-ignore bound via bind:this in template
  let topSpacer = $state<HTMLDivElement>(undefined!);
  const winStart = $derived(virtual ? Math.min(win.start, allRows.length) : 0);
  const winEnd = $derived(virtual ? Math.min(win.end, allRows.length) : allRows.length);
  const rows = $derived(
    virtual ? allRows.slice(winStart, winEnd)
    : allRows.length > ls.renderLimit ? allRows.slice(0, ls.renderLimit) : allRows
  );

  $effect(() => { if (!virtual) ls.growTo(allRows.length); });

  /** Moves the window to what the scroller shows, when it has scrolled past the rendered part. */
  function placeWindow() {
    if (!virtual || !topSpacer || !treeEl) return;
    if (!rowH || rowTouch !== inputMode.touch) {
      const r = treeEl.querySelector<HTMLElement>('.row[data-tree-row]');
      const h = r?.getBoundingClientRect().height ?? 0;
      if (r && h > 0) {
        rowTouch = inputMode.touch;
        // The spacer above is sized with it: without the scroll the view would land hundreds of rows away.
        if (rowH && h !== rowH) keepInPlace(r, () => flushSync(() => { rowH = h; }));
        else rowH = h;
      }
    }
    const scroller = scrollParentOf(treeEl);
    const view = scroller ? scroller.getBoundingClientRect() : { top: 0, bottom: window.innerHeight };
    const total = allRows.length;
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
    if (!virtual || !treeEl) return;
    const scroller = scrollParentOf(treeEl);
    const target: HTMLElement | Window = scroller ?? window;
    target.addEventListener('scroll', queuePlace, { passive: true });
    window.addEventListener('resize', queuePlace);
    queuePlace();
    return () => {
      target.removeEventListener('scroll', queuePlace);
      window.removeEventListener('resize', queuePlace);
    };
  });
  // The listing grew (it streams) or re-sorted: the terminal may have followed it to the bottom without a scroll
  // event reaching here first.
  $effect(() => { if (virtual) { void allRows; void inputMode.touch; queuePlace(); } });

  function actionsOf(e: FileEntry): ObjectActionDef[] {
    return rowActions.actionsFor(e.obj, isRemote);
  }

  /** Column widths measured from the data once per listing shape, like `ls -l` pads. */
  const widths = $derived.by(() => {
    const entries = allRows.map((r) => r.entry);
    const m = measureColumns(entries);
    // The name column holds the guides too: tree always, long once something is expanded.
    let nameW = m.name;
    for (const r of allRows) {
      const g = guideFor(r.depth, r.guide).length;
      if (g) nameW = Math.max(nameW, Math.min(64, g + r.entry.name.length + r.entry.suffix.length));
    }
    // +4: the ⋯ menu button every row carries.
    const act = actionsWidth(entries.map((e) => actionsOf(e).map(actionLabel))) + 4;
    // A column with anything in it is also as wide as its heading; a sort button is its word and an arrow. A tree has no headings.
    const pad = (w: number, heading: number) => (w > 0 ? Math.max(w, isTree ? 0 : heading) + 2 : 0);
    const ownerW = m.owner + (m.group ? m.group + 1 : 0);
    let dateShort = 0;
    for (const e of entries) dateShort = Math.max(dateShort, widthCh(dateShortOf(e)));
    return {
      name: Math.max(nameW, 6) + 1,
      act,
      size: pad(Math.max(m.size, 4), 'Size↑'.length),
      date: pad(m.date, 'Modified↑'.length),
      dateShort: pad(dateShort, 'Date↑'.length),
      // One more: their text fills the column to the character, and glyphs rounded to whole pixels then end in "…".
      perms: isTree ? 0 : pad(m.perms && m.perms + 1, 'mode'.length),
      owner: isTree ? 0 : pad(ownerW && ownerW + 1, 'owner'.length)
    };
  });

  function dateShortOf(e: FileEntry): string {
    return shortDate(e.mtime, ls.now) || e.dateLabel;
  }

  // The listing's own width, in ch of its font — the tile or dock card it sits in, never the window.
  // Null until measured: the full layout, as before.
  let availableCh = $state<number | null>(null);
  // @ts-ignore bound via bind:this in template
  let chProbe = $state<HTMLSpanElement>(undefined!);
  /** One `ch` in px when the browser has no layout to measure (unit tests). */
  const FALLBACK_CH_PX = 8;
  let chPx = $state(FALLBACK_CH_PX);

  $effect(() => {
    if (!treeEl || typeof ResizeObserver === 'undefined') return;
    let destroyed = false;
    const observer = new ResizeObserver((entries) => {
      if (destroyed) return;
      const width = entries[entries.length - 1]?.contentRect.width ?? 0;
      if (width <= 0) return;
      const ch = (chProbe?.getBoundingClientRect().width ?? 0) / 10 || FALLBACK_CH_PX;
      chPx = ch;
      availableCh = Math.floor(width / ch);
    });
    observer.observe(treeEl);
    return () => { destroyed = true; observer.disconnect(); };
  });

  const needs = $derived<ColumnNeeds>({
    name: widths.name, act: widths.act, size: widths.size, date: widths.date,
    dateShort: widths.dateShort, perms: widths.perms, owner: widths.owner
  });
  const columnsCh = $derived(availableCh === null || !inputMode.touch ? availableCh : availableCh - touchGutterExtraCh(chPx));
  const plan = $derived(planColumns(columnsCh, needs));
  $effect(() => {
    hidesSortable = !isTree && ((!plan.size && needs.size > 0) || (plan.date === 'none' && needs.date > 0));
  });

  /** Guides: the tree draws every level; long draws them only under an expanded folder. */
  function guideFor(depth: number, guide: string): string {
    if (isTree) return guide;
    return depth === 0 ? '' : guide.slice(4);
  }

  const effectiveFocusId = $derived(ls.focusedId ?? allRows[0]?.entry.id ?? null);

  function focusRow(id: string | null) {
    ls.focusedId = id;
    if (!id || !treeEl) return;
    const idx = allRows.findIndex((r) => r.entry.id === id);
    if (virtual) {
      if (idx >= 0 && (idx < winStart || idx >= winEnd)) {
        win = windowAround(idx, allRows.length);
        flushSync();
      }
    } else if (idx >= ls.renderLimit) {
      ls.renderLimit = allRows.length;
      flushSync();
    }
    requestAnimationFrame(() => {
      const el = treeEl?.querySelector<HTMLElement>(`[data-tree-row="${CSS.escape(id)}"]`);
      el?.focus();
      el?.scrollIntoView({ block: 'nearest' });
    });
  }

  function activate(entry: FileEntry) {
    if (entry.isDir && entry.listPath) void ls.toggleExpand(entry);
    else if (!onActivate(entry)) ls.toggleInfo(entry);
  }

  function handleKeydown(event: KeyboardEvent) {
    // `.`, Ctrl+., the Menu key or Shift+F10 (the keymap's tree:menu) opens the focused entry's action menu, from the row or its buttons.
    const rowEl = (event.target as HTMLElement).closest<HTMLElement>('[data-tree-row]');
    const rowEntry = rowEl ? ls.entryById(rowEl.dataset.treeRow ?? '') : undefined;
    if (rowEl && rowEntry && pop.onMenuKey(event, rowEntry, rowEl)) return;

    const action = keybindingsStore.matchTreeAction(event);
    if (!action) return;
    // Inner controls own their keys: typing in a field, activating a button.
    const target = event.target as HTMLElement;
    const inner = target.closest('button, input, a, textarea, select');
    if (inner && inner !== treeEl) return;

    const list = allRows;
    if (list.length === 0) return;
    if (ls.focusedId === null) {
      event.preventDefault();
      focusRow(list[0].entry.id);
      return;
    }
    let idx = list.findIndex((r) => r.entry.id === ls.focusedId);
    if (idx < 0) idx = 0;
    const row = list[idx];
    const e = row.entry;
    event.preventDefault();
    event.stopPropagation();

    switch (action) {
      case 'tree:next': focusRow(list[Math.min(idx + 1, list.length - 1)].entry.id); break;
      case 'tree:prev': focusRow(list[Math.max(idx - 1, 0)].entry.id); break;
      case 'tree:first': focusRow(list[0].entry.id); break;
      case 'tree:last': focusRow(list[list.length - 1].entry.id); break;
      case 'tree:expand':
        if (e.listPath) {
          if (!ls.expanded.has(e.id)) void ls.toggleExpand(e);
          else {
            const next = list[idx + 1];
            if (next && next.parentId === e.id) focusRow(next.entry.id);
          }
        }
        break;
      case 'tree:collapse':
        if (e.listPath && ls.expanded.has(e.id)) void ls.toggleExpand(e);
        else if (row.parentId) focusRow(row.parentId);
        break;
      case 'tree:activate': activate(e); break;
      case 'tree:info': ls.toggleInfo(e); break;
    }
  }

  function sortHeader(key: SortKey) {
    ls.sort = cycleSort(ls.sort, key);
  }

  function arrow(key: SortKey): string {
    if (ls.sort.key !== key) return ' ';
    return ls.sort.desc ? '↓' : '↑';
  }
</script>

{#snippet sortButton(key: SortKey, label: string, full = label)}
  <button type="button" class="fl-sort" class:sorted={ls.sort.key === key}
    title="Sort by {full} (click again to reverse, a third time for the original order)"
    onclick={() => sortHeader(key)}>{label}<span class="arrow" aria-hidden="true">{arrow(key)}</span></button>
{/snippet}

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  class="fl-long object-grid"
  class:tree={isTree}
  style:--w-name="{widths.name}ch"
  style:--w-name-min="{plan.nameMin}ch"
  style:--w-act="{plan.inlineActions ? widths.act : Math.min(widths.act, MORE_ONLY_CH)}ch"
  style:--w-size="{plan.size ? widths.size : 0}ch"
  style:--w-date="{plan.date === 'full' ? widths.date : plan.date === 'short' ? widths.dateShort : 0}ch"
  style:--w-perms="{plan.perms ? widths.perms : 0}ch"
  style:--w-owner="{plan.owner ? widths.owner : 0}ch"
  data-columns={planTokens(plan)}
  bind:this={treeEl}
  role="tree"
  aria-label="Files"
  tabindex="-1"
  onkeydown={handleKeydown}
>
  <span class="fl-ch-probe" bind:this={chProbe} aria-hidden="true">0000000000</span>
  {#if isTree}
    <div class="tree-root"><span class="fname c-dir">{rootLabel || '.'}</span></div>
  {:else}
    <div class="row header">
      <div class="cell gutter"></div>
      <div class="cell name">{@render sortButton('name', 'Name')}</div>
      <div class="cell acts"></div>
      {#if plan.size}<div class="cell r col-size">{@render sortButton('size', 'Size')}</div>{/if}
      {#if plan.date !== 'none'}<div class="cell r col-date">{@render sortButton('mtime', plan.date === 'short' ? 'Date' : 'Modified', 'Modified')}</div>{/if}
      {#if plan.perms}<div class="cell col-perms">mode</div>{/if}
      {#if plan.owner}<div class="cell col-owner">owner</div>{/if}
    </div>
  {/if}

  {#if virtual}<div class="fl-spacer" bind:this={topSpacer} style:height="{winStart * (rowH || 22)}px" aria-hidden="true"></div>{/if}
  {#each rows as row (row.entry.id)}
    {@const e = row.entry}
    {@const isExpanded = ls.expanded.has(e.id)}
    {@const isInfo = ls.infoOpen.has(e.id)}
    {@const isLoading = ls.loading.has(e.id)}
    {@const focused = ls.focusedId === e.id}
    {@const actions = actionsOf(e)}
    {@const indent = `calc(${(guideFor(row.depth, row.guide).length)}ch + 3em)`}
    <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
    <div
      class="row"
      class:nested={row.depth > 0}
      class:expanded={isInfo}
      class:focused
      class:fl-marked={ls.isMarked(e.id)}
      title={ls.markedTitle(e.id)}
      role="treeitem"
      data-tree-row={e.id}
      aria-level={row.depth + 1}
      aria-selected={focused}
      aria-expanded={e.listPath ? isExpanded : undefined}
      tabindex={effectiveFocusId === e.id ? 0 : -1}
      aria-describedby={pop.peek && !pop.peek.pinned && pop.peek.entry.id === e.id ? 'fl-peek' : undefined}
      oncontextmenu={(ev) => pop.onContextMenu(ev, e, ev.currentTarget)}
      onfocus={(ev) => {
        ls.focusedId = e.id;
        if (ev.target === ev.currentTarget) pop.focusStart(e, ev.currentTarget, ev.currentTarget.querySelector<HTMLElement>('.cell.name'));
      }}
      onblur={(ev) => {
        pop.focusEnd();
        // Focus leaving the listing drops the highlight; moving between rows or into a row's own
        // buttons keeps it.
        const next = ev.relatedTarget as Node | null;
        if (!next || !treeEl?.contains(next)) ls.focusedId = null;
      }}
    >
      <div class="cell gutter">
        {#if e.listPath}
          <button type="button" class="icon-btn tree-btn" class:loading={isLoading}
            onclick={() => ls.toggleExpand(e)}
            title={isExpanded ? 'Collapse' : 'Expand contents'}
            aria-label={isExpanded ? `Collapse ${e.name}` : `Expand ${e.name}`}>
            {#if isLoading}<span class="spinner">↻</span>{:else}<span class="expand-icon">{isExpanded ? '▾' : '▸'}</span>{/if}
          </button>
        {:else}
          <span class="icon-placeholder"></span>
        {/if}
        {#if e.hasProperties}
          <button type="button" class="icon-btn info-btn" class:active={isInfo}
            onclick={() => ls.toggleInfo(e)} title="Show properties" aria-label="Properties of {e.name}">ⓘ</button>
        {/if}
      </div>
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div class="cell name" ondblclick={() => activate(e)}
        onpointerenter={(ev) => pop.hoverStart(ev, e, ev.currentTarget)}
        onpointerleave={() => pop.hoverEnd()}>
        {#if guideFor(row.depth, row.guide)}<span class="guide">{guideFor(row.depth, row.guide)}</span>{/if}{@render fileName(e)}
      </div>
      <div class="cell acts">
        <span class="fl-actions">
          {#if plan.inlineActions}{#each actions as action (action.actionType + action.label)}
            <button type="button" class="action-btn" title={action.title}
              onclick={() => rowActions.dispatch(action, e.obj)}>{actionLabel(action)}</button>
          {/each}{/if}
          <button type="button" class="action-btn more-btn" title="More actions (right-click, . or ⇧F10)"
            aria-label="More actions for {e.name}" aria-haspopup="menu"
            aria-expanded={pop.menu?.entry.id === e.id}
            onclick={(ev) => pop.openMenu(e, ev.currentTarget, ev.currentTarget)}>⋯</button>
        </span>
      </div>
      {#if plan.size}<div class="cell r col-size">{@render fileSize(e)}</div>{/if}
      {#if plan.date === 'full'}<div class="cell r col-date">{@render fileDate(e)}</div>
      {:else if plan.date === 'short'}<div class="cell r col-date"><span class="age-{e.age}" title={e.dateFull}>{dateShortOf(e)}</span></div>{/if}
      {#if plan.perms}<div class="cell col-perms">{@render filePerms(e)}</div>{/if}
      {#if plan.owner}<div class="cell col-owner"><span class="owner">{e.owner}</span>{#if e.group}{' '}<span class="group">{e.group}</span>{/if}</div>{/if}
    </div>

    {#if rowActions.rowTransfers.size > 0 && rowActions.rowTransfers.has(e.fullPath)}
      <div style:--fl-indent={indent}>
        <FileTransferStatus transfer={rowActions.transferFor(e.obj)} pending={rowActions.isTransferPending(e.obj)} />
      </div>
    {/if}

    {#if isInfo && e.hasProperties}
      <FileInfoPanel entry={e} sessionManagerId={ls.sessionManagerId} {actions} {indent} onAction={(a) => rowActions.dispatch(a, e.obj)} />
    {/if}

    {#if ls.childErrors.has(e.id) && !isLoading}
      <div class="children-error" role="alert" data-testid="children-error" style:--fl-indent={indent}>
        Could not list contents: {ls.childErrors.get(e.id)}
      </div>
    {/if}
  {/each}

  {#if virtual}
    <div class="fl-spacer" style:height="{(allRows.length - winEnd) * (rowH || 22)}px" aria-hidden="true"></div>
  {:else if rows.length < allRows.length}
    <div class="fl-more" aria-live="polite">… {allRows.length - rows.length} more</div>
  {/if}
</div>

<style>
  .fl-long .row {
    grid-template-columns:
      var(--fl-gutter) minmax(var(--w-name-min, 6ch), var(--w-name)) var(--w-act) minmax(0, 1fr)
      var(--w-size) var(--w-date) var(--w-perms) var(--w-owner);
  }
  .fl-long .cell:nth-child(1) { grid-column: 1; }
  .fl-long :global(.cell.name) { grid-column: 2; padding-right: 1ch; }
  .fl-long :global(.cell.acts) { grid-column: 3; }
  .fl-long :global(.col-size) { grid-column: 5; padding-left: 2ch; }
  .fl-long :global(.col-date) { grid-column: 6; padding-left: 2ch; }
  .fl-long :global(.col-perms) { grid-column: 7; padding-left: 2ch; }
  .fl-long :global(.col-owner) { grid-column: 8; padding-left: 2ch; }
  .tree-root { padding: 1px 6px 0 calc(var(--fl-gutter) + 2px); }
  /* A spacer is never a scroll anchor. Scrolled to where only the bottom spacer shows, Chrome anchored
     on it; moving the window there grew the top spacer and shrank it, and anchoring "kept it in place"
     by pushing scrollTop back to the end of the listing. */
  .fl-spacer { flex: none; overflow-anchor: none; }

  /* Measures one `ch` of the rows' font for the column plan; takes no space. */
  .fl-ch-probe { position: absolute; visibility: hidden; white-space: pre; pointer-events: none; }
</style>
