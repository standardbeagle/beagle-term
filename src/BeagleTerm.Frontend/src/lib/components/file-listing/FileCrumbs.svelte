<!-- Where grid / tiles browsing has got to: the listing, then each folder opened. -->
<script lang="ts">
  import type { FileListingState } from './file-listing-state.svelte';

  interface Props {
    ls: FileListingState;
    rootLabel: string;
  }

  let { ls, rootLabel }: Props = $props();
</script>

{#if ls.browseStack.length > 0}
  <nav class="fl-crumbs" aria-label="Folder path">
    <button type="button" class="fl-crumb" onclick={() => ls.browseBack(0)} title="Back to the listing">{rootLabel || '.'}</button>
    {#each ls.browseStack as folder, i (folder.id)}
      <span aria-hidden="true">/</span>
      <button type="button" class="fl-crumb"
        aria-current={i === ls.browseStack.length - 1 ? 'page' : undefined}
        onclick={() => ls.browseBack(i + 1)}>{folder.name}</button>
    {/each}
    {#if ls.browseFolder && ls.loading.has(ls.browseFolder.id)}
      <span class="fl-crumb-loading" aria-live="polite">loading…</span>
    {:else if ls.browseFolder && ls.childErrors.has(ls.browseFolder.id)}
      <span class="children-error" role="alert" data-testid="children-error">
        Could not list contents: {ls.childErrors.get(ls.browseFolder.id)}
        <button type="button" class="fl-crumb" onclick={() => ls.browseFolder && ls.loadChildren(ls.browseFolder)}>retry</button>
      </span>
    {/if}
  </nav>
{/if}
