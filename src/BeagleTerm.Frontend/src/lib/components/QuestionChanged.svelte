<script lang="ts">
  /** Says that the question on screen was replaced by itself. Laid over the page: a line that moved the buttons would do the harm it warns of. */
  import { SAY_MS, type QuestionHold } from '$lib/utils/question-hold.svelte';

  /** `aboveBar`: the page has a bar of tabs along its bottom (the phone). */
  let { hold, aboveBar = false }: { hold: QuestionHold; aboveBar?: boolean } = $props();

  $effect(() => {
    if (!hold.said) return;
    const t = setTimeout(() => hold.saidIt(), SAY_MS);
    return () => clearTimeout(t);
  });
</script>

<div class="changed" class:said={hold.said} class:above-bar={aboveBar} role="status" data-testid="question-changed">
  {#if hold.said}The question here just changed. Check it before you answer.{/if}
</div>

<style>
  .changed {
    position: fixed;
    left: 50%;
    bottom: 24px;
    transform: translateX(-50%);
    z-index: 1100;
    max-width: calc(100vw - 32px);
    pointer-events: none;
  }
  /* As UndoSnackbar: the bar's 56px and its padding. */
  .above-bar {
    bottom: calc(80px + env(safe-area-inset-bottom));
  }
  .said {
    padding: 8px 14px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: calc(13 * var(--px));
  }
</style>
