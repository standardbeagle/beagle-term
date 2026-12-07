<script lang="ts">
  /**
   * The phone's quick replies ("continue", "yes", "stop" — edited in the settings drawer) as chips, each ≥44px: one
   * tap sends it to the agent as the user's own words at its prompt. They wrap rather than scroll sideways: on an
   * inbox card a sideways drag is the card's swipe.
   */
  interface Props {
    replies: readonly string[];
    disabled?: boolean;
    onreply: (text: string) => void;
  }

  let { replies, disabled = false, onreply }: Props = $props();
</script>

{#if replies.length}
  <div class="chips" role="group" aria-label="Quick replies" data-testid="mobile-quick-replies">
    {#each replies as r (r)}
      <button type="button" class="chip" {disabled} onclick={() => onreply(r)} data-testid="mobile-quick-reply">{r}</button>
    {/each}
  </div>
{/if}

<style>
  .chips {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .chip {
    flex: none;
    min-height: 44px;
    padding: 0 16px;
    border-radius: 999px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .chip:disabled {
    opacity: 0.5;
  }
</style>
