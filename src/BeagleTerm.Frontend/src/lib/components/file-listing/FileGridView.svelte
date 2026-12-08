<!--
  Grid (`ls` / `eza --grid`): names only, flowed down each column and then across, so a directory
  of hundreds fits on one screen. Folders open in place; the status line shows what is selected.
-->
<script lang="ts">
  import { flushSync } from 'svelte';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import type { FileEntry } from './file-entry';
  import type { FileListingState } from './file-listing-state.svelte';
  import { fileName } from './FileSnippets.svelte';
  import FileCrumbs from './FileCrumbs.svelte';
  import FileStatusLine from './FileStatusLine.svelte';
  import type { FilePopovers } from './file-popovers.svelte';

  interface Props {
    ls: FileListingState;
    rowActions: ObjectRowActions;
    pop: FilePopovers;
    isRemote: boolean;
    rootLabel: string;
    onActivate: (entry: FileEntry) => boolean;
  }

  let { ls, rowActions, pop, isRemote, rootLabel, onActivate }: Props = $props();

  // @ts-ignore bound via bind:this in template
  let gridEl = $state<HTMLDivElement>(undefined!);

  const all = $derived(ls.browseEntries ?? []);
  const items = $derived(all.length > ls.renderLimit ? all.slice(0, ls.renderLimit) : all);
  $effect(() => { ls.growTo(all.length); });

  /** Column width from the longest name, so the grid packs like `ls` does. */
  const colWidth = $derived.by(() => {
    let w = 6;
    for (const e of all) w = Math.max(w, e.name.length + e.suffix.length);
    return Math.min(w, 40) + 2;
  });

  const selected = $derived(ls.focusedId ? all.find((e) => e.id === ls.focusedId) ?? null : null);
  const tabStop = $derived(selected?.id ?? all[0]?.id ?? null);

  function activate(e: FileEntry) {
    if (e.isDir && e.listPath) {
      ls.openFolder(e);
      ls.focusedId = null;
    } else onActivate(e);
  }

  function focusAt(idx: number) {
    const e = all[Math.max(0, Math.min(all.length - 1, idx))];
    if (!e) return;
    if (idx >= ls.renderLimit) { ls.renderLimit = all.length; flushSync(); }
    ls.focusedId = e.id;
    requestAnimationFrame(() => {
      gridEl?.querySelector<HTMLElement>(`[data-file-id="${CSS.escape(e.id)}"]`)?.focus();
    });
  }

  /** Items per column, read from the layout: the run sharing the first item's x position. */
  function perColumn(): number {
    const els = gridEl?.querySelectorAll<HTMLElement>('.gitem');
    if (!els || els.length === 0) return 1;
    const x = els[0].offsetLeft;
    let n = 0;
    while (n < els.length && els[n].offsetLeft === x) n++;
    return Math.max(1, n);
  }

  function onKeydown(ev: KeyboardEvent) {
    const itemEl = (ev.target as HTMLElement).closest<HTMLElement>('[data-file-id]');
    const itemEntry = itemEl ? all.find((x) => x.id === itemEl.dataset.fileId) : undefined;
    if (itemEl && itemEntry && pop.onMenuKey(ev, itemEntry, itemEl)) return;
    if (ev.ctrlKey || ev.metaKey || ev.altKey) return;
    const idx = selected ? all.indexOf(selected) : -1;
    switch (ev.key) {
      case 'ArrowDown': focusAt(idx + 1); break;
      case 'ArrowUp': focusAt(idx < 0 ? 0 : idx - 1); break;
      case 'ArrowRight': focusAt(idx < 0 ? 0 : idx + perColumn()); break;
      case 'ArrowLeft': focusAt(idx < 0 ? 0 : idx - perColumn()); break;
      case 'Home': focusAt(0); break;
      case 'End': focusAt(all.length - 1); break;
      case 'Enter': if (selected) activate(selected); else return; break;
      case 'Backspace':
        if (ls.browseStack.length === 0) return;
        ls.browseBack(ls.browseStack.length - 1);
        ls.focusedId = null;
        break;
      default: return;
    }
    ev.preventDefault();
    ev.stopPropagation();
  }
</script>

<FileCrumbs {ls} {rootLabel} />
<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div class="fl-grid" style:--fl-grid-w="{colWidth}ch" bind:this={gridEl} role="group"
  aria-label="Files (grid)" onkeydown={onKeydown}>
  {#each items as e (e.id)}
    <button
      type="button"
      class="gitem"
      class:focused={ls.focusedId === e.id}
      class:fl-marked={ls.isMarked(e.id)}
      title={ls.markedTitle(e.id)}
      data-file-id={e.id}
      tabindex={tabStop === e.id ? 0 : -1}
      aria-pressed={ls.focusedId === e.id}
      aria-describedby={pop.peek && !pop.peek.pinned && pop.peek.entry.id === e.id ? 'fl-peek' : undefined}
      onfocus={(ev) => { ls.focusedId = e.id; pop.focusStart(e, ev.currentTarget); }}
      onblur={() => pop.focusEnd()}
      onclick={() => { ls.focusedId = e.id; }}
      oncontextmenu={(ev) => { ls.focusedId = e.id; pop.onContextMenu(ev, e, ev.currentTarget); }}
      onpointerenter={(ev) => pop.hoverStart(ev, e, ev.currentTarget)}
      onpointerleave={() => pop.hoverEnd()}
      ondblclick={() => activate(e)}
    >{@render fileName(e)}</button>
  {/each}
  {#if ls.browseEntries !== undefined && all.length === 0}
    <div class="fl-more">empty</div>
  {:else if items.length < all.length}
    <div class="fl-more">… {all.length - items.length} more</div>
  {/if}
</div>
<FileStatusLine
  entry={selected}
  {rowActions}
  actions={selected ? rowActions.actionsFor(selected.obj, isRemote) : []}
  hint="↑↓←→ move · Enter / double-click opens · Backspace goes up · . / ⇧F10 / right-click for actions"
/>
