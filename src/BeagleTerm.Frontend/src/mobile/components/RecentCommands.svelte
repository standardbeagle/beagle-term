<script lang="ts">
  /** The last commands run from this phone, as chips. A tap puts one into the box: running it is a second tap. */
  import { recentCommands } from '../recent-commands.svelte';

  interface Props {
    limit: number;
    disabled?: boolean;
    onpick: (line: string) => void;
  }

  let { limit, disabled = false, onpick }: Props = $props();
  const shown = $derived(recentCommands.list.slice(0, limit));
</script>

{#if shown.length}
  <div class="chips" role="group" aria-label="Recent commands" data-testid="mobile-recent-commands">
    {#each shown as line (line)}
      <button type="button" {disabled} title={line} onclick={() => onpick(line)} data-testid="mobile-recent-command">{line}</button>
    {/each}
  </div>
{/if}

<style>
  .chips {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  button {
    max-width: 100%;
    min-height: 44px;
    padding: 0 14px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: 14px var(--font-mono, monospace);
  }

  button:disabled {
    opacity: 0.5;
  }
</style>
