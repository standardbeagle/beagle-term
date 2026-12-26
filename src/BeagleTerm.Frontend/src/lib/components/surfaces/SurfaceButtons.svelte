<script lang="ts" module>
  import type { Snippet } from 'svelte';
  import type { SurfaceAction } from '$lib/stores/surfaces.svelte';

  /** What a surface's card lets the row of its buttons know and do, wherever that row is (its own, or the panel's). */
  export interface SurfaceButtonsCard {
    offered: () => SurfaceAction[];
    press: (action: SurfaceAction) => Promise<void>;
    pressing: () => boolean;
    /** The button that was pressed, on its way or answered with. */
    marked: () => string | null;
    /** The answer stands: the others are quiet. */
    isSettled: () => boolean;
    change: () => { on: boolean; toggle: () => void } | null;
    /** The buttons of what the window draws itself on the card (an interview). */
    appActs?: () => Snippet | null;
  }
</script>

<script lang="ts">
  /** The buttons of a surface: the pressed one is marked and the others go quiet, until the user says they change it. */
  let { card }: { card: SurfaceButtonsCard } = $props();
  const change = $derived(card.change());
</script>

{#each card.offered() as a (a.id)}
  {@const answers = a.effect.type === 'event'}
  {@const marked = card.marked() === a.id}
  {@const passedOver = answers && card.marked() !== null && !marked}
  <button type="button" class:primary={a.style === 'primary' && !passedOver} class:danger={a.style === 'danger' && !passedOver} class:chosen={marked} data-testid="post-surface-action"
    disabled={card.pressing() || (answers && card.isSettled())} aria-pressed={answers ? marked : undefined}
    onclick={() => void card.press(a)} title={a.key ? `${a.label} (${a.key})` : a.label}>
    {#if marked}<span aria-hidden="true">&#x2713;</span>{' '}{/if}{a.label}{#if a.effect.type === 'command'}&hellip;{/if}
  </button>
{/each}
{#if change}
  <button type="button" class="link" data-testid="surface-change-answer" onclick={change.toggle}>{change.on ? 'Keep my answer' : 'Change answer'}</button>
{/if}
