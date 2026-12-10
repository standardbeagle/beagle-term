<!--
  Miller columns (ranger / lf / nnn): choosing a folder opens its contents in the next column, so the
  path you took stays on screen; a file shows its details in the last column. ← and → walk the
  columns, ↑ and ↓ walk a column, Enter opens a file.
-->
<script lang="ts">
  import { tick } from 'svelte';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import { actionLabel, type FileEntry } from './file-entry';
  import type { FileListingState } from './file-listing-state.svelte';
  import { fileName } from './FileSnippets.svelte';
  import FileTransferStatus from './FileTransferStatus.svelte';
  import FileDetails from './FileDetails.svelte';
  import type { FilePopovers } from './file-popovers.svelte';

  interface Props {
    ls: FileListingState;
    rowActions: ObjectRowActions;
    pop: FilePopovers;
    isRemote: boolean;
    onActivate: (entry: FileEntry) => boolean;
  }

  let { ls, rowActions, pop, isRemote, onActivate }: Props = $props();

  // @ts-ignore bound via bind:this in template
  let rootEl = $state<HTMLDivElement>(undefined!);
  /** The column the keys act on. */
  let activePane = $state(0);

  const panes = $derived(ls.columnPanes);
  $effect(() => { ls.growTo(ls.rootEntries.length); });

  /** The deepest chosen entry: a file gets the details column. */
  const chosen = $derived.by<FileEntry | null>(() => {
    for (let i = panes.length - 1; i >= 0; i--) {
      const sel = panes[i].selected;
      if (sel) return panes[i].entries.find((e) => e.id === sel) ?? null;
    }
    return null;
  });
  const detailsFor = $derived(chosen && !chosen.isDir ? chosen : null);

  function paneWidth(entries: FileEntry[]): number {
    let w = 10;
    for (const e of entries) w = Math.max(w, e.name.length + e.suffix.length + (e.isDir ? 0 : e.sizeNum.length + e.sizeUnit.length + 2));
    return Math.min(w, 36) + 4;
  }

  async function focusChosen(pane: number) {
    await tick();
    const id = ls.columnSelection[pane];
    if (!id) return;
    const el = rootEl?.querySelector<HTMLElement>(`[data-pane="${pane}"] [data-file-id="${CSS.escape(id)}"]`);
    el?.focus();
    el?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  function choose(pane: number, e: FileEntry) {
    activePane = pane;
    ls.selectInColumn(pane, e);
    void focusChosen(pane);
  }

  async function enter(pane: number, e: FileEntry) {
    if (!e.isDir) { onActivate(e); return; }
    if (ls.columnSelection[pane] !== e.id) ls.selectInColumn(pane, e);
    const kids = await ls.loadChildren(e);
    const first = (kids ? ls.childrenOf(e) : undefined)?.[0];
    if (!first) return;
    choose(pane + 1, first);
  }

  function onKeydown(ev: KeyboardEvent) {
    const itemEl = (ev.target as HTMLElement).closest<HTMLElement>('[data-file-id]');
    const itemEntry = itemEl ? ls.entryById(itemEl.dataset.fileId ?? '') : undefined;
    if (itemEl && itemEntry && pop.onMenuKey(ev, itemEntry, itemEl)) return;
    if (ev.ctrlKey || ev.metaKey || ev.altKey) return;
    const pane = Math.min(activePane, panes.length - 1);
    const list = panes[pane]?.entries ?? [];
    const sel = ls.columnSelection[pane];
    const idx = sel ? list.findIndex((e) => e.id === sel) : -1;
    const current = idx >= 0 ? list[idx] : null;
    switch (ev.key) {
      case 'ArrowDown': if (list.length) choose(pane, list[Math.min(idx + 1, list.length - 1)]); break;
      case 'ArrowUp': if (list.length) choose(pane, list[Math.max(idx - 1, 0)]); break;
      case 'Home': if (list.length) choose(pane, list[0]); break;
      case 'End': if (list.length) choose(pane, list[list.length - 1]); break;
      case 'ArrowRight': if (current?.isDir) void enter(pane, current); else return; break;
      case 'Enter': if (current) void enter(pane, current); else return; break;
      case 'ArrowLeft':
      case 'Backspace':
        if (pane === 0) return;
        activePane = pane - 1;
        void focusChosen(pane - 1);
        break;
      default: return;
    }
    ev.preventDefault();
    ev.stopPropagation();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div class="fl-columns" bind:this={rootEl} role="group" aria-label="Files (columns)" onkeydown={onKeydown}>
  {#each panes as pane, p (p)}
    {@const list = p === 0 && pane.entries.length > ls.renderLimit ? pane.entries.slice(0, ls.renderLimit) : pane.entries}
    <div class="fl-pane" data-pane={p} style:--fl-pane-w="{paneWidth(list)}ch" role="list"
      aria-label={pane.owner ? pane.owner.name : 'Listing'}>
      {#if pane.owner && ls.loading.has(pane.owner.id)}
        <div class="pane-note">loading…</div>
      {:else if pane.owner && ls.childErrors.has(pane.owner.id)}
        <div class="pane-note children-error" role="alert" data-testid="children-error">
          Could not list contents: {ls.childErrors.get(pane.owner.id)}
        </div>
      {:else if list.length === 0}
        <div class="pane-note">empty</div>
      {/if}
      {#each list as e (e.id)}
        {@const isChosen = pane.selected === e.id}
        <div role="listitem">
          <button
            type="button"
            class="pitem"
            class:chosen={isChosen}
            class:active={isChosen && p === activePane}
            class:fl-marked={ls.isMarked(e.id)}
            title={ls.markedTitle(e.id)}
            data-file-id={e.id}
            tabindex={isChosen && p === activePane ? 0 : (p === 0 && !ls.columnSelection.length && e === list[0] ? 0 : -1)}
            aria-current={isChosen ? 'true' : undefined}
            onclick={() => choose(p, e)}
            oncontextmenu={(ev) => { choose(p, e); pop.onContextMenu(ev, e, ev.currentTarget); }}
            onpointerenter={(ev) => { if (e.isDir) pop.hoverStart(ev, e, ev.currentTarget); }}
            onpointerleave={() => pop.hoverEnd()}
            ondblclick={() => { if (!e.isDir) onActivate(e); }}
          >
            {@render fileName(e)}
            {#if e.isDir}<span class="meta" aria-hidden="true">›</span>{:else}<span class="meta">{e.sizeNum}{e.sizeUnit}</span>{/if}
          </button>
        </div>
      {/each}
      {#if list.length < pane.entries.length}
        <div class="pane-note">… {pane.entries.length - list.length} more</div>
      {/if}
    </div>
  {/each}

  {#if detailsFor}
    {@const e = detailsFor}
    {@const actions = rowActions.actionsFor(e.obj, isRemote)}
    <div class="fl-pane details" aria-label="Details">
      <FileDetails entry={e} now={ls.now} thumbSession={ls.sessionManagerId ?? null} />
      {#if actions.length}
        <div class="fl-actions">
          {#each actions as action (action.actionType + action.label)}
            <button type="button" class="action-btn" title={action.title}
              onclick={() => rowActions.dispatch(action, e.obj)}>{actionLabel(action)}</button>
          {/each}
        </div>
      {/if}
      {#if rowActions.rowTransfers.size > 0 && rowActions.rowTransfers.has(e.fullPath)}
        <div style:--fl-indent="0px">
          <FileTransferStatus transfer={rowActions.transferFor(e.obj)} pending={rowActions.isTransferPending(e.obj)} />
        </div>
      {/if}
    </div>
  {/if}
</div>
