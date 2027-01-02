<script lang="ts">
  /** A question the panel cannot answer itself (NoticeColumn): what it is, and the way to where it is asked. */
  import { railStore } from '$lib/stores/rail.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { openWait } from '$lib/stores/plan-open';
  import type { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { actLabel } from '$lib/components/rail/InboxLens.svelte';
  import { attentionAct, attentionWords } from '$lib/utils/plan-overview';
  import { performInboxAct, actGoes } from '$lib/utils/inbox-open';
  import type { QuestionItem } from '$lib/utils/questions';

  interface Props {
    question: QuestionItem;
    overlays: ReturnType<typeof getOverlayManager> | undefined;
    /** Brings the work forward after going to a terminal that asks. */
    onFocusWork?: (opts?: { executionId?: string }) => void;
    /** Asked at the press: what says a refusal of it. */
    refusal: () => (refused: string | null) => void;
  }

  let { question, overlays, onFocusWork, refusal }: Props = $props();

  /** To where the question is asked: its terminal, its dialog, or the backlog item whose plan asks. The panel stays, and the keyboard goes there. */
  function goTo() {
    if (question.kind === 'listed') {
      const said = refusal();
      void openWait(question.item).then((why) => { if (why) said(why); });
      return;
    }
    const act = question.kind === 'request' || question.kind === 'thread' ? question.entry.act ?? question.entry.open : null;
    if (!act) return;
    performInboxAct(act, {
      chats: overlays!,
      focusWork: onFocusWork,
      stay: !actGoes(act),
      say: (text) => railStore.say(text),
      notice: (text) => railStore.notice(text)
    });
  }
</script>

{#if question.kind === 'request' || question.kind === 'thread'}
  {@const act = question.entry.act ?? question.entry.open}
  <div class="plain" data-testid="notice-column-elsewhere">
    <p class="what">{question.title}</p>
    {#if question.where}<p class="detail">{question.where}</p>{/if}
    {#if question.entry.status}<p>{question.entry.status}</p>{:else if question.entry.phrases.length}<p>{question.entry.phrases.join(' · ')}</p>{/if}
    {#if question.kind === 'request'}<p class="detail">Answered in its dialog.</p>
    {:else if question.entry.orb === 'needs'}<p class="detail">Answered where it is asked.</p>{/if}
    {#if act}<button type="button" class="mark-read" data-testid="notice-column-go" onclick={goTo}>{actLabel(act)}</button>{/if}
  </div>
{:else if question.kind === 'listed'}
  <!-- Its daemon lists it and this window holds nothing of it: a question in a plan, an outage. -->
  {@const act = attentionAct(question.item)}
  <div class="plain" data-testid="notice-column-elsewhere">
    <p class="what">{question.title}</p>
    <p class="detail">{attentionWords(question.item, activityClock.now).why}</p>
    {#if act.act}<button type="button" class="mark-read" data-testid="notice-column-go" onclick={goTo}>{act.label}</button>{/if}
  </div>
{/if}

<style>
  .plain {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 10px 14px;
  }
  .plain p {
    margin: 0 0 8px;
  }
  .what {
    font-weight: 600;
  }
  .detail {
    color: var(--text-muted);
  }
  .mark-read {
    flex: none;
    border: 1px solid var(--border);
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    padding: 0 8px;
    cursor: pointer;
  }
  .mark-read:hover {
    border-color: var(--accent-blue);
  }
</style>
