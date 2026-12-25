<script lang="ts">
  /** The move that was made, and the way back, at the foot of a planning page until it is used or put away. */
  import { madeWords } from '$lib/utils/plan-days';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import type { WorkMove } from '$lib/stores/work-move.svelte';

  interface Props { move: WorkMove }
  let { move }: Props = $props();
</script>

{#if move.undoable}
  <div class="undo" data-testid="move-undo-bar">
    <p role="status">{madeWords(move.undoable.title, move.made)}</p>
    {#if planAccess.mayMove}<button type="button" class="plan-btn" data-testid="move-undo" aria-disabled={projectPlanStore.moveBusy} onclick={() => move.undo()}>{move.phase === 'undoing' ? 'Undoing' : 'Undo'}</button>{/if}
    <button type="button" class="plan-x" aria-label="Keep the move and put this away" onclick={() => move.forget()}>×</button>
  </div>
{/if}

<style>
  .undo {
    position: sticky; bottom: -28px; z-index: 4; display: flex; align-items: center; gap: 10px; margin: 14px 0 0; padding: 8px 12px;
    border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-overlay);
  }
  p { flex: 1; min-width: 0; margin: 0; overflow-wrap: anywhere; line-height: 1.35; }
  .undo .plan-btn { flex: none; }
  @container plan-page (max-width: 53em) { .undo { bottom: -24px; } }
</style>
