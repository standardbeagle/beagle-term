<script lang="ts">
  /** The way back from a goal's last deletion, a piece taken off one and what was corrected about a piece, and which computers have not got the last change of the goals. */
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { pieceCorrections } from '$lib/stores/piece-corrections.svelte';
  import { projectGoalsStore as store } from '$lib/stores/project-goals.svelte';
</script>

<p class="plan-sr" role="status">{store.said}</p>
{#if store.behind.length > 0}<p class="behind" data-testid="goal-behind">Not every computer has the last change of your goals. {#each store.behind as b (b)}{b}.{' '}{/each}</p>{/if}
<p class="plan-sr" role="status">{pieceCorrections.said}</p>
{#if (store.undoable || pieceCorrections.undoable) && planAccess.mayManage}
<div class="bars">
  {#if pieceCorrections.undoable}
  <div class="undo" data-testid="correct-undo-bar">
    <div><p>{pieceCorrections.undoable.text}</p>{#if pieceCorrections.undoFault}<p class="fault" role="alert">{pieceCorrections.undoFault}</p>{/if}</div>
    {#if pieceCorrections.undoable.can}<button type="button" class="plan-btn" data-testid="correct-undo" aria-disabled={pieceCorrections.busy} onclick={() => pieceCorrections.undo()}>Undo</button>{/if}
    <button type="button" class="plan-x" aria-label="Put this away" data-panel-close onclick={() => pieceCorrections.forgetUndo()}>×</button>
  </div>
  {/if}
  {#if store.undoable}
  <div class="undo" data-testid="goal-undo-bar">
    <div><p role="status">{store.undoable.text}</p>{#if store.undoFault}<p class="fault" role="alert">{store.undoFault}</p>{/if}</div>
    <button type="button" class="plan-btn" data-testid="goal-undo" aria-disabled={store.busy !== null} onclick={() => store.undo()}>{store.busy === 'undo' ? 'Undoing' : 'Undo'}</button>
    <button type="button" class="plan-x" aria-label="Put this away" data-panel-close onclick={() => store.forgetUndo()}>×</button>
  </div>
  {/if}
</div>
{/if}

<style>
  .behind { margin: 14px 0 0; font-size: 0.9em; color: var(--text-muted); overflow-wrap: anywhere; }
  .bars { position: sticky; bottom: -28px; z-index: 4; display: grid; gap: 8px; margin: 14px 0 0; }
  .undo {
    display: flex; align-items: center; gap: 10px; min-width: 0; padding: 8px 12px;
    border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-overlay);
  }
  .undo > div { flex: 1; min-width: 0; }
  .undo p { margin: 0; overflow-wrap: anywhere; line-height: 1.35; }
  .undo .plan-btn { flex: none; }
  .fault { color: var(--tx-trouble); }
  @container plan-page (max-width: 53em) { .bars { bottom: -24px; } }
</style>
