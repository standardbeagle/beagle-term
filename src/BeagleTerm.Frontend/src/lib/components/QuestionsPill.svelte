<script lang="ts">
  /**
   * `! 2 need you` — the one global needs-you count, in the status bar (core-state UI, Decision 6). Everything asking
   * the user is counted: an agent's question or interview, a form, a permission prompt, a credential or replace
   * question, a terminal waiting at a prompt, a question in a plan, on any host: the list the planning pages show too
   * (`needs-you-list.ts`), so both say the same number. Its tooltip lists each as `where › asker: first 60
   * characters · age`, so the question text the old top-of-window pill showed is one hover away; the rail banner and
   * that pill are gone.
   *
   * A press goes to the oldest waiting; the next press to the next oldest, round and round (`nextNeedsYou`). A question
   * CARD (a post or a surface: options, an interview) opens as its card, where it is answered: sending the user to the
   * asker's terminal left them to find the card themselves. A terminal waiting at its own prompt is answered there, so
   * the press brings its TILE forward. Anything with no tile opens in the panel. The oldest card's words stand beside
   * the count, so a question is read without a press. The `≡` opens the panel on the oldest. Only this count announces, politely: the newest question's asker and words.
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
  import { workFocusOf } from '$lib/utils/rail-nodes';
  import type { QuestionItem } from '$lib/utils/questions';
  import { openPlanItem } from '$lib/stores/plan-item-open';

  interface Props {
    /** Brings the work forward after going to a tile (the shell's focusWork). */
    onFocusWork?: (opts?: { executionId?: string }) => void;
  }

  let { onFocusWork }: Props = $props();

  const questions = questionsStore();
  const overlays = getOverlayManager();
  const count = $derived(questions.total);
  const title = $derived(questions.items.map((q) => needsYouLine(q, activityClock.now)).join('\n'));
  const card = $derived(questions.items.find(isCard));
  const newest = $derived(questions.items.length ? questions.items[questions.items.length - 1] : undefined);
  const HOW = 'Click: go to the next one waiting (oldest first)';
  const announcement = $derived(newest ? `${newest.asker ?? newest.where ?? 'Something'}: ${newest.title} needs you` : '');

  /** The question the last press went to, and its age: where the round goes on from. */
  let last: { key: string; since: number } | null = null;

  function isCard(q: QuestionItem): boolean {
    return q.kind === 'post' || q.kind === 'surface' || isPlan(q);
  }
  const isPlan = (q: QuestionItem): q is QuestionItem & { kind: 'listed' } => q.kind === 'listed' && q.item.itemId !== null;

  function cycle() {
    const next = nextNeedsYou(questions.items, last?.key ?? null, last?.since ?? null);
    if (!next) return;
    last = { key: next.key, since: next.since };
    // A plan's question is answered in its item. One that cannot be opened says why in the queue.
    if (isPlan(next) && openPlanItem(next.item) === null) return;
    const ref = isCard(next) ? null : needsYouTarget(next, (id) => desktopStore.locateDaemonProcessPane(id));
    if (!ref) {
      questions.show(next.key);
      return;
    }
    openNode(ref, overlays);
    onFocusWork?.(workFocusOf(ref));
  }
</script>

{#if count > 0}
  <span class="needs-wrap">
    <button
      type="button"
      class="needs-count"
      data-testid="questions-pill"
      aria-label={`${needsYouCountText(count)}. Go to the next one waiting`}
      title={`${title}\n\n${HOW}`}
      onclick={cycle}
    >
      <StateOrb state="needs" size={12} />
      <span class="count">{needsYouCountText(count)}</span>
      {#if card}<span class="words" data-testid="questions-pill-words" title={`${card.title}\n\n${HOW}`}>{card.title}</span>{/if}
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
  .words {
    max-width: 40ch;
    overflow: hidden;
    text-overflow: ellipsis;
    font-weight: 400;
    color: var(--fg-primary);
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
