<script lang="ts">
  /** Around the card of what a chat's agent asks: a press meant for one question never answers the one that took its place. */
  import { untrack, type Snippet } from 'svelte';
  import { isTypingTarget } from '$lib/utils/center-focus';
  import { createQuestionHold, ownActs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from './QuestionChanged.svelte';

  /** `asked`: the id of the question on screen, or null. */
  let { asked, children }: { asked: string | null; children: Snippet } = $props();

  const hold = createQuestionHold();
  let before: string | null = null;
  $effect.pre(() => {
    const now = asked;
    untrack(() => { if (before && now && before !== now) hold.replaced(ownActs.has(before)); });
    before = now;
  });

  function stopKey(e: KeyboardEvent) {
    // A number chooses an answer, but not in a field it is typed into.
    const answers = e.key === 'Enter' || e.key === 'Escape' || (/^[1-9]$/.test(e.key) && !isTypingTarget(e.target as Element));
    if (!answers || !hold.blocks(e)) return;
    e.preventDefault();
    e.stopPropagation();
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events (it only stops what is on its way to the card) -->
<div class="ask-guard" onclickcapture={hold.stopClick} onkeydowncapture={stopKey}>{@render children()}</div>
<QuestionChanged {hold} />

<style>
  .ask-guard {
    display: contents;
  }
</style>
