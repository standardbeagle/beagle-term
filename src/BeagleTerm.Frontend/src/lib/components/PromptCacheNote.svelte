<script lang="ts">
  /**
   * What answering a paused agent costs, one quiet line beside the answer (docs/features/prompt-cache-warning.md). It asks for
   * nothing: the answer is sent as ever. Without a record there is no line.
   */
  import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
  import { promptCacheText } from '$lib/utils/prompt-cache-note';

  interface Props {
    record: PromptCacheRecord | undefined;
    now: number;
    /** Runs the agent's own /compact. Given only where the agent has it and can run it now. */
    onCompact?: () => void;
    /** It stands across a panel's whole width, not among a card's own lines. */
    inset?: boolean;
  }
  let { record, now, onCompact, inset = false }: Props = $props();
</script>

{#if record}
  <p class="prompt-cache" class:inset data-testid="prompt-cache-note" data-state={record.state}>
    <span>{promptCacheText(record, now)}</span>
    {#if onCompact}
      <button type="button" data-testid="prompt-cache-compact" onclick={onCompact}
        title={record.state === 'lapsing'
          ? 'Has the agent summarize the conversation while reading it is still cheap'
          : 'Has the agent summarize the conversation. That reads it once in full; the messages after it are cheaper'}>Compact first</button>
    {/if}
  </p>
{/if}

<style>
  .prompt-cache {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 2px 10px;
    margin: 0;
    padding: 4px 0;
    font-size: var(--fs-meta, 0.8rem);
    color: var(--fg-secondary);
  }
  .inset {
    padding-inline: 14px;
  }
  button {
    padding: 0;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
  }
</style>
