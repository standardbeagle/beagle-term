<script lang="ts">
  /**
   * What the phone says when a send was refused, and, when that was because the computer's window has the terminal open,
   * the button that accepts it. The same words and the same button wherever the phone types from (`typing.ts`).
   */
  interface Props {
    text: string;
    /** What "Type anyway" types, when it is words. */
    words?: string;
    /** Repeats what was refused; absent when there is nothing to accept. */
    onaccept?: () => void;
    busy?: boolean;
  }

  let { text, words, onaccept, busy = false }: Props = $props();
</script>

<span class="text">{text}{#if onaccept && words}<q class="words" data-testid="terminal-held-words">{words}</q>{/if}</span>
{#if onaccept}
  <button type="button" class="accept" disabled={busy} onclick={onaccept} data-testid="terminal-type-anyway">Type anyway</button>
{/if}

<style>
  .text {
    flex: 1;
    min-width: 0;
  }

  .words {
    display: block;
    margin-top: 2px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
  }

  .accept {
    flex: none;
    min-height: 44px;
    padding: 0 12px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
  }

  .accept:disabled {
    opacity: 0.5;
  }
</style>
