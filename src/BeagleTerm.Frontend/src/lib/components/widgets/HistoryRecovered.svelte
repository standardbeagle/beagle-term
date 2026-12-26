<script lang="ts">
  /**
   * What became of an Apply that stopped halfway. The host tells it with every reply until the user closes it, in any window.
   * One that has not ended yet has no id: closing it hides it until the next look.
   */
  import { untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import type { Recovered } from './git-history';
  import { isPending, recoveredText } from './history-apply';

  interface Props {
    client: GitClient;
    /** The latest reply for which the host looked, whatever it said: each new one is a new look. Null for any other data. */
    reply: object | null;
    recovered: Recovered | null;
  }

  let { client, reply, recovered }: Props = $props();

  let note = $state.raw<Recovered | null>(null);
  let closed: string[] = [];

  $effect(() => {
    const told = recovered;
    if (!reply) return;
    untrack(() => (note = told?.id && closed.includes(told.id) ? null : told));
  });

  function close(): void {
    if (note?.id) {
      closed.push(note.id);
      void client.call('git:historySeen', { id: note.id });
    }
    note = null;
  }
</script>

{#if note}
  <div class="recovered" role={isPending(note) || note.kept || note.saved.length ? 'alert' : 'status'}>
    <span>{recoveredText(note)}</span>
    <button type="button" data-panel-close onclick={close}>Close</button>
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
