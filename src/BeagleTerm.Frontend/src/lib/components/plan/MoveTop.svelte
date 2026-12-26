<script lang="ts">
  /** A move being looked at, and what was said of the last one, above a planning page's lists. */
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import type { WorkMove } from '$lib/stores/work-move.svelte';
  import MoveEffect from './MoveEffect.svelte';

  interface Props { move: WorkMove }
  let { move }: Props = $props();

  /** Escape lets a move go before it closes the page (PlanFrame's own comes after this one). */
  function onEscape(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.defaultPrevented || (move.phase !== 'asking' && move.phase !== 'previewed') || document.querySelector('[role="menu"]')) return;
    const t = e.target as Element;
    if (t !== document.body && !t.closest?.('[data-testid="plan-frame"]')) return;
    e.preventDefault();
    move.letGo();
  }
</script>

<svelte:window onkeydowncapture={onEscape} />

{#if move.looking}
  <MoveEffect title={move.title} effect={move.effect} goals={move.goals} ready={move.phase === 'previewed'} applying={move.phase === 'applying'} mayMove={planAccess.mayMove} onApply={() => move.use()} onCancel={() => move.letGo()} />
{/if}
{#if move.told}
  <p class="told" role="alert" data-testid="move-told"><span>{move.told}</span>
    {#if !move.undoable}<button type="button" class="plan-x" aria-label="Put this message away" onclick={() => move.forget()}>×</button>{/if}
  </p>
{/if}
<p class="plan-sr" role="status">{move.said}</p>

<style>
  .told { display: flex; align-items: center; gap: 10px; margin: 0 0 12px; padding: 8px 12px; border: 1px solid var(--plan-trouble); border-radius: 8px; }
  .told span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
</style>
