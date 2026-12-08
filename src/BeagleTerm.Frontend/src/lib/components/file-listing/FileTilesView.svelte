<!--
  Tiles, for touch screens and tablets. Every target is at least 44px; nothing depends on hover.
  Tap a folder to open it, tap a file to view it, tap ⋯ (or long-press) for everything else. The
  shape says what an entry is before its name does: a folder, or a page carrying its extension.
-->
<script lang="ts">
  import { badgeText, primaryAction, relativeTime, type FileEntry } from './file-entry';
  import type { FileListingState } from './file-listing-state.svelte';
  import type { FilePopovers } from './file-popovers.svelte';
  import FileCrumbs from './FileCrumbs.svelte';
import FileThumb from './FileThumb.svelte';

  interface Props {
    ls: FileListingState;
    pop: FilePopovers;
    rootLabel: string;
    onActivate: (entry: FileEntry) => boolean;
  }

  let { ls, pop, rootLabel, onActivate }: Props = $props();

  const all = $derived(ls.browseEntries ?? []);
  const items = $derived(all.length > ls.renderLimit ? all.slice(0, ls.renderLimit) : all);
  $effect(() => { ls.growTo(all.length); });

  function tap(e: FileEntry, el: HTMLElement) {
    ls.focusedId = e.id;
    if (e.isDir && e.listPath) { ls.openFolder(e); return; }
    if (!onActivate(e)) pop.openMenu(e, el, el);
  }

  function meta(e: FileEntry): string {
    const when = relativeTime(e.mtime, ls.now);
    if (e.isDir) return when;
    const size = e.sizeNum ? `${e.sizeNum}${e.sizeUnit || ' B'}` : '';
    return [size, when].filter(Boolean).join(' · ');
  }

  function tapLabel(e: FileEntry): string {
    if (e.isDir) return `Open folder ${e.name}`;
    const primary = primaryAction(e);
    return primary ? `${primary.label} ${e.name}` : `Show actions for ${e.name}`;
  }

  function onKeydown(ev: KeyboardEvent, e: FileEntry) {
    pop.onMenuKey(ev, e, ev.currentTarget as HTMLElement);
  }
</script>

<FileCrumbs {ls} {rootLabel} />
<div class="fl-tiles" role="list" aria-label="Files (tiles)">
  {#each items as e (e.id)}
    {@const menuOpen = pop.menu?.entry.id === e.id}
    <div role="listitem" class="tile-wrap">
      <button
        type="button"
        class="tile tile-c-{e.category}"
        class:selected={menuOpen || ls.focusedId === e.id}
        class:is-hidden={e.isHidden}
        class:fl-marked={ls.isMarked(e.id)}
        title={ls.markedTitle(e.id)}
        data-file-id={e.id}
        aria-label={tapLabel(e)}
        onclick={(ev) => tap(e, ev.currentTarget)}
        oncontextmenu={(ev) => { ls.focusedId = e.id; pop.onContextMenu(ev, e, ev.currentTarget); }}
        onkeydown={(ev) => onKeydown(ev, e)}
        onfocus={(ev) => pop.focusStart(e, ev.currentTarget)}
        onblur={() => pop.focusEnd()}
        onpointerenter={(ev) => pop.hoverStart(ev, e, ev.currentTarget)}
        onpointerleave={() => pop.hoverEnd()}
      >
        <span class="tile-art" aria-hidden="true">
          {#if e.isDir}
            <span class="tile-folder"></span>
          {:else}
            <FileThumb entry={e} sessionManagerId={ls.sessionManagerId ?? null} variant="tile">
              {#snippet fallback()}
                <span class="tile-page"></span>
                <span class="tile-badge">{badgeText(e)}</span>
              {/snippet}
            </FileThumb>
          {/if}
          {#if e.isLink}<span class="tile-link">↪</span>{/if}
        </span>
        <span class="tile-name">{e.name}</span>
        <span class="tile-meta">{meta(e)}</span>
      </button>
      <button type="button" class="tile-more"
        aria-label="Actions for {e.name}" aria-haspopup="menu" aria-expanded={menuOpen}
        onclick={(ev) => (menuOpen ? pop.closeMenu(true) : pop.openMenu(e, ev.currentTarget, ev.currentTarget))}>⋯</button>
    </div>
  {/each}
</div>
{#if ls.browseEntries !== undefined && all.length === 0}
  <div class="fl-tiles-empty">This folder is empty</div>
{:else if items.length < all.length}
  <div class="fl-more">… {all.length - items.length} more</div>
{/if}
