<script lang="ts">
  /**
   * What a terminal (its pane, its chat, its dock card) shows of the posts it owns: a small button in its title bar
   * (`inTitle`: the icon and a count, the words are its name and tooltip) or, on a card, the words themselves — never the
   * post itself, and never a row of its own above the output, which would take a line from the terminal. Posts live in the window's one panel; a click
   * here opens the column at this terminal's oldest open question, focused. It never opens anything by
   * itself and never takes focus: a new question only changes the count. On a host from before posts it counts the panels that ask. Only this terminal's own posts
   * are counted (post-placement.ts), whatever other agents' tiles are beside it.
   */
  import { posts } from '$lib/stores/posts.svelte';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { isInterview } from '$lib/stores/interview-popup.svelte';
  import { anyNew, askingPostsOf, markerText } from '$lib/utils/post-placement';
  import { openPostInColumn, openSurfaceInPanel, surfaceRoute } from '$lib/utils/post-open';
  import CountMark from '../marks/CountMark.svelte';
  import MarkIcon from '../marks/MarkIcon.svelte';

  interface Props {
    /** The daemon process ids this terminal is (its posts' owners). */
    owners: readonly (string | null | undefined)[];
    compact?: boolean;
    /** At the end of a title bar, beside the messages' mark. */
    inTitle?: boolean;
  }

  let { owners, compact = false, inTitle = false }: Props = $props();

  const asking = $derived(askingPostsOf(posts.all, owners));
  /** Interviews there have their own button (InterviewChip). */
  const oldHosts = $derived(surfaces.forProcess(null, undefined, owners).filter((s) => surfaceRoute(s) === 'legacy' && !isInterview(s)));
  const count = $derived(asking.length + oldHosts.length);
  const first = $derived(asking[0]?.title ?? asking[0]?.summary ?? oldHosts[0]?.title ?? 'A question');

  const waits = $derived(anyNew(asking) || oldHosts.length ? 'new' : 'seen');

  function open() {
    if (asking[0]) openPostInColumn(asking[0]);
    else if (oldHosts[0]) openSurfaceInPanel(oldHosts[0]);
  }
</script>

{#if inTitle}
  <CountMark kind="question" size="small" {count} label={`${markerText(count)}: ${first}`} testid="post-marker"
    data={{ 'data-waits': waits, 'data-post-id': asking[0]?.id }} onopen={open} />
{:else if count}
  <!-- Enter/Space stay the button's: a dock card treats them as "activate the card". -->
  <button
    type="button"
    class="post-marker"
    class:compact
    data-testid="post-marker"
    data-count={count}
    data-waits={waits}
    data-post-id={asking[0]?.id}
    title={`${first} — open it in the panel`}
    onclick={(e) => { e.stopPropagation(); open(); }}
    ondblclick={(e) => e.stopPropagation()}
    onpointerdown={(e) => e.stopPropagation()}
    onkeydown={(e) => {
      if (e.key === 'Enter' || e.key === ' ') e.stopPropagation();
    }}
  >
    <span class="icon"><MarkIcon kind="question" size={11} /></span>{markerText(count)}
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
