<script lang="ts">
  /** When something is likely to be done: a range, and what it rests on. */
  import { capitalized } from '$lib/utils/plan-words';
  import type { WhenWords } from '$lib/utils/project-plan';

  interface Props {
    /** `finishWords` or `plannedWords`. */
    words: WhenWords;
    /** Nothing else on the page gives the basis: it stays where the page is narrow. */
    keepBasis?: boolean;
  }
  let { words, keepBasis = false }: Props = $props();
</script>

<span class="when" class:kept={keepBasis} title={words.basis ?? undefined}>
  <b data-tone={words.tone}>{capitalized(words.main)}</b>
  {#if words.basis}<small>{words.basis}</small>{/if}
</span>

<style>
  .when { display: block; min-width: 0; font-size: 0.88em; line-height: 1.25; }
  b { font-weight: 650; }
  small { display: block; font-size: 0.92em; color: var(--text-muted); }
  /* The page is narrow: the basis is in the detail and the tooltip. */
  @container plan-page (max-width: 700px) { .when:not(.kept) small { display: none; } }
</style>
