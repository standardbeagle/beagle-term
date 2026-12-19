<script lang="ts">
  /**
   * `! 2 need you` — the one global needs-you count, in the status bar (core-state UI, Decision 6). Everything asking
   * the user is counted: an agent's question or interview, a form, a permission prompt, a credential or replace
   * question, a terminal waiting at a prompt, on any host. Its tooltip lists each as `where › asker: first 60
   * characters · age`, so the question text the old top-of-window pill showed is one hover away; the rail banner and
   * that pill are gone. A press opens the queue on the oldest (‹ › walk the rest; a terminal's row goes to its tile).
   * Only this count announces, politely: the newest question's asker and words.
   *
   * Amber, bold, the only amber in the bar. Nothing is shown while nothing asks.
   */
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import StateOrb from './rail/StateOrb.svelte';
  import { needsYouCountText, needsYouLine } from '$lib/utils/needs-you';

  const questions = questionsStore();
  const count = $derived(questions.count);
  const title = $derived(questions.items.map((q) => needsYouLine(q, activityClock.now)).join('\n'));
  const newest = $derived(questions.items.length ? questions.items[questions.items.length - 1] : undefined);
  const announcement = $derived(newest ? `${newest.asker ?? newest.where ?? 'Something'}: ${newest.title} needs you` : '');
</script>

{#if count > 0}
  <button
    type="button"
    class="needs-count"
    data-testid="questions-pill"
    aria-label={`${needsYouCountText(count)}. Open the questions`}
    {title}
    onclick={() => questions.show()}
  >
    <StateOrb state="needs" size={12} />
    <span class="count">{needsYouCountText(count)}</span>
  </button>
{/if}
<span class="live" role="status" aria-live="polite">{announcement}</span>

<style>
  .needs-count {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 1px 6px;
    border: 0;
    border-radius: 3px;
    background: none;
    color: var(--state-needs);
    font: inherit;
    font-weight: 700;
    cursor: pointer;
    white-space: nowrap;
  }
  .needs-count:hover { background: var(--surface-hover-scrim); }
  .needs-count:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  .live {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
    clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }
</style>
