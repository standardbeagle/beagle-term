<script lang="ts">
  /**
   * Everything the user gave that has not reached its computer yet, newest first: the one place that shows all of it, also when the
   * question itself is not on this page (the window was opened while that computer was away). Nothing while nothing waits. What
   * did not arrive is told in the Inbox by this computer's daemon.
   */
  import { givenHeadline, type GivenList } from '$lib/stores/given-list.svelte';
  import GivenNote from './GivenNote.svelte';

  interface Props {
    list: GivenList;
  }

  let { list }: Props = $props();
  const items = $derived(list.underway);
</script>

{#if items.length}
  <section aria-labelledby="given-title" data-testid="given-section">
    <h3 id="given-title">Waiting for a computer ({items.length})</h3>
    <ul>
      {#each items as item (item.id)}
        <li data-testid="given-item" data-kind={item.kind}>
          <span class="what">{givenHeadline(item)}</span>
          {#if item.kind === 'answer' && item.said}<span class="said">{item.said}</span>{/if}
          <GivenNote {item} {list} />
        </li>
      {/each}
    </ul>
  </section>
{/if}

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
