<script lang="ts">
  /** The terminals the user ignores, each with its way back: without this list, ignoring one could not be undone here. */
  import { hostLabelOf } from '$lib/utils/host-name';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import type { TerminalActivity } from '../inbox-model';

  let { store }: { store: MobileInboxStore } = $props();
  const list = $derived(store.ignored);
  let error = $state<string | null>(null);

  const titleOf = (a: TerminalActivity) => a.name ?? a.title ?? a.program ?? 'Terminal';

  async function back(a: TerminalActivity) {
    error = await store.ignore(a, false);
  }
</script>

{#if list.length}
  <section aria-labelledby="mobile-ignored" data-testid="mobile-ignored">
    <h2 id="mobile-ignored">Ignored <span class="n">{list.length}</span></h2>
    {#if error}<p class="error" role="alert">{error}</p>{/if}
    <ul>
      {#each list as a (a.processId)}
        <li>
          <span class="name">{titleOf(a)}<span class="host">{hostLabelOf(a.hostKey)}</span></span>
          <button type="button" aria-label={`Stop ignoring ${titleOf(a)}`} data-testid="mobile-unignore" onclick={() => void back(a)}>Stop ignoring</button>
        </li>
      {/each}
    </ul>
  </section>
{/if}

<style>
  section {
    margin-top: 20px;
  }

  h2 {
    margin: 0 0 8px;
    font-size: 15px;
  }

  .n,
  .host {
    color: var(--text-muted);
    font-weight: 400;
  }

  .host {
    margin-left: 8px;
    font-size: 13px;
  }

  .error {
    color: var(--state-fail);
  }

  ul {
    margin: 0;
    padding: 0;
    list-style: none;
  }

  li {
    display: flex;
    align-items: center;
    gap: 8px;
    min-height: 44px;
  }

  .name {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  button {
    min-height: 44px;
    padding: 0 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: transparent;
    color: inherit;
  }
</style>
