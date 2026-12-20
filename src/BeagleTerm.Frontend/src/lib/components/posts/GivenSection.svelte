<script lang="ts">
  /**
   * Everything the user gave that has not reached its computer yet, newest first: the one place that shows all of it, also when the
   * question itself is not on this page (the window was opened while that computer was away). Nothing while nothing waits. What
   * did not arrive is a notice of this computer's daemon. A window hears those only while it has a terminal on this computer, so without one
   * `lost` lists them here.
   */
  import { givenHeadline, type GivenItem, type GivenList } from '$lib/stores/given-list.svelte';
  import GivenNote from './GivenNote.svelte';

  interface Props {
    list: GivenList;
    lost?: readonly GivenItem[];
  }

  let { list, lost = [] }: Props = $props();
  const items = $derived(list.underway);
</script>

{#snippet group(id: string, title: string, shown: readonly GivenItem[])}
  <section aria-labelledby="{id}-title" data-testid="{id}-section">
    <h3 id="{id}-title">{title} ({shown.length})</h3>
    <ul>
      {#each shown as item (item.id)}
        <li data-testid="given-item" data-kind={item.kind}>
          <span class="what">{givenHeadline(item)}</span>
          {#if item.kind === 'answer' && item.said}<span class="said">{item.said}</span>{/if}
          <GivenNote {item} {list} />
        </li>
      {/each}
    </ul>
  </section>
{/snippet}

{#if items.length}{@render group('given', 'Waiting for a computer', items)}{/if}
{#if lost.length}{@render group('given-lost', 'Did not arrive', lost)}{/if}

<style>
  section {
    padding: 6px 10px;
  }
  h3 {
    margin: 0 0 4px;
    font-size: var(--fs-meta, 13px);
    font-weight: 600;
    color: var(--text-muted);
  }
  ul {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  li {
    padding: 6px 0;
    border-top: 1px solid var(--border);
    font-size: var(--fs-meta, 13px);
  }
  .what,
  .said {
    display: block;
    overflow-wrap: anywhere;
  }
  .what {
    color: var(--text-primary);
  }
  .said {
    color: var(--text-muted);
    display: -webkit-box;
    -webkit-box-orient: vertical;
    line-clamp: 3;
    -webkit-line-clamp: 3;
    overflow: hidden;
  }
</style>
