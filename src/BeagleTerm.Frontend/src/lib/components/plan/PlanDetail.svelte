<script lang="ts">
  /**
   * A detail beside a planning page (PlanFrame's `detail`): beside it where there is room, over it where there is not. The
   * keyboard moves to its title, and back to what opened it when it goes, by whichever way.
   */
  import { onMount, tick, untrack, type Snippet } from 'svelte';

  interface Props { title: string; onClose: () => void; /** It has two columns to show, and lies over the page where that is narrow for it. */ wide?: boolean; children: Snippet }
  let { title, onClose, wide = false, children }: Props = $props();

  let heading: HTMLHeadingElement;
  let panel: HTMLElement;
  const cameFrom = document.activeElement as HTMLElement | null;

  async function giveBack(frame: HTMLElement | null | undefined) {
    const lost = () => document.activeElement === document.body && frame?.isConnected !== false;
    await tick();
    if (lost() && cameFrom?.isConnected) cameFrom.focus();
    // What opened it is gone as well: a list goes on with the row beside it (list-focus), else the page starts at its title.
    await tick();
    if (lost()) frame?.querySelector<HTMLElement>('h2')?.focus();
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.defaultPrevented) return;
    if (e.target !== document.body && !panel.closest('.plan, body')?.contains(e.target as Node)) return;
    e.preventDefault();
    onClose();
  }

  onMount(() => {
    const frame = panel.closest<HTMLElement>('[data-testid="plan-frame"]');
    untrack(() => heading.focus({ preventScroll: true }));
    return () => void giveBack(frame);
  });
</script>

<svelte:window onkeydown={onKeydown} />

<aside class="detail" class:wide aria-label={title} data-testid="plan-detail" bind:this={panel}>
  <header>
    <h3 tabindex="-1" bind:this={heading}>{title}</h3>
    <button type="button" class="plan-x" aria-label="Close the detail" title="Close (Esc)" data-panel-close onclick={onClose}>×</button>
  </header>
  <div class="inside">{@render children()}</div>
</aside>

<style>
  .detail {
    position: absolute; top: 0; right: 0; bottom: 0; z-index: 15; width: min(calc(var(--font-size) * 29), 100%);
    display: flex; flex-direction: column; background: var(--surface-overlay); border-left: 1px solid var(--border-strong);
    box-shadow: 0 12px 32px var(--scrim-overlay);
  }
  header { display: flex; align-items: start; gap: 12px; padding: 10px 18px; border-bottom: 1px solid var(--border); }
  h3 { flex: 1; min-width: 0; margin: 0; font-size: 1.1em; font-weight: 650; overflow-wrap: anywhere; }
  h3:focus { outline: none; }
  .inside { flex: 1; min-height: 0; overflow: auto; padding: 14px 18px; }

  /* Beside the page wherever the page keeps more than half of the width; its rows then stand in the room that is left. */
  @container plan (min-width: 62em) {
    :global(.body:not(.over)) > .detail:not(.wide) { position: static; flex: none; box-shadow: none; }
  }
  .wide { width: min(calc(var(--font-size) * 72), 100%); }
  @container plan (max-width: 700px) {
    header { padding: 8px 12px; }
    .inside { padding: 12px 12px 24px; }
  }
  @media (prefers-reduced-motion: no-preference) {
    .detail { animation: plan-detail-in 0.16s ease-out; }
    :global(:root[data-motion='static']) .detail { animation: none; }
    @keyframes plan-detail-in { from { transform: translateX(24px); opacity: 0; } }
  }
</style>
