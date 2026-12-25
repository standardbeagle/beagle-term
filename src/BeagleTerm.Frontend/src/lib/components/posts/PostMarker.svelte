<script lang="ts">
  /**
   * What a terminal (its pane, its chat, its dock card) shows of the posts it owns: a small marker —
   * "Asks you something", with a count — never the post itself. Posts live in the post column; a click
   * here opens the column at this terminal's oldest open question, focused. It never opens anything by
   * itself and never takes focus: a new question only changes the count. Only this terminal's own posts
   * are counted (post-placement.ts), whatever other agents' tiles are beside it.
   */
  import { posts } from '$lib/stores/posts.svelte';
  import { anyNew, askingPostsOf, markerText } from '$lib/utils/post-placement';
  import { openPostInColumn } from '$lib/utils/post-open';
  import MarkIcon from '../marks/MarkIcon.svelte';

  interface Props {
    /** The daemon process ids this terminal is (its posts' owners). */
    owners: readonly (string | null | undefined)[];
    compact?: boolean;
  }

  let { owners, compact = false }: Props = $props();

  const asking = $derived(askingPostsOf(posts.all, owners));

  function open(e: Event) {
    e.stopPropagation();
    if (asking[0]) void openPostInColumn(asking[0]);
  }
</script>

{#if asking.length}
  <!-- Enter/Space stay the button's: a dock card treats them as "activate the card". -->
  <button
    type="button"
    class="post-marker"
    class:compact
    data-testid="post-marker"
    data-count={asking.length}
    data-waits={anyNew(asking) ? 'new' : 'seen'}
    data-post-id={asking[0].id}
    title={`${asking[0].title ?? asking[0].summary ?? 'A question'} — open it in the post column`}
    onclick={open}
    ondblclick={(e) => e.stopPropagation()}
    onpointerdown={(e) => e.stopPropagation()}
    onkeydown={(e) => {
      if (e.key === 'Enter' || e.key === ' ') e.stopPropagation();
    }}
  >
    <span class="icon"><MarkIcon kind="question" size={11} /></span>{markerText(asking.length)}
  </button>
{/if}

<style>
  .post-marker {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    max-width: 100%;
    padding: 1px 8px;
    border: 1px solid var(--accent-yellow);
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .post-marker.compact {
    padding: 0 6px;
  }
  .icon {
    --mark-cut: var(--bg-primary);
    flex: none;
    color: var(--st-needs);
  }
</style>
