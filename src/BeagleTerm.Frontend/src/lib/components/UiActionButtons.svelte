<!--
  A place's UI actions as a row of small buttons (docs/features/ui-actions.md): the project screen's header, a linked
  worktree's row. Asks the host which apply to the folder as it appears; nothing is drawn until some do.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import { uiActionsStore, type ActionPlace } from '$lib/stores/ui-actions.svelte';
  import { runAt } from '$lib/stores/ui-actions-wiring';
  import { actionTooltip } from '$lib/utils/ui-actions';

  interface Props {
    place: ActionPlace;
    /** The row's accessible name. */
    label?: string;
  }

  let { place, label = 'Actions' }: Props = $props();

  // Asked again when the place changes; the store's own state is not this effect's to follow.
  $effect(() => {
    const asked = { sessionManagerId: place.sessionManagerId, target: place.target, path: place.path };
    untrack(() => void uiActionsStore.ensure(asked));
  });

  const actions = $derived(uiActionsStore.at(place));
</script>

{#if actions.length > 0}
  <span class="ui-actions" role="group" aria-label={label} data-testid="ui-action-buttons">
    {#each actions as a (a.id)}
      <button type="button" class="ui-action" title={actionTooltip(a)} data-testid="ui-action-button"
        onclick={() => runAt(place, a)}>{a.title}</button>
    {/each}
  </span>
{/if}

<style>
  .ui-actions {
    display: inline-flex;
    flex-wrap: wrap;
    gap: 4px;
  }

  .ui-action {
    padding: 1px 8px;
    border: 1px solid var(--border-color, var(--border));
    border-radius: 3px;
    background: transparent;
    color: var(--fg-primary);
    font: inherit;
    font-size: var(--fs-meta, 0.85em);
    cursor: pointer;
    white-space: nowrap;
  }

  .ui-action:hover,
  .ui-action:focus-visible {
    background: var(--bg-hover, var(--bg-tertiary));
  }
</style>
