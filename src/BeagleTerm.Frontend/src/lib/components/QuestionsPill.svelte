<script lang="ts">
  /**
   * `! 2 need you` — the one global needs-you count, in the status bar (core-state UI, Decision 6). Everything asking
   * the user is counted: an agent's question or interview, a form, a permission prompt, a credential or replace
   * question, a terminal waiting at a prompt, on any host. Its tooltip lists each as `where › asker: first 60
   * characters · age`, so the question text the old top-of-window pill showed is one hover away; the rail banner and
   * that pill are gone.
   *
   * A press goes to the oldest waiting TILE and brings it forward; the next press to the next oldest, round and round
   * (`nextNeedsYou`). A question no tile on an open desktop asks (a credential question, a post from a terminal not
   * shown here) opens in the queue instead. The queue stays one press away: the `≡` beside the count opens it on the
   * oldest. Only this count announces, politely: the newest question's asker and words.
   *
   * Amber, bold, the only amber in the bar. Nothing is shown while nothing asks.
   */
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { openNode } from '$lib/utils/rail-open';
  import StateOrb from './rail/StateOrb.svelte';
  import { needsYouCountText, needsYouLine, needsYouTarget, nextNeedsYou } from '$lib/utils/needs-you';

  interface Props {
    /** Brings the work forward after going to a tile (the shell's focusWork). */
    onFocusWork?: () => void;
  }

  let { onFocusWork }: Props = $props();

  const questions = questionsStore();
  const overlays = getOverlayManager();
  const count = $derived(questions.count);
  const title = $derived(questions.items.map((q) => needsYouLine(q, activityClock.now)).join('\n'));
  const newest = $derived(questions.items.length ? questions.items[questions.items.length - 1] : undefined);
  const announcement = $derived(newest ? `${newest.asker ?? newest.where ?? 'Something'}: ${newest.title} needs you` : '');

  /** The question the last press went to, and its age: where the round goes on from. */
  let last: { key: string; since: number } | null = null;

  function cycle() {
    const next = nextNeedsYou(questions.items, last?.key ?? null, last?.since ?? null);
    if (!next) return;
    last = { key: next.key, since: next.since };
    const ref = needsYouTarget(next, (id) => desktopStore.locateDaemonProcessPane(id));
    if (!ref) {
      questions.show(next.key);
      return;
    }
    openNode(ref, overlays);
    onFocusWork?.();
  }
</script>

{#if count > 0}
  <span class="needs-wrap">
    <button
      type="button"
      class="needs-count"
      data-testid="questions-pill"
      aria-label={`${needsYouCountText(count)}. Go to the next one waiting`}
      title={`${title}\n\nClick: go to the next one waiting (oldest first)`}
      onclick={cycle}
    >
      <StateOrb state="needs" size={12} />
      <span class="count">{needsYouCountText(count)}</span>
    </button>
    <button
      type="button"
      class="queue-open"
      data-testid="questions-queue-open"
      aria-label="Open the questions"
      title="Open the questions, one at a time"
      onclick={() => questions.show()}
    >≡</button>
  </span>
{/if}
<span class="live" role="status" aria-live="polite">{announcement}</span>

<style>
  .needs-wrap {
    display: inline-flex;
    align-items: center;
  }
  .needs-count,
  .queue-open {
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
  .queue-open {
    padding: 1px 4px;
    font-weight: 400;
    color: var(--fg-muted);
  }
  .needs-count:hover,
  .queue-open:hover { background: var(--surface-hover-scrim); }
  .needs-count:focus-visible,
  .queue-open:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  .live {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
    clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }
</style>
