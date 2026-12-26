<script lang="ts">
  /** What became of an Apply that stopped halfway. It is told once by the host, so it stays until the user closes it. */
  import { untrack } from 'svelte';
  import type { Recovered } from './git-history';
  import { isPending, recoveredText } from './history-apply';

  interface Props {
    /** The host's latest answer, whatever it is: each new one is a new look. Null before the first. */
    reply: object | null;
    recovered: Recovered | null;
  }

  let { reply, recovered }: Props = $props();

  let note = $state.raw<Recovered | null>(null);

  $effect(() => {
    const told = recovered;
    const looked = reply !== null;
    untrack(() => {
      if (told) note = told;
      // Another window can have finished it.
      else if (looked && note && isPending(note)) note = null;
    });
  });
</script>

{#if note}
  <div class="recovered" role={isPending(note) || note.kept ? 'alert' : 'status'}>
    <span>{recoveredText(note)}</span>
    <button type="button" onclick={() => (note = null)}>Close</button>
  </div>
{/if}

<style>
  .recovered {
    display: flex;
    align-items: center;
    gap: 6px 10px;
    margin-bottom: 10px;
    padding: 6px 8px;
    border: 1px solid var(--intent-warning);
    border-radius: 4px;
  }
  span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
  button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
