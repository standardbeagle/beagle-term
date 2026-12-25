<script lang="ts">
  /**
   * What a card says about a program's round besides its questions, in the window and on the phone alike: who the
   * program says it is (a claim: the card's header names the terminal BeagleTerm verified), that the round changed
   * while it was open, and what happens if nobody answers. The program's default is shown, never applied.
   */
  import { defaultsText, expiresIn, type PostRound } from '$lib/utils/post-round';

  interface Props {
    round: PostRound;
    takesAnswer: boolean;
    changed: boolean;
    now: number;
  }

  let { round, takesAnswer, changed, now }: Props = $props();

  const program = $derived(round.app ?? 'the program');
  const left = $derived(expiresIn(round.expiresAt, now));
  const defaults = $derived(defaultsText(round));
</script>

{#if round.app}
  <p class="claim" data-testid="post-round-claim" title="The program's own name for itself. The terminal above is what BeagleTerm verified.">
    Says it is <strong>{round.app}</strong>
  </p>
{/if}
{#if changed && takesAnswer}
  <p class="changed" data-testid="post-round-changed" role="status">{program} changed this question. Check it before you answer.</p>
{/if}
{#if left && takesAnswer}
  <p class="expiry" data-testid="post-round-expiry">
    If you do not answer within {left}, {program}{#if defaults}{' '}will use: <strong>{defaults}</strong>{:else}{' '}will stop waiting{/if}.
  </p>
{/if}

<style>
  .claim, .expiry, .changed { margin: 0; font-size: 0.85em; }
  .changed { color: var(--warning); }
</style>
